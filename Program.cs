namespace WindowRelay;
static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length == 2 && args[0] is "--benchmark" or "--benchmark-pinned")
        {
            using var scheduling = new ReceiverScheduling(args[0] == "--benchmark-pinned");
            Environment.ExitCode = Benchmark.Run(args[1]);
            return;
        }
        if (args.Length == 2 && args[0] is "--self-test" or "--app-test")
        {
            Environment.ExitCode = SelfTest.Run(args[1], args[0] == "--app-test");
            return;
        }
        Application.Run(new Dashboard());
    }
}
