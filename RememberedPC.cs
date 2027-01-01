using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace WindowRelay;

internal sealed record DeviceTrust(byte[] Identity, byte[] PeerHash)
{
    internal bool Matches(X509Certificate remote) => remote is X509Certificate2 cert &&
        DateTime.Now >= cert.NotBefore && DateTime.Now <= cert.NotAfter &&
        CryptographicOperations.FixedTimeEquals(PeerHash, cert.GetCertHash(HashAlgorithmName.SHA256));

    internal X509Certificate2 Certificate()
    {
        var cert = new X509Certificate2(Identity);
        if (cert.HasPrivateKey && DateTime.Now >= cert.NotBefore && DateTime.Now <= cert.NotAfter) return cert;
        cert.Dispose();
        throw new AuthenticationException("Saved identity expired. Pair both PCs again.");
    }
}

internal sealed record RememberedPC(DeviceTrust Trust, bool Hosting, string Address, bool ReceiveOnly,
    bool AltTab, bool Control, string? HostAdapter = null)
{
    static readonly byte[] purpose = "WindowRelay.Reconnect.v1"u8.ToArray();

    internal string Protect()
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(this);
        try { return Convert.ToBase64String(ProtectedData.Protect(data, purpose, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static RememberedPC Open(string saved)
    {
        byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(saved), purpose, DataProtectionScope.CurrentUser);
        try
        {
            var pc = JsonSerializer.Deserialize<RememberedPC>(data);
            if (pc?.Trust is not { PeerHash.Length: 32, Identity.Length: > 0 } ||
                !IPAddress.TryParse(pc.Address, out var address) || !Link.Local(address) ||
                IPAddress.IsLoopback(address) || address.ToString() != pc.Address || pc.ReceiveOnly && pc.Control)
                throw new InvalidDataException("Invalid remembered PC.");
            using var cert = pc.Trust.Certificate();
            return pc;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}
