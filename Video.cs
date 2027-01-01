using System.Buffers.Binary;
using System.Runtime.InteropServices;
using global::Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace WindowRelay;

internal static class Video
{
    const string Library = "WindowVideo.dll";
    const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
    public static readonly bool Installed = File.Exists(Path.Combine(AppContext.BaseDirectory, Library));
    internal const int MaxWidth = 3840, MaxHeight = 2160;
    internal const int MaxPacketBytes = 8 * 1024 * 1024;
    internal static bool Fits(int width, int height) =>
        width is > 0 and <= MaxWidth && height is > 0 and <= MaxHeight;
    internal static Size StreamSize(int width, int height)
    {
        if (Fits(width, height)) return new(width, height);
        double ratio = Math.Min((double)MaxWidth / width, (double)MaxHeight / height);
        return new(Math.Max(1, (int)(width * ratio)), Math.Max(1, (int)(height * ratio)));
    }
    public static bool Supported(Size size) => size.Width >= 160 && size.Height >= 96 && Fits(size.Width, size.Height);
    public static int Rate(int fps) => fps is 30 or 60 or 120 or 144 or 240 ? fps : 60;

    [DllImport(Library), DefaultDllImportSearchPaths(Search)]
    static extern int EncodeSized(ref nint state, nint surface, int width, int height, int targetWidth, int targetHeight,
        int fps, int packetLimit, out nint bytes, out int count);
    [DllImport(Library), DefaultDllImportSearchPaths(Search)]
    internal static extern void FreeEncoder(nint state);
    [DllImport(Library), DefaultDllImportSearchPaths(Search)]
    static extern int Decode(ref nint state, nint hwnd, byte[] data, int length, int w, int h, int width, int height, Windows.Box rect);
    [DllImport(Library), DefaultDllImportSearchPaths(Search)]
    internal static extern void FreeDecoder(nint state);
    [DllImport(Library), DefaultDllImportSearchPaths(Search)]
    internal static extern int PresentStill(nint state, byte[] pixels, int length, int w, int h, int width, int height, Windows.Box rect);

    public static byte[] Compress(ref nint state, IDirect3DSurface surface, int w, int h, int fps)
    {
        nint ptr = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            var size = StreamSize(w, h);
            int hr = EncodeSized(ref state, ptr, w, h, size.Width, size.Height, fps, MaxPacketBytes, out var bytes, out int count);
            if (hr != 0) throw new InvalidOperationException($"Encoder error 0x{hr:X8}");
            byte[] result = GC.AllocateUninitializedArray<byte>(count);
            Marshal.Copy(bytes, result, 0, count);
            return result;
        }
        finally { Marshal.Release(ptr); }
    }

    public static Size ReadSize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 10 || bytes[0] != 1) throw new InvalidDataException("Invalid video header.");
        var size = new Size(BinaryPrimitives.ReadUInt16LittleEndian(bytes[1..]), BinaryPrimitives.ReadUInt16LittleEndian(bytes[3..]));
        if (!Supported(size) || ((size.Width | size.Height) & 1) != 0) throw new InvalidDataException("Invalid video size.");
        return size;
    }

    public static bool Present(ref nint state, nint handle, byte[] data, Size size, Size client, Rectangle viewport)
    {
        var dest = new Windows.Box { L = viewport.Left, T = viewport.Top, R = viewport.Right, B = viewport.Bottom };
        int hr = Decode(ref state, handle, data, data.Length, size.Width, size.Height, client.Width, client.Height, dest);
        if (hr < 0) throw new InvalidOperationException($"Decoder error 0x{hr:X8}");
        return hr == 0;
    }
}
