namespace WindowsMcpConfigGui;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string output = args.Length > 1
                    ? args[1]
                    : Path.Combine(Path.GetTempPath(), "windows-mcp-config-gui-self-test.toml");
                SelfTest.Run(output);
                Console.WriteLine($"SELF-TEST OK: {output}");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"SELF-TEST FAILED: {ex}");
                return 1;
            }
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }
}
