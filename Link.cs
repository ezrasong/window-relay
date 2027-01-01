using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace WindowRelay;

internal enum Kind : byte { Start = 1, Frame, Shown, End, Input, Ping, Ready, JpegOnly, Consumed, Catalog, Pick, Selected, Subscribe, Page, Drop, Layout, Detail, DetailAck }
internal record Packet(Kind Type, Guid Id, byte[] Data);

// Only the executable name and the session's control permission cross the
// network. Never send the window title, path, PID or window handle.
internal readonly record struct Offer(string App, bool Control)
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    public const int Limit = 1 + 255 * 3;
    public static bool Valid(string name) => name.Length is > 0 and <= 255 &&
        name == name.Trim() && name is not ("." or "..") && !name.Contains(',') && !name.Contains(';') &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
    public byte[] Pack()
    {
        if (!Valid(App)) throw new InvalidDataException("Invalid app name.");
        return [(byte)(Control ? 1 : 0), .. Utf8.GetBytes(App)];
    }
    public static Offer Read(byte[] data)
    {
        if (data.Length is < 2 or > Limit || data[0] > 1) throw new InvalidDataException("Invalid window offer.");
        string app;
        try { app = Utf8.GetString(data.AsSpan(1)); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid app name.", ex); }
        if (!Valid(app)) throw new InvalidDataException("Invalid app name.");
        return new(app, data[0] == 1);
    }
}

internal sealed class Link : IDisposable
{
    public const int Port = 47938;
    const int HeaderSize = 21;
    readonly TcpClient socket;
    readonly SslStream tls;
    readonly SemaphoreSlim writes = new(1, 1);
    readonly CancellationTokenSource stop = new();
    int pending;
    public bool Alive => !stop.IsCancellationRequested;
    public string PeerAddress => ((IPEndPoint)socket.Client.RemoteEndPoint!).Address.ToString();
    internal byte[]? PowerKey { get; private set; }
    internal DeviceTrust? Approved { get; private set; }

