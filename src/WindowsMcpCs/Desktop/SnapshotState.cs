namespace WindowsMcpCs.Desktop;

/// <summary>
/// Label coordinates from the last Snapshot that listed UI elements.
/// Label N is interactive element N; scrollable elements are numbered on
/// after the interactive ones (the order SnapshotState is fed in).
/// Screenshot, WaitFor and Scrape captures must not replace these labels.
/// </summary>
public static class SnapshotState
{
    private static readonly object Gate = new();
    private static List<(int X, int Y)>? _labels;

    public static bool HasState
    {
        get { lock (Gate) return _labels != null; }
    }

    public static void SetLabels(IReadOnlyList<(int X, int Y)> labels)
    {
        lock (Gate) _labels = new List<(int X, int Y)>(labels);
    }

    public static (int X, int Y) Resolve(int label)
    {
        lock (Gate)
        {
            if (_labels == null)
                throw new InvalidOperationException(
                    "Desktop state is empty. Please call Snapshot first.");
            if (label < 0 || label >= _labels.Count)
                throw new InvalidOperationException(
                    $"Failed to find element with label {label}: Label {label} out of range");
            return _labels[label];
        }
    }

    public static void Clear()
    {
        lock (Gate) _labels = null;
    }
}
