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
                e.Graphics.FillRectangle(Brushes.SkyBlue, (int)((Environment.TickCount64 + i * 37) % 1200), i * 22, 68, 16);
        }
    }

    public static int Run(string report)
    {
        using var source = new Motion { ClientSize = new Size(1280, 720), Text = "Window Relay motion test", ShowInTaskbar = false };
        using var viewer = new Viewer("Benchmark", false, _ => { });
        using var process = Process.GetCurrentProcess();
        int exit = 1;
        source.Shown += async (_, _) =>
        {
            using var stop = new CancellationTokenSource();
            try
            {
                int frames = 0;
                int idleFrames = 0;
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
                    if (stop.IsCancellationRequested) { idleFrames++; return; }
                    if (!viewer.Display(data)) return;
                    if (!viewer.Visible) viewer.Show();
                    viewer.Update();
                    frames++;
                    bytes += data.Length;
                }), message => failure = message, 120);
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
                File.WriteAllText(report, $"GPU video: {viewer.Hardware} {capture.FallbackReason} {frames / seconds:F1} fps, {bytes * 8 / seconds / 1e6:F2} Mbps, {1000 * consumed / frames:F2} CPU ms/frame, {consumed / seconds:F2} CPU cores, {frames} frames in {seconds:F2}s, {idleFrames} frames in 1s still");
                exit = 0;
            }
            catch (Exception ex) { File.WriteAllText(report, ex.ToString()); }
            finally { stop.Cancel(); source.Close(); }
        };
        Application.Run(source);
        return exit;
    }
}
