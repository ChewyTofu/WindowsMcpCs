namespace HashId;

/// <summary>Captures HashIdTool console output for MCP tool use.</summary>
public static class HashIdCapture
{
    private static readonly object Gate = new();

    public static (int ExitCode, string Output) Run(string[] args)
    {
        lock (Gate)
        {
            var oldOut = Console.Out;
            var oldErr = Console.Error;
            using var writer = new StringWriter();
            try
            {
                Console.SetOut(writer);
                Console.SetError(writer);
                var code = HashIdTool.Run(args);
                return (code, writer.ToString());
            }
            finally
            {
                Console.SetOut(oldOut);
                Console.SetError(oldErr);
            }
        }
    }
}
