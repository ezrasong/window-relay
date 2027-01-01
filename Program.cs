namespace WindowRelay;
static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length == 2 && args[0] is "--benchmark" or "--benchmark-pinned" or "--benchmark-ultrawide")
        {
            using var scheduling = new ReceiverScheduling(args[0] == "--benchmark-pinned");
            Environment.ExitCode = Benchmark.Run(args[1], args[0] == "--benchmark-ultrawide");
            return;
        }
        if (args.Length == 2 && args[0] is "--self-test" or "--app-test")
        {
            Environment.ExitCode = SelfTest.Run(args[1], args[0] == "--app-test");
            return;
        }
        using var dashboard = new Dashboard();
        if (args is ["--tray"])
        {
            dashboard.ShowInTaskbar = false;
            dashboard.WindowState = FormWindowState.Minimized;
            dashboard.Shown += (_, _) => dashboard.StartInTray();
        }
        Application.Run(dashboard);
    }
}
