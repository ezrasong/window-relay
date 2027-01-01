using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace WindowRelay;

internal sealed record LanRoute(string Id, string Name, IPAddress Local, int Prefix, IPAddress Broadcast)
{
    internal static readonly LanRoute Loopback = new("test", "Loopback", IPAddress.Loopback, 8, IPAddress.Loopback);

    internal bool Contains(IPAddress address) => this == Loopback ? address.Equals(IPAddress.Loopback) :
        !Local.Equals(address) && !Broadcast.Equals(address) && Broadcast.Equals(WakeLan.SubnetBroadcast(address, Prefix));

    internal static LanRoute[] Available()
    {
        try
        {
            var routes = new List<LanRoute>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                    or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.Wireless80211))
            {
                var info = nic.GetIPProperties();
                foreach (var entry in info.UnicastAddresses)
                {
                    if (entry.Address.AddressFamily != AddressFamily.InterNetwork ||
                        WakeLan.SubnetBroadcast(entry.Address, entry.PrefixLength) is not { } broadcast) continue;
                    var route = new LanRoute(nic.Id, nic.Name, entry.Address, entry.PrefixLength, broadcast);
                    if (info.GatewayAddresses.Count > 0) routes.Insert(0, route);
                    else routes.Add(route);
                }
            }
            return routes.ToArray();
        }
        catch (NetworkInformationException) { return []; }
    }

    internal static LanRoute? Host(LanRoute[] routes, string? adapter, IPAddress last)
    {
        // Older profiles only have the last IP. Once learned, keep the host on its selected adapter.
        var eligible = routes.Where(r => adapter == null || r.Id == adapter).ToArray();
        return eligible.FirstOrDefault(r => r.Local.Equals(last)) ??
            eligible.FirstOrDefault(r => r.Contains(last)) ?? eligible.FirstOrDefault();
    }
}

internal static class Discovery
{
    internal const int Port = 47940;
    const int Size = 20;

    internal static byte[] Query(bool remembered)
    {
        var bytes = RandomNumberGenerator.GetBytes(Size);
        (remembered ? "WRQ2"u8 : "WRQ1"u8).CopyTo(bytes);
        return bytes;
    }

    // A per-query hint filters other pairs without broadcasting a stable identifier.
    // Only the subsequent TLS handshake can establish the peer's identity.
    internal static byte[]? Reply(ReadOnlySpan<byte> query, byte[]? hostHash)
    {
        if (query.Length != Size || !query[..4].SequenceEqual(hostHash == null ? "WRQ1"u8 : "WRQ2"u8)) return null;
        var reply = query.ToArray();
        reply[2] = (byte)'A';
        if (hostHash != null)
            SHA256.HashData([.. query, .. hostHash]).AsSpan(0, Size - 4).CopyTo(reply.AsSpan(4));
        return reply;
    }

    // Scope UDP to the TCP accept. A blocked or occupied UDP port must leave direct pairing usable.
    internal static UdpClient? Advertise(LanRoute route, byte[]? hostHash, int port = Port)
    {
        var udp = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true };
        try { udp.Client.Bind(new IPEndPoint(route == LanRoute.Loopback ? IPAddress.Loopback : IPAddress.Any, port)); }
        catch (SocketException) { udp.Dispose(); return null; }
        _ = Respond(udp, route, hostHash);
        return udp;
    }

    static async Task Respond(UdpClient udp, LanRoute route, byte[]? hostHash)
    {
        try
        {
            while (true)
            {
                var packet = await udp.ReceiveAsync().ConfigureAwait(false);
                if (route.Contains(packet.RemoteEndPoint.Address) && Reply(packet.Buffer, hostHash) is { } reply)
                    await udp.SendAsync(reply, packet.RemoteEndPoint).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    internal static async Task<IPAddress?> Find(LanRoute[] routes, byte[]? expectedHash, CancellationToken token,
        int port = Port, int milliseconds = 800)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(milliseconds);
        var attempts = routes.Select(r => Probe(r, expectedHash, port, limit.Token)).ToList();
        try
        {
            while (attempts.Count != 0)
            {
                var done = await Task.WhenAny(attempts);
                attempts.Remove(done);
                token.ThrowIfCancellationRequested();
                if (await done is { } address) return address;
            }
            return null;
        }
        finally { limit.Cancel(); }
    }

    static async Task<IPAddress?> Probe(LanRoute route, byte[]? expectedHash, int port, CancellationToken token)
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(route.Local, 0)) { EnableBroadcast = true };
            var query = Query(expectedHash != null);
            var expected = Reply(query, expectedHash)!;
            await udp.SendAsync(query, new IPEndPoint(route.Broadcast, port), token).ConfigureAwait(false);
            while (true)
            {
                var packet = await udp.ReceiveAsync(token).ConfigureAwait(false);
                if (packet.RemoteEndPoint.Port == port && route.Contains(packet.RemoteEndPoint.Address) &&
                    packet.Buffer.AsSpan().SequenceEqual(expected)) return packet.RemoteEndPoint.Address;
            }
        }
        catch (SocketException) { return null; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
    }
}
