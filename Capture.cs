using System.Drawing.Imaging;
using System.Diagnostics;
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
    readonly Func<Size, Task>? layout;
    readonly Func<byte[], Task>? detail;
    readonly SemaphoreSlim detailSlots = new(2, 2);
    CancellationTokenSource? refining;
    readonly object gate = new();
    internal void DetailAccepted()
    {
        if (detailSlots.CurrentCount < 2) detailSlots.Release();
    }
    Size announced;
    readonly Action<string> end;
    readonly SemaphoreSlim arrived = new(0, 1);
    readonly SemaphoreSlim? credits;
    readonly int fps;
    nint encoder;
    bool software;
    int pending;
    public bool IncludesPopups { get; }
    internal string? FallbackReason { get; private set; }
    Task? pump;
    Direct3D11CaptureFrame? prefetched;
    internal void Acknowledge()
    {
        if (credits != null && credits.CurrentCount < 2) credits.Release();
    }
    readonly CancellationTokenSource stop = new();
    int disposed;
    long next;
    public Capture(nint hwnd, Func<bool> permitted, Func<byte[], Task> send, Action<string> end, int frameRate = 0, bool flowControl = false, bool popups = false, Func<Size, Task>? layout = null, Func<byte[], Task>? detail = null)
    {
        this.permitted = permitted; this.send = send; this.end = end;
        this.layout = layout;
        this.detail = detail;
        fps = Video.Rate(frameRate);
        software = frameRate == 0 || !Video.Installed;
        if (flowControl) credits = new SemaphoreSlim(2, 2);
        if (!GraphicsCaptureSession.IsSupported()) throw new NotSupportedException("Window capture unavailable.");
        item = ForWindow(hwnd); size = item.Size;
        ValidateSize(size);
        device = CreateDevice();
        try
        {
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
            session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            IncludesPopups = popups && EnablePopups();
            SetUpdateInterval();
            pool.FrameArrived += OnFrame;
            item.Closed += OnClosed;
            session.StartCapture();
            pump = Task.Run(Pump);
        }
        catch { Dispose(); throw; }
    }

    // IGraphicsCaptureSession6.IncludeSecondaryWindows, Windows 11 24H2+.
    // Query the optional API at runtime to keep Windows 10 compatibility.
    unsafe bool EnablePopups()
    {
        var iid = new Guid("d7419236-be20-5e9f-bcd6-c4e98fd6afdc");
        if (Marshal.QueryInterface(((IWinRTObject)session).NativeObject.ThisPtr, ref iid, out var ptr) < 0) return false;
        try
        {
            var put = (delegate* unmanaged[Stdcall]<nint, byte, int>)(*(nint**)ptr)[7];
            return put(ptr, 1) >= 0;
        }
        finally { Marshal.Release(ptr); }
    }

    // IGraphicsCaptureSession5 is optional on Windows 10. Request updates
    // above 60 Hz only when the hardware path can consume them.
    unsafe void SetUpdateInterval()
    {
        var iid = new Guid("67c0ea62-1f85-5061-925a-239be0ac09cb");
        if (Marshal.QueryInterface(((IWinRTObject)session).NativeObject.ThisPtr, ref iid, out var ptr) < 0) return;
        try
        {
            var put = (delegate* unmanaged[Stdcall]<nint, long, int>)(*(nint**)ptr)[7];
            _ = put(ptr, software ? 600000 : 10000);
        }
        finally { Marshal.Release(ptr); }
    }

    void OnClosed(GraphicsCaptureItem sender, object args) => end("Source closed.");
    static void ValidateSize(WindowsSize s)
    {
        if (s.Width is < 1 or > 8192 || s.Height is < 1 or > 8192 || (long)s.Width * s.Height > 18_000_000)
            throw new InvalidOperationException("Unsupported window size.");
    }

    void OnFrame(Direct3D11CaptureFramePool sender, object args)
    {
        if (Interlocked.Exchange(ref pending, 1) == 0) arrived.Release();
        if (Volatile.Read(ref refining) != null)
            lock (gate) refining?.Cancel();
    }

    // Coalesce frame notifications, keeping the final change even when it falls
    // inside the pacing interval. Idle windows have no timer doing screen reads.
    async Task Pump()
    {
        using var timer = new FrameTimer();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (prefetched == null)
                {
                    await arrived.WaitAsync(stop.Token);
                    Interlocked.Exchange(ref pending, 0);
                }
                if (credits != null) await credits.WaitAsync(stop.Token);
                var delay = next - Stopwatch.GetTimestamp();
                if (delay > 0) timer.Wait(delay);
                stop.Token.ThrowIfCancellationRequested();
                await SendLatest();
            }
        }
        catch (Exception e) { if (Volatile.Read(ref disposed) == 0) end("Capture stopped. " + e.Message); }
        finally
        {
            prefetched?.Dispose();
            ResetEncoder();
        }
    }

    async Task SendLatest()
    {
        using var first = prefetched ?? pool.TryGetNextFrame();
        prefetched = null;
        if (first == null) { Acknowledge(); return; }
        using var second = pool.TryGetNextFrame();
        var frame = second ?? first;
        if (second != null) first.Dispose();
        if (!permitted()) { end("Sharing stopped by the window rules."); return; }
        var s = frame.ContentSize;
        ValidateSize(s);
        if (s.Width != size.Width || s.Height != size.Height)
        {
            size = s;
            ResetEncoder();
            frame.Dispose();
            pool.Recreate(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, s);
            Acknowledge();
            return;
        }
        if (layout != null && (s.Width != announced.Width || s.Height != announced.Height))
        {
            announced = new Size(s.Width, s.Height);
            await layout(announced).WaitAsync(stop.Token);
        }
        var now = Stopwatch.GetTimestamp();
        if (!software)
        {
            byte[]? packet = null;
            try { packet = Video.Compress(ref encoder, frame.Surface, s.Width, s.Height, fps); }
            catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                FallbackReason = e.Message;
                software = true;
            }
            if (packet != null)
            {
                next = now + Stopwatch.Frequency / fps;
                if (!stop.IsCancellationRequested && permitted()) await send(packet).WaitAsync(stop.Token);
                await Refine(frame);
                return;
            }
        }
        ResetEncoder();
        next = now + Stopwatch.Frequency / 15;
        using var cpu = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);
        if (Volatile.Read(ref disposed) != 0) return;
        var jpeg = Encode(cpu);
        if (Volatile.Read(ref disposed) == 0 && permitted()) await send(jpeg).WaitAsync(stop.Token);
        await Refine(frame, cpu);
    }

    // Keep one pool frame until motion resumes. No GPU readback in the
    // hardware motion path. Wait longer than a typical caret blink.
    async Task Refine(Direct3D11CaptureFrame frame, SoftwareBitmap? existing = null)
    {
        if (detail == null || !Video.Fits(size.Width, size.Height)) return;
        while (await arrived.WaitAsync(650, stop.Token))
        {
            Interlocked.Exchange(ref pending, 0);
            // A delayed notification can refer to the second frame we already
            // drained. Keep the current frame until a real successor arrives.
            prefetched = pool.TryGetNextFrame();
            if (prefetched != null) return;
        }
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        lock (gate) refining = idle;
        try
        {
            if (Volatile.Read(ref pending) != 0 || !permitted()) return;
            using var copy = existing == null ? await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface) : null;
            var snapshot = existing ?? copy!;
            if (idle.IsCancellationRequested || snapshot.PixelWidth != size.Width || snapshot.PixelHeight != size.Height) return;
            var pixels = GC.AllocateUninitializedArray<byte>(size.Width * size.Height * 4);
            snapshot.CopyToBuffer(pixels.AsBuffer());
            foreach (var part in StillFrame.Packets(pixels))
            {
                idle.Token.ThrowIfCancellationRequested();
                if (credits != null && !await detailSlots.WaitAsync(1000, idle.Token)) return;
                if (idle.IsCancellationRequested || !permitted())
                {
                    if (credits != null) DetailAccepted();
                    return;
                }
                await detail(part).WaitAsync(idle.Token);
            }
        }
        catch (OperationCanceledException) when (idle.IsCancellationRequested) { }
        catch (COMException) { } // A failed optional surface copy leaves live video usable.
        finally { lock (gate) refining = null; }
    }

    void ResetEncoder()
    {
        if (encoder == 0) return;
        Video.FreeEncoder(encoder);
        encoder = 0;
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
                    var target = Video.StreamSize(w, h);
                    using Bitmap? small = target == src.Size ? null : new Bitmap(src, target);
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
        // Return all frames before closing the pool on its owning thread.
        pump?.GetAwaiter().GetResult();
        session?.Dispose();
        pool?.Dispose();
        device.Dispose();
    }
}

// A local high-resolution wait avoids changing the global Windows timer period.
internal sealed class FrameTimer : IDisposable
{
    [DllImport("kernel32.dll")]
    static extern Microsoft.Win32.SafeHandles.SafeWaitHandle CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
    [DllImport("kernel32.dll")]
    static extern bool SetWaitableTimer(Microsoft.Win32.SafeHandles.SafeWaitHandle timer, ref long due, int period, nint callback, nint arg, bool resume);
    EventWaitHandle? timer;
    public void Dispose() => timer?.Dispose();
    public void Wait(long ticks)
    {
        if (timer == null)
        {
            var handle = CreateWaitableTimerExW(0, 0, 2, 0x100002);
            if (handle.IsInvalid) { Thread.Sleep(TimeSpan.FromSeconds((double)ticks / Stopwatch.Frequency)); return; }
            timer = new EventWaitHandle(false, EventResetMode.AutoReset) { SafeWaitHandle = handle };
        }
        long due = -Math.Max(1, ticks * 10000000 / Stopwatch.Frequency);
        if (SetWaitableTimer(timer.SafeWaitHandle, ref due, 0, 0, 0, false)) timer.WaitOne(100);
    }
}
