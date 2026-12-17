namespace WindowsMcpCs.Mcp;

/// <summary>
/// MCP sampling bridge for the Scrape tool. Program sets
/// <see cref="Handler"/> per request/session (AsyncLocal, so concurrent
/// sessions do not cross) when the client declared the sampling
/// capability in initialize; it stays null otherwise and Scrape falls
/// back to raw content, matching py tools/scrape.py. The handler takes
/// the prompt text and returns the sampled text, or null on failure.
/// </summary>
public static class Sampling
{
    private static readonly AsyncLocal<Func<string, Task<string?>>?> Current =
        new();

    public static Func<string, Task<string?>>? Handler
    {
        get => Current.Value;
        set => Current.Value = value;
    }
}

/// <summary>
/// Progress notifications for a long-running PowerShell call
/// (py tools/_shell_progress.py). Program sets <see cref="Reporter"/>
/// per request when the request carried a progressToken; the
/// dispatcher reports elapsed time every 15 seconds while the command
/// runs. Without a token nothing is reported.
/// </summary>
public static class Progress
{
    public const double IntervalSeconds = 15.0;

    private static readonly AsyncLocal<Func<double, string?, Task>?> Current =
        new();

    public static Func<double, string?, Task>? Reporter
    {
        get => Current.Value;
        set => Current.Value = value;
    }
}
