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
    public static bool Supported(Size size) => size.Width is >= 160 and <= 1920 && size.Height is >= 96 and <= 1200;
    public static int Rate(int fps) => fps is 30 or 60 or 120 or 144 or 240 ? fps : 60;

    [DllImport(Library), DefaultDllImportSearchPaths(Search)]
    static extern int Encode(ref nint state, nint surface, int width, int height, int fps, out nint bytes, out int count);
    [DllImport(Library), DefaultDllImportSearchPaths(Search)]
    internal static extern void FreeEncoder(nint state);
    [DllImport(Library), DefaultDllImportSearchPaths(Search)]
    static extern int Decode(ref nint state, nint hwnd, byte[] data, int length, int w, int h, int width, int height, Windows.Box rect);
    [DllImport(Library), DefaultDllImportSearchPaths(Search)]
    internal static extern void FreeDecoder(nint state);

    public static byte[] Compress(ref nint state, IDirect3DSurface surface, int w, int h, int fps)
    {
        nint ptr = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            int hr = Encode(ref state, ptr, w, h, fps, out var bytes, out int count);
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
