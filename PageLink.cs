using System.Text;

namespace WindowRelay;

internal sealed record PageLink
{
    public const int Limit = 8192;
    public string Address { get; }
    public string Host { get; }
    static readonly UTF8Encoding Utf8 = new(false, true);

    PageLink(Uri uri)
    {
        var builder = new UriBuilder(uri) { Host = uri.IdnHost };
        Address = builder.Uri.AbsoluteUri;
        Host = builder.Uri.Authority;
    }

    public static PageLink? Parse(string value)
    {
        if (value.Length is 0 or > Limit || value.Contains('\\') ||
            value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return null;
        try
        {
            var page = new PageLink(uri);
            return Utf8.GetByteCount(page.Address) <= Limit ? page : null;
        }
        catch (Exception e) when (e is UriFormatException or ArgumentException) { return null; }
    }

    public byte[] Pack() => Utf8.GetBytes(Address);

    public static PageLink Read(byte[] data)
    {
        try { return Parse(Utf8.GetString(data)) ?? throw new InvalidDataException("Invalid page address."); }
        catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid text.", e); }
    }
}
