using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using global::Windows.Graphics.Capture;
using global::Windows.Graphics.DirectX;
using global::Windows.Graphics.DirectX.Direct3D11;
using global::Windows.Graphics.Imaging;
using WinRT;

using WindowsSize = global::Windows.Graphics.SizeInt32;

namespace WindowRelay;

internal sealed class Capture : IDisposable
{
    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(nint adapter, int driver, nint software, uint flags, nint levels,
        uint count, uint sdk, out nint device, out int level, out nint context);
    [DllImport("d3d11.dll")]
    static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint device);

    static IDirect3DDevice CreateDevice()
    {
        Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, 1, 0, 32, 0, 0, 7, out var d, out _, out var ctx));
        nint dxgi = 0, rt = 0;
        try
        {
            Guid iid = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d, ref iid, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out rt));
            return MarshalInterface<IDirect3DDevice>.FromAbi(rt);
        }
        finally
        {
            if (rt != 0) Marshal.Release(rt);
            if (dxgi != 0) Marshal.Release(dxgi);
            Marshal.Release(ctx); Marshal.Release(d);
        }
    }

    static unsafe GraphicsCaptureItem ForWindow(nint window)
    {
        using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        Guid interop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(factory.ThisPtr, ref interop, out var ptr));
        nint item = 0;
        try
        {
            var vtable = *(nint**)ptr;
            var create = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtable[3];
            Guid id = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
            Marshal.ThrowExceptionForHR(create(ptr, window, &id, &item));
            return GraphicsCaptureItem.FromAbi(item);
        }
        finally { if (item != 0) Marshal.Release(item); Marshal.Release(ptr); }
    }

    readonly IDirect3DDevice device;
    readonly GraphicsCaptureItem item;
    readonly Direct3D11CaptureFramePool pool;
    readonly GraphicsCaptureSession session;
    WindowsSize size;
    readonly Func<bool> permitted;
    readonly Func<byte[], Task> send;
    readonly Action<string> end;
    readonly SemaphoreSlim arrived = new(0, 1);
    readonly CancellationTokenSource stop = new();
    int disposed;
    long next;
    public Capture(nint hwnd, Func<bool> permitted, Func<byte[], Task> send, Action<string> end)
    {
        this.permitted = permitted; this.send = send; this.end = end;
        if (!GraphicsCaptureSession.IsSupported()) throw new NotSupportedException("Window capture unavailable.");
        item = ForWindow(hwnd); size = item.Size;
        ValidateSize(size);
        device = CreateDevice();
        try
        {
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
            session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            pool.FrameArrived += OnFrame;
            item.Closed += OnClosed;
            session.StartCapture();
            _ = Task.Run(Pump);
        }
        catch { Dispose(); throw; }
    }

    void OnClosed(GraphicsCaptureItem sender, object args) => end("Source closed.");
    static void ValidateSize(WindowsSize s)
    {
        if (s.Width is < 1 or > 8192 || s.Height is < 1 or > 8192 || (long)s.Width * s.Height > 18_000_000)
            throw new InvalidOperationException("Unsupported window size.");
    }

    void OnFrame(Direct3D11CaptureFramePool sender, object args)
    {
        try { arrived.Release(); }
        catch (SemaphoreFullException) { } // One wake-up is enough to drain both frame slots.
    }

    // Coalesce frame notifications, keeping the final change even when it falls
    // inside the pacing interval. Idle windows have no timer doing screen reads.
    async Task Pump()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await arrived.WaitAsync(stop.Token);
                var delay = next - Environment.TickCount64;
                if (delay > 0) await Task.Delay((int)delay, stop.Token);
                await SendLatest();
            }
        }
        catch (Exception e) { if (Volatile.Read(ref disposed) == 0) end("Capture stopped. " + e.Message); }
    }

    async Task SendLatest()
    {
        using var first = pool.TryGetNextFrame();
        if (first == null) return;
        using var second = pool.TryGetNextFrame();
        var frame = second ?? first;
        if (second != null) first.Dispose();
        if (!permitted()) { end("Sharing stopped by the window rules."); return; }
        var s = frame.ContentSize;
        ValidateSize(s);
        if (s.Width != size.Width || s.Height != size.Height)
        {
            size = s;
            frame.Dispose();
            pool.Recreate(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, s);
            return;
        }
        next = Environment.TickCount64 + 65;
        using var cpu = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);
        if (Volatile.Read(ref disposed) != 0) return;
        var jpeg = Encode(cpu);
        if (Volatile.Read(ref disposed) == 0 && permitted()) await send(jpeg);
    }

    static byte[] Encode(SoftwareBitmap image)
    {
        int w = image.PixelWidth, h = image.PixelHeight;
        var data = System.Buffers.ArrayPool<byte>.Shared.Rent(checked(w * h * 4));
        try
        {
            image.CopyToBuffer(data.AsBuffer(0, w * h * 4));
            unsafe
            {
                fixed (byte* p = data)
                {
                    using var src = new Bitmap(w, h, 4 * w, PixelFormat.Format32bppRgb, (nint)p);
                    double ratio = Math.Min(1, Math.Min(1920.0 / w, 1200.0 / h));
                    using Bitmap? small = ratio == 1 ? null : new Bitmap(src, Math.Max(1, (int)(w * ratio)), Math.Max(1, (int)(h * ratio)));
                    using var memory = new MemoryStream();
                    (small ?? src).Save(memory, ImageFormat.Jpeg);
                    return memory.ToArray();
                }
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(data, true); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel();
        item.Closed -= OnClosed;
        if (pool != null) pool.FrameArrived -= OnFrame;
        session?.Dispose(); pool?.Dispose(); device.Dispose();
    }
}