    // On first contact both users verify the displayed fingerprints. An
    // automatic session must match both previously approved TLS identities.
    Link(TcpClient client, DeviceTrust? trusted)
    {
        socket = client;
        client.NoDelay = true;
        tls = new SslStream(client.GetStream(), false, (_, cert, _, _) =>
            cert != null && (trusted == null || trusted.Matches(cert)));
    }
    public static bool Local(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31 || IPAddress.IsLoopback(address));
    }
    public static IPAddress[] Addresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
        .ThenByDescending(n => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(x => x.Address).Where(Local).Distinct().ToArray();

    static X509Certificate2 NewIdentity()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=WindowRelay", key, HashAlgorithmName.SHA256);
        using var tmp = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(3));
        return new X509Certificate2(tmp.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }

    public static async Task<Link> Pair(bool host, IPAddress ip, Func<string, Task<bool>> confirm, CancellationToken ct,
        TaskCompletionSource? ready = null, int port = Port, PowerPeer? power = null,
        Func<bool>? remember = null, DeviceTrust? trusted = null, LanRoute? advertise = null)
    {
        if (!Local(ip)) throw new ArgumentException("Use a private IPv4 address.");
        using var cert = trusted?.Certificate() ?? NewIdentity();
        TcpClient client;
        if (host)
        {
            var listener = new TcpListener(ip, port);
            try
            {
                listener.Start(1);
                using var discovery = advertise != null && advertise.Local.Equals(ip)
                    ? Discovery.Advertise(advertise, trusted == null ? null : cert.GetCertHash(HashAlgorithmName.SHA256),
                        advertise == LanRoute.Loopback ? port : Discovery.Port)
                    : null;
                ready?.TrySetResult();
                client = await listener.AcceptTcpClientAsync(ct);
            }
            finally { listener.Stop(); }
        }
        else
        {
            client = new TcpClient(AddressFamily.InterNetwork);
            try { await client.ConnectAsync(ip, port, ct); }
            catch { client.Dispose(); throw; }
        }
        if (client.Client.RemoteEndPoint is not IPEndPoint remote || !Local(remote.Address))
        { client.Dispose(); throw new IOException("Only private IPv4 peers are accepted."); }
        var link = new Link(client, trusted);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            if (host)
                await link.tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = cert,
                    ClientCertificateRequired = true,
                    AllowRenegotiation = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, timeout.Token);
            else
                await link.tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "WindowRelay",
                    ClientCertificates = new X509CertificateCollection { cert },
                    AllowRenegotiation = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, timeout.Token);
            var peer = link.tls.RemoteCertificate ?? throw new AuthenticationException("No peer certificate.");
            if (!link.tls.IsMutuallyAuthenticated) throw new AuthenticationException("Two certificates required.");
            byte[] hello = new byte[4];
            if (trusted != null)
            {
                if (!trusted.Matches(peer)) throw new AuthenticationException("Unexpected PC identity.");
                await link.tls.WriteAsync("WA12"u8.ToArray(), timeout.Token);
                await link.tls.ReadExactlyAsync(hello, timeout.Token);
                if (!hello.AsSpan().SequenceEqual("WA12"u8)) throw new AuthenticationException("Both PCs must reconnect.");
                return link;
            }
            static string Print(X509Certificate c) => Convert.ToHexString(c.GetCertHash(HashAlgorithmName.SHA256).AsSpan(0, 12));
            string pair = host ? Print(cert) + "\n" + Print(peer) : Print(peer) + "\n" + Print(cert);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            if (!await confirm(pair).WaitAsync(timeout.Token)) throw new OperationCanceledException("Pairing declined.");
            bool enroll = remember?.Invoke() == true;
            var permissions = PowerPeer.Hello(power?.Actions ?? PowerAction.None);
            await link.tls.WriteAsync(enroll ? "WT12"u8.ToArray() : permissions, timeout.Token);
            await link.tls.ReadExactlyAsync(hello, timeout.Token);
            bool remoteEnroll = hello.AsSpan().SequenceEqual("WT12"u8);
            if (enroll != remoteEnroll) throw new IOException("Select Remember this PC on both PCs or neither, then pair again.");
            if (enroll)
            {
                link.Approved = new DeviceTrust(cert.Export(X509ContentType.Pfx), peer.GetCertHash(HashAlgorithmName.SHA256));
                await link.tls.WriteAsync(permissions, timeout.Token);
                await link.tls.ReadExactlyAsync(hello, timeout.Token);
            }
            var remoteActions = PowerPeer.ParseHello(hello);
            if (power != null && remoteActions != PowerAction.None && remoteActions == power.Actions)
            {
                timeout.CancelAfter(5000);
                link.PowerKey = await power.Exchange(link.tls, host, timeout.Token);
            }
            return link;
        }
        catch { link.Dispose(); throw; }
    }

    static void Validate(Kind type, int size)
    {
        if (!(type switch
        {
            Kind.Page => size is > 0 and <= PageLink.Limit,
            Kind.Drop => size is >= 3 and <= Offer.Limit + 1,
            Kind.Catalog => size is >= 1 and <= WindowEntry.MaxBytes,
            Kind.Pick => size == 16,
            Kind.Start or Kind.Selected => size is >= 2 and <= Offer.Limit,
            Kind.Subscribe or Kind.Ready => size == 1,
            Kind.Frame => size is > 0 and <= Video.MaxPacketBytes,
            Kind.Input => size == 16,
            Kind.Layout => size == WindowLayout.Bytes,
            Kind.Detail => size is > 4 and <= StillFrame.MaxPacket,
            Kind.DetailAck => size == 0,
            Kind.End or Kind.Shown or Kind.Ping or Kind.JpegOnly or Kind.Consumed => size == 0,
            _ => false
        })) throw new InvalidDataException("Unexpected message.");
    }

    public async Task Send(Kind type, Guid id, byte[]? bytes = null)
    {
        if (!Alive) return;
        if (Interlocked.Increment(ref pending) > 96) { Dispose(); return; }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(5000);
            var header = new byte[HeaderSize];
            header[0] = (byte)type;
            id.TryWriteBytes(header.AsSpan(1));
            int length = bytes?.Length ?? 0;
            Validate(type, length);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(17), length);
            await writes.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                await tls.WriteAsync(header, timeout.Token).ConfigureAwait(false);
                if (bytes != null) await tls.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
            }
            finally { writes.Release(); }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException) { Dispose(); }
        finally { Interlocked.Decrement(ref pending); }
    }
    public async Task<Packet> Read()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(9000);
        var header = new byte[HeaderSize];
        await tls.ReadExactlyAsync(header, timeout.Token);
        var type = (Kind)header[0];
        int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(17));
        Validate(type, size);
        byte[] data = new byte[size];
        if (size != 0) await tls.ReadExactlyAsync(data, timeout.Token);
        return new Packet(type, new Guid(header.AsSpan(1, 16)), data);
    }
    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel(); socket.Dispose(); tls.Dispose();
    }
}
