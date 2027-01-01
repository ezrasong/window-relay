using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace WindowRelay;

// Only exchange sleep credentials over the verified window-pairing stream.
// Each side checks that the other selected the reciprocal Ethernet addresses.
internal sealed record SleepPeer(string Local, string Target)
{
    internal async Task<byte[]?> Exchange(Stream stream, bool host, CancellationToken token)
    {
        var hello = new byte[12];
        if (Local != "" && Target != "")
        {
            PhysicalAddress.Parse(Local).GetAddressBytes().CopyTo(hello, 0);
            PhysicalAddress.Parse(Target).GetAddressBytes().CopyTo(hello, 6);
        }
        await stream.WriteAsync(hello, token);
        byte[] other = new byte[12];
        await stream.ReadExactlyAsync(other, token);
        if (Local == "" || Target == "" || Local == Target ||
            !hello.AsSpan(0, 6).SequenceEqual(other.AsSpan(6)) ||
            !hello.AsSpan(6).SequenceEqual(other.AsSpan(0, 6))) return null;
        var key = new byte[32];
        if (host)
        {
            RandomNumberGenerator.Fill(key);
            await stream.WriteAsync(key, token);
        }
        else await stream.ReadExactlyAsync(key, token);
        return key;
    }

    byte[] Context => Encoding.ASCII.GetBytes($"WindowRelay.Sleep.v1/{Local}/{Target}");

    internal string Protect(byte[] key) => Convert.ToBase64String(
        ProtectedData.Protect(key, Context, DataProtectionScope.CurrentUser));

    internal byte[]? Open(string? saved)
    {
        if (string.IsNullOrEmpty(saved)) return null;
        try
        {
            var key = ProtectedData.Unprotect(Convert.FromBase64String(saved), Context, DataProtectionScope.CurrentUser);
            return key.Length == 32 ? key : null;
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
    }
}

internal sealed class SleepSync : IDisposable
{
    internal const int Port = 47939;
    readonly Socket socket;
    readonly byte[] key;
    readonly SleepPeer peer;
    readonly Action onRequest;
    long newest;
    volatile bool disposed;
    internal int LocalPort => ((IPEndPoint)socket.LocalEndPoint!).Port;
    internal Exception? Error { get; private set; }

    internal SleepSync(SleepPeer peer, byte[] key, Action onRequest, int port = Port)
    {
        this.peer = peer;
        this.key = key;
        this.onRequest = onRequest;
        socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
        try { socket.Bind(new IPEndPoint(port == 0 ? IPAddress.Loopback : IPAddress.Any, port)); }
        catch { socket.Dispose(); throw; }
        _ = Task.Run(Listen);
    }

    // The MAC is not a credential. The signed destination prevents reflection.
    internal byte[] Packet(long seconds)
    {
        var packet = new byte[50];
        "WRS1"u8.CopyTo(packet);
        PhysicalAddress.Parse(peer.Target).GetAddressBytes().CopyTo(packet, 4);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(10), seconds);
        HMACSHA256.HashData(key, packet.AsSpan(0, 18), packet.AsSpan(18));
        return packet;
    }

    internal bool Accept(ReadOnlySpan<byte> data, long now)
    {
        if (data.Length != 50 || !data[..4].SequenceEqual("WRS1"u8) ||
            !data[4..10].SequenceEqual(PhysicalAddress.Parse(peer.Local).GetAddressBytes())) return false;
        long stamp = BinaryPrimitives.ReadInt64LittleEndian(data[10..]);
        if (stamp <= newest || stamp < now - 15 || stamp > now + 15) return false;
        Span<byte> tag = stackalloc byte[32];
        HMACSHA256.HashData(key, data[..18], tag);
        if (!CryptographicOperations.FixedTimeEquals(tag, data[18..])) return false;
        newest = stamp;
        return true;
    }

    internal void Send(WakeLan route, int port = Port)
    {
        if (disposed || route.Mac != peer.Local) return;
        using var sender = new UdpClient(new IPEndPoint(route.Local, 0)) { EnableBroadcast = true };
        var endpoint = new IPEndPoint(route.Broadcast, port);
        var packet = Packet(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        // Suspend leaves very little time. No handshake, retries or waits for a reply.
        for (int i = 0; i < 3; i++) sender.Send(packet, packet.Length, endpoint);
    }

    async Task Listen()
    {
        byte[] buffer = new byte[51];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!disposed)
        {
            try
            {
                var received = await socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, any);
                if (!disposed && Link.Local(((IPEndPoint)received.RemoteEndPoint).Address) &&
                    Accept(buffer.AsSpan(0, received.ReceivedBytes), DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                    onRequest();
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.MessageSize) { }
            catch (Exception e) when (e is SocketException or InvalidOperationException)
            {
                if (!disposed) Error = e;
                return;
            }
        }
    }

    public void Dispose()
    {
        disposed = true;
        socket.Dispose();
    }
}
