namespace WindowRelay;
static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length == 2 && args[0] == "--self-test")
        {
            Environment.ExitCode = SelfTest.Run(args[1]);
            return;
        }
        Application.Run(new Dashboard());
    }
}
