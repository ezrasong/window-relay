using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WindowRelay;

// Local benchmark with generated pixels. Includes the cost of drawing the
// source, capture, encoding and presentation. Does not measure game FPS.
internal static class Benchmark
{
    [DllImport("dwmapi.dll")] static extern int DwmFlush();

    sealed class Motion : Form
    {
        protected override bool ShowWithoutActivation => true;
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.MidnightBlue);
            for (int i = 0; i < 32; ++i)
                e.Graphics.FillRectangle(Brushes.SkyBlue, (int)((Environment.TickCount64 + i * 37) % Math.Max(1, ClientSize.Width - 80)),
                    i * (ClientSize.Height / 32), 68, 16);
        }
    }

    public static int Run(string report, bool ultrawide)
    {
        using var source = new Motion { ClientSize = new Size(1280, 720), Text = "Window Relay motion test", ShowInTaskbar = false };
        using var viewer = new Viewer("Benchmark", false, _ => { });
        var target = new Size(3440, 1440);
        if (ultrawide)
        {
            var screen = Screen.AllScreens.MaxBy(s => s.WorkingArea.Width)!;
            source.FormBorderStyle = FormBorderStyle.None;
            source.StartPosition = viewer.StartPosition = FormStartPosition.Manual;
            source.Location = viewer.Location = screen.WorkingArea.Location + new Size(0, 10);
        }
        using var process = Process.GetCurrentProcess();
        int exit = 1;
        source.Shown += async (_, _) =>
        {
            using var stop = new CancellationTokenSource();
            try
            {
                if (ultrawide)
                    Windows.SetWindowPos(source.Handle, 1, source.Left, source.Top, target.Width, target.Height, 0x10);
                int frames = 0;
                int idleFrames = 0;
                int movingDetails = 0;
                long detailBytes = 0;
                StillFrame? still = null;
                Size pixels = Size.Empty;
                long bytes = 0;
                string? failure = null;
                var draw = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        if (DwmFlush() < 0) await Task.Delay(10);
                        await Post(() => source.Invalidate());
                    }
                });
                Task Post(Action operation)
                {
                    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    source.BeginInvoke(() =>
                    {
                        try { operation(); done.SetResult(); }
                        catch (Exception e) { done.SetException(e); }
                    });
                    return done.Task;
                }
                using var capture = new Capture(source.Handle, () => true, data => Post(() =>
                {
                    still = null;
                    if (stop.IsCancellationRequested) { idleFrames++; return; }
                    if (!viewer.Display(data)) return;
                    if (!viewer.Visible)
                    {
                        viewer.Show();
                        if (ultrawide)
                        {
                            Windows.SetWindowPos(viewer.Handle, 1, 0, 0, 0, 0, 0x13);
                            if (source.ClientSize != target || viewer.ClientSize != target ||
                                (viewer.Hardware && Video.ReadSize(data) != target))
                                failure = $"Expected 3440 x 1440. Source {source.ClientSize}, viewer {viewer.ClientSize}.";
                        }
                    }
                    viewer.Update();
                    frames++;
                    bytes += data.Length;
                }), message => failure = message, 120, layout: size => Post(() =>
                {
                    pixels = size;
                    viewer.SetLayout(new WindowLayout(size, WindowLayout.DpiOf(source.Handle)));
                }), detail: part =>
                {
                    if (!stop.IsCancellationRequested) Interlocked.Increment(ref movingDetails);
                    Interlocked.Add(ref detailBytes, part.Length);
                    var rgb = (still ??= new StillFrame(pixels)).Append(part);
                    return rgb == null ? Task.CompletedTask : Post(() => viewer.PresentStill(pixels, rgb));
                });
                await Task.Delay(1500);
                frames = 0; bytes = 0;
                var cpu = process.TotalProcessorTime;
                var timer = Stopwatch.StartNew();
                await Task.Delay(5000);
                double seconds = timer.Elapsed.TotalSeconds;
                var consumed = (process.TotalProcessorTime - cpu).TotalSeconds;
                stop.Cancel();
                await draw;
                if (failure != null || frames == 0) throw new Exception(failure ?? "No frames");
                await Task.Delay(250);
                idleFrames = 0;
                await Task.Delay(1000);
                File.WriteAllText(report, $"{viewer.ClientSize.Width} x {viewer.ClientSize.Height}, GPU video: {viewer.Hardware} {capture.FallbackReason} {frames / seconds:F1} fps, {bytes * 8 / seconds / 1e6:F2} Mbps, {1000 * consumed / frames:F2} CPU ms/frame, {consumed / seconds:F2} CPU cores, {frames} frames in {seconds:F2}s, {idleFrames} frames in 1s still");
                File.AppendAllText(report, $"\nLossless blocks during motion: {movingDetails}, correction bytes: {detailBytes}, still displayed: {viewer.ShowingStill}");
                exit = 0;
            }
            catch (Exception ex) { File.WriteAllText(report, ex.ToString()); }
            finally { stop.Cancel(); source.Close(); }
        };
        Application.Run(source);
        return exit;
    }
}
