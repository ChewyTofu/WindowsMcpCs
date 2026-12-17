using System.Windows.Automation;

namespace WindowsMcpCs.Desktop;

/// <summary>
/// UI Automation tree walk used by Snapshot and label resolution.
/// Bounded depth/node count so a huge tree cannot stall a call;
/// truncation is reported in the output, never silent.
/// </summary>
internal static class UiTree
{
    public sealed record Node(string Name, string ControlType, int X, int Y,
        int Width, int Height, bool Enabled, int Depth,
        bool HasFocus = false, string WindowName = "");

    public static (List<Node> Nodes, bool Truncated) Walk(
        IntPtr? window, int maxDepth = 6, int maxNodes = 400)
    {
        var root = window is { } h && h != IntPtr.Zero
            ? AutomationElement.FromHandle(h)
            : AutomationElement.RootElement;
        var nodes = new List<Node>();
        var truncated = false;
        var queue = new Queue<(AutomationElement El, int Depth, string WindowName)>();
        queue.Enqueue((root, 0, ""));
        while (queue.Count > 0)
        {
            var (el, depth, windowName) = queue.Dequeue();
            try
            {
                var cur = el.Current;
                var r = cur.BoundingRectangle;
                // Depth-1 elements under the desktop root are top-level
                // windows; their name is the window_name of descendants,
                // matching the Python tree node's window_name.
                if (depth == 1 && window == null) windowName = cur.Name ?? "";
                nodes.Add(new Node(cur.Name ?? "", cur.ControlType?.ProgrammaticName ?? "",
                    (int)r.X, (int)r.Y, (int)r.Width, (int)r.Height, cur.IsEnabled, depth,
                    cur.HasKeyboardFocus, windowName));
            }
            catch { continue; }
            if (nodes.Count >= maxNodes) { truncated = queue.Count > 0; break; }
            if (depth >= maxDepth) continue;
            try
            {
                var children = el.FindAll(TreeScope.Children, Condition.TrueCondition);
                foreach (AutomationElement child in children)
                    queue.Enqueue((child, depth + 1, windowName));
            }
            catch { /* element vanished mid-walk */ }
        }
        return (nodes, truncated);
    }

    /// <summary>Finds a clickable point for an element label (exact, then contains).</summary>
    public static (int X, int Y)? FindLabel(string label, IntPtr? window = null)
    {
        var (nodes, _) = Walk(window, maxDepth: 8, maxNodes: 2000);
        var match = nodes.FirstOrDefault(n =>
                        string.Equals(n.Name, label, StringComparison.OrdinalIgnoreCase) &&
                        n.Width > 0 && n.Height > 0)
                    ?? nodes.FirstOrDefault(n =>
                        n.Name.Contains(label, StringComparison.OrdinalIgnoreCase) &&
                        n.Width > 0 && n.Height > 0);
        return match == null ? null : (match.X + match.Width / 2, match.Y + match.Height / 2);
    }

    public static bool AnyText(string text, IntPtr? window = null)
    {
        var (nodes, _) = Walk(window, maxDepth: 8, maxNodes: 2000);
        return nodes.Any(n => n.Name.Contains(text, StringComparison.OrdinalIgnoreCase));
    }
}
