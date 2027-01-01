using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace WindowRelay;

// Capture dimensions before the encoder's resolution limit and even-pixel
// padding. Only the active stream needs this information.
internal readonly record struct WindowLayout(Size Pixels, int Dpi)
{
    public const int Bytes = 6;
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint hwnd);

    internal static int DpiOf(nint hwnd) =>
        GetDpiForWindow(hwnd) is >= 96 and <= 480 and var dpi ? (int)dpi : 96;

    internal Size At(int targetDpi) => ConvertSize(Pixels, Dpi, targetDpi);
    internal Size ToSource(Size client, int viewerDpi) => ConvertSize(client, viewerDpi, Dpi);
    static Size ConvertSize(Size size, int from, int to) =>
        new(Math.Max(1, (size.Width * to + from / 2) / from), Math.Max(1, (size.Height * to + from / 2) / from));

    public byte[] Pack()
    {
        Validate();
        byte[] data = new byte[Bytes];
        BinaryPrimitives.WriteUInt16LittleEndian(data, (ushort)Pixels.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), (ushort)Pixels.Height);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), (ushort)Dpi);
        return data;
    }

    public static WindowLayout Read(ReadOnlySpan<byte> data)
    {
        if (data.Length != Bytes) throw new InvalidDataException("Missing layout data.");
        var layout = new WindowLayout(new(BinaryPrimitives.ReadUInt16LittleEndian(data),
            BinaryPrimitives.ReadUInt16LittleEndian(data[2..])), BinaryPrimitives.ReadUInt16LittleEndian(data[4..]));
        layout.Validate();
        return layout;
    }

    void Validate()
    {
        if (Pixels.Width is < 1 or > 8192 || Pixels.Height is < 1 or > 8192 ||
            Pixels.Width * Pixels.Height > 18_000_000 || Dpi is < 96 or > 480)
            throw new InvalidDataException("Invalid source window layout.");
    }
}
