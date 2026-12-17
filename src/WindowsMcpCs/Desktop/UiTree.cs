using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace WindowsMcpCs.Desktop;

/// <summary>One element for WaitFor matching (contract with system area).</summary>
public sealed record UiNodeInfo(
    string Name, string Value, bool Enabled, bool Focused, string ControlType,
    string WindowName = "", string MetadataText = "");

/// <summary>
/// UI Automation capture ported from py tree/service.py + desktop/service.py
/// get_state: every top-level window is listed, the active window (plus
/// taskbar/desktop/dialog handles, and region-intersecting windows) is
/// walked into interactive/scrollable nodes with a semantic tree, under
/// the WINDOWS_MCP_MAX_TREE_ELEMENTS budget (default 500).
/// </summary>
public static class UiTree
{
    static UiTree()
    {
        try
        {
            var raw = Environment.GetEnvironmentVariable(
                "WINDOWS_MCP_UIA_TRANSACTION_TIMEOUT_MS")?.Trim();
            var ms = int.TryParse(raw, out var parsed) && parsed >= 1 ? parsed : 5000;
            _ = ms; // TransactionTimeout is .NET Framework-only; UIA calls rely on element timeouts
        }
        catch { /* older runtime without the knob */ }
    }


    private static List<AutomationElement> WalkerChildren(AutomationElement element)
    {
        var result = new List<AutomationElement>();
        var child = TreeWalker.ControlViewWalker.GetFirstChild(element);
        while (child != null)
        {
            result.Add(child);
            child = TreeWalker.ControlViewWalker.GetNextSibling(child);
        }
        return result;
    }


    // LegacyIAccessible pattern/properties are not in the .NET UIA client
    // surface; use their well-known UIA ids (pattern 10018, props 30091+).
    private static readonly AutomationPattern LegacyPattern =
        AutomationPattern.LookupById(10018);
    private static readonly AutomationProperty LegacyRoleProperty =
        AutomationProperty.LookupById(30097);
    private static readonly AutomationProperty LegacyValueProperty =
        AutomationProperty.LookupById(30100);
    private static readonly AutomationProperty LegacyDefaultActionProperty =
        AutomationProperty.LookupById(30092);
    private static readonly AutomationProperty LegacyStateProperty =
        AutomationProperty.LookupById(30099);

    // ---- Node model (tree/views.py) ----

    internal sealed class ElementNode
    {
        public string Name = "";
        public string ControlType = "";
        public string WindowName = "";
        public Rectangle Bounds;
        public (int X, int Y) Center;
        public Dictionary<string, object?> Metadata = new();
        public bool IsScrollable;

        public ElementNode CloneWithBounds(Rectangle bounds) => new()
        {
            Name = Name,
            ControlType = ControlType,
            WindowName = WindowName,
            Bounds = bounds,
            Center = CenterOf(bounds),
            Metadata = Metadata,
            IsScrollable = IsScrollable,
        };
    }

    internal sealed class SemanticNode
    {
        public string ControlType = "";
        public string ElementType = "";
        public string Name = "";
        public string WindowName = "";
        public (int X, int Y)? Center;
        public Rectangle? Bounds;
        public Dictionary<string, object?> Metadata = new();
        public List<SemanticNode> Children = new();
        public ElementNode? Element;
    }

    internal sealed record WindowEntry(
        string Name, int Depth, string Status, int Width, int Height,
        long Handle, uint Pid, bool IsBrowser, Rectangle Bounds);

    internal sealed class TreeCapture
    {
        public List<ElementNode> Interactive = new();
        public List<ElementNode> Scrollable = new();
        public List<(string Text, string WindowName)> DomInformative = new();
        public ElementNode? DomNode;
        public bool? DomVerticalScrollable;
        public double DomVerticalPercent;
        public SemanticNode? SemanticRoot;
        public bool Truncated;
        public int ElementLimit;
        public List<long> FailedHandles = new();
        public Dictionary<long, string> FailedWindows = new();
    }

    internal sealed class SnapshotCapture
    {
        public List<WindowEntry> Windows = new();
        public WindowEntry? ActiveWindow;
        public TreeCapture Tree = new();
        public (int X, int Y)? Cursor;
        public List<DisplayRect> Displays = new();
    }

    internal static (int X, int Y) CenterOf(Rectangle r) =>
        (r.Left + r.Width / 2, r.Top + r.Height / 2);

    private sealed class Budget
    {
        public int Limit { get; }
        public int Count { get; private set; }
        public bool Truncated { get; private set; }
        public bool Exhausted => Count >= Limit;
        public int Remaining => Math.Max(0, Limit - Count);

        public Budget(int limit) => Limit = Math.Max(1, limit);

        public bool TryConsume(int amount = 1)
        {
            if (amount <= 0) return !Exhausted;
            if (Exhausted) { Truncated = true; return false; }
            if (amount > Remaining)
            {
                Count = Limit;
                Truncated = true;
                return false;
            }
            Count += amount;
            if (Exhausted) Truncated = true;
            return true;
        }
    }

    internal static int ResolveMaxTreeElements()
    {
        var raw = Environment.GetEnvironmentVariable(
            "WINDOWS_MCP_MAX_TREE_ELEMENTS") ?? "";
        if (raw.Trim().Length == 0) return 500;
        if (!int.TryParse(raw.Trim(), out var parsed) || parsed < 1) return 500;
        return parsed;
    }

    private static HashSet<string> ExcludedProcessNames()
    {
        var raw = Environment.GetEnvironmentVariable(
            "WINDOWS_MCP_EXCLUDE_PROCESSES") ?? "";
        return raw.Split(',')
            .Select(p => p.Trim().ToLowerInvariant())
            .Where(p => p.Length > 0)
            .ToHashSet();
    }

    private static bool IsTimeout(Exception ex) =>
        ex.HResult is -2146233083 or -2147417825 or unchecked((int)0x800705B4) ||
        ex is TimeoutException;

    private static bool IsDeadElement(Exception ex) => ex.HResult is
        -2147220991 or -2147483629 or -2147418360 or -2147418105 or
        -2147418094 or -2147418106 or unchecked((int)0x800401FD) or
        unchecked((int)0x800401F0);

    // ---- Window enumeration (desktop/service.py) ----

    internal static List<IntPtr> ControlsHandles()
    {
        var handles = new List<IntPtr>();
        var ownPid = (uint)Environment.ProcessId;
        Win32.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (Win32.IsWindow(hwnd) && Win32.IsWindowVisible(hwnd) &&
                    Win32.IsWindowOnCurrentDesktop(hwnd) &&
                    Win32.WindowPid(hwnd) != ownPid)
                    handles.Add(hwnd);
            }
            catch { /* skip invalid handles */ }
            return true;
        }, IntPtr.Zero);
        foreach (var className in new[]
                 { "Progman", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            var hwnd = Win32.FindWindow(className, null);
            if (hwnd != IntPtr.Zero) handles.Add(hwnd);
        }
        return handles.Distinct().ToList();
    }

    private static bool IsBrowserProcess(uint pid)
    {
        var name = Win32.ProcessNameForPid(pid).ToLowerInvariant();
        return name is "chrome.exe" or "msedge.exe" or "firefox.exe";
    }

    private static string WindowStatus(IntPtr hwnd)
    {
        if (Win32.IsIconic(hwnd)) return "Minimized";
        if (Win32.IsZoomed(hwnd)) return "Maximized";
        if (Win32.IsWindowVisible(hwnd)) return "Normal";
        return "Hidden";
    }

    private static bool IsOverlayWindow(AutomationElement element)
    {
        var name = (element.Current.Name ?? "").Trim();
        if (name.Contains("Overlay")) return true;
        if (name.Length > 0) return false;
        var children = WalkerChildren(element);
        return children.Count == 0;
    }

    internal static (List<WindowEntry> Windows, HashSet<long> Handles) GetWindows(
        List<IntPtr>? controlsHandles = null)
    {
        var windows = new List<WindowEntry>();
        var windowHandles = new HashSet<long>();
        try
        {
            controlsHandles ??= ControlsHandles();
            var excluded = ExcludedProcessNames();
            for (var depth = 0; depth < controlsHandles.Count; depth++)
            {
                var hwnd = controlsHandles[depth];
                if (excluded.Count > 0)
                {
                    var processName = Win32.WindowProcessName(hwnd);
                    if (processName.Length > 0 &&
                        excluded.Contains(processName.ToLowerInvariant()))
                        continue;
                }
                AutomationElement child;
                try { child = AutomationElement.FromHandle(hwnd); }
                catch { continue; }
                if (IsOverlayWindow(child)) continue;
                var controlType = child.Current.ControlType;
                if (controlType != ControlType.Window &&
                    controlType != ControlType.Pane)
                    continue;
                if (!child.TryGetCurrentPattern(
                        WindowPattern.Pattern, out _))
                    continue;
                var status = WindowStatus(hwnd);
                var rect = child.Current.BoundingRectangle;
                var bounds = ToRectangle(rect);
                if ((bounds.Width == 0 || bounds.Height == 0) &&
                    status != "Minimized")
                    continue;
                var pid = (uint)child.Current.ProcessId;
                windows.Add(new WindowEntry(
                    child.Current.Name ?? "", depth, status,
                    bounds.Width, bounds.Height, hwnd.ToInt64(), pid,
                    IsBrowserProcess(pid), bounds));
                windowHandles.Add(hwnd.ToInt64());
            }
        }
        catch
        {
            // Python get_windows drops the whole list on a mid-loop failure
            // but keeps the handles gathered so far.
            windows = new List<WindowEntry>();
        }
        return (windows, windowHandles);
    }

    internal static Rectangle ToRectangle(System.Windows.Rect rect) =>
        Rectangle.FromLTRB(
            (int)rect.Left, (int)rect.Top, (int)rect.Right, (int)rect.Bottom);

    internal static WindowEntry? GetActiveWindow(List<WindowEntry>? windows = null)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                windows ??= GetWindows().Windows;
                var foreground = Win32.GetForegroundWindow();
                if (foreground == IntPtr.Zero)
                {
                    Thread.Sleep(100);
                    continue;
                }
                var excluded = ExcludedProcessNames();
                if (excluded.Count > 0)
                {
                    var processName = Win32.WindowProcessName(foreground);
                    if (processName.Length > 0 &&
                        excluded.Contains(processName.ToLowerInvariant()))
                    {
                        Thread.Sleep(100);
                        continue;
                    }
                }
                if (Win32.WindowClass(foreground) == "Progman") return null;
                foreach (var window in windows)
                    if (window.Handle == foreground.ToInt64()) return window;
                var element = AutomationElement.FromHandle(foreground);
                var bounds = ToRectangle(element.Current.BoundingRectangle);
                var pid = (uint)element.Current.ProcessId;
                return new WindowEntry(
                    element.Current.Name ?? "", 0, WindowStatus(foreground),
                    bounds.Width, bounds.Height, foreground.ToInt64(), pid,
                    IsBrowserProcess(pid), bounds);
            }
            catch (Exception ex)
            {
                if (IsTimeout(ex)) break;
                Thread.Sleep(100);
            }
        }
        return null;
    }

    // ---- Capture orchestration (Desktop.get_state, sans screenshot) ----

    internal static SnapshotCapture Capture(
        bool useDom, bool useUiTree, Rectangle? region)
    {
        if (useDom && !useUiTree)
            throw new ArgumentException("use_dom=True requires use_ui_tree=True");
        var result = new SnapshotCapture { Displays = DisplayInfo.Displays() };
        List<IntPtr> controlsHandles;
        HashSet<long> windowsHandles;
        if (useUiTree)
        {
            controlsHandles = ControlsHandles();
            (result.Windows, windowsHandles) = GetWindows(controlsHandles);
            result.ActiveWindow = GetActiveWindow(result.Windows);
        }
        else
        {
            controlsHandles = new List<IntPtr>();
            windowsHandles = new HashSet<long>();
        }
        if (result.ActiveWindow != null)
        {
            var active = result.ActiveWindow;
            var index = result.Windows.FindIndex(w => w.Handle == active.Handle);
            if (index >= 0) result.Windows.RemoveAt(index);
        }

        if (useUiTree)
        {
            var otherHandles = controlsHandles
                .Select(h => h.ToInt64())
                .Where(h => !windowsHandles.Contains(h))
                .ToHashSet();
            long? activeHandle = result.ActiveWindow?.Handle;
            if (activeHandle is { } ah) otherHandles.Remove(ah);
            long? treeActiveHandle = activeHandle;
            if (region is { } regionRect)
            {
                var activeInRegion = result.ActiveWindow != null &&
                    ClipToRegion(result.ActiveWindow.Bounds, regionRect) != null;
                treeActiveHandle = activeInRegion ? activeHandle : null;
                foreach (var window in result.Windows)
                    if (ClipToRegion(window.Bounds, regionRect) != null)
                        otherHandles.Add(window.Handle);
            }
            var zOrder = new Dictionary<long, int>();
            for (var i = 0; i < controlsHandles.Count; i++)
                zOrder.TryAdd(controlsHandles[i].ToInt64(), i);
            var orderedOther = otherHandles
                .OrderBy(h => zOrder.TryGetValue(h, out var i) ? i : zOrder.Count)
                .ToList();
            result.Tree = WalkWindows(treeActiveHandle, orderedOther, useDom);
            if (result.Tree.FailedHandles.Count > 0)
            {
                var known = result.ActiveWindow == null
                    ? result.Windows
                    : new List<WindowEntry> { result.ActiveWindow }
                        .Concat(result.Windows).ToList();
                var failed = result.Tree.FailedHandles.ToHashSet();
                result.Tree.FailedWindows = known
                    .Where(w => failed.Contains(w.Handle) && w.Name.Length > 0)
                    .GroupBy(w => w.Handle)
                    .ToDictionary(g => g.Key, g => g.First().Name);
            }
        }

        if (region is { } clip)
        {
            result.ActiveWindow = FilterWindow(result.ActiveWindow, clip);
            result.Windows = result.Windows
                .Select(w => FilterWindow(w, clip))
                .Where(w => w != null)
                .Select(w => w!)
                .ToList();
            if (useUiTree) result.Tree = FilterTree(result.Tree, clip);
        }

        var cursor = Win32.CursorPos();
        result.Cursor = region is { } r &&
                        !(cursor.X >= r.Left && cursor.X < r.Right &&
                          cursor.Y >= r.Top && cursor.Y < r.Bottom)
            ? null
            : cursor;
        return result;
    }

    private static Rectangle? ClipToRegion(Rectangle box, Rectangle region)
    {
        var left = Math.Max(box.Left, region.Left);
        var top = Math.Max(box.Top, region.Top);
        var right = Math.Min(box.Right, region.Right);
        var bottom = Math.Min(box.Bottom, region.Bottom);
        if (right <= left || bottom <= top) return null;
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private static WindowEntry? FilterWindow(WindowEntry? window, Rectangle region)
    {
        if (window == null) return null;
        var clipped = ClipToRegion(window.Bounds, region);
        if (clipped is not { } bounds) return null;
        return window with
        {
            Bounds = bounds,
            Width = bounds.Width,
            Height = bounds.Height,
        };
    }

    private static TreeCapture FilterTree(TreeCapture tree, Rectangle region)
    {
        var clippedByOriginal = new Dictionary<ElementNode, ElementNode>();
        List<ElementNode> FilterList(List<ElementNode> nodes)
        {
            var filtered = new List<ElementNode>();
            foreach (var node in nodes)
            {
                var clipped = ClipToRegion(node.Bounds, region);
                if (clipped is not { } bounds) continue;
                var copy = node.CloneWithBounds(bounds);
                filtered.Add(copy);
                clippedByOriginal[node] = copy;
            }
            return filtered;
        }

        var interactive = FilterList(tree.Interactive);
        var scrollable = FilterList(tree.Scrollable);
        ElementNode? domNode = null;
        if (tree.DomNode != null &&
            ClipToRegion(tree.DomNode.Bounds, region) is { } domBounds)
            domNode = tree.DomNode.CloneWithBounds(domBounds);

        SemanticNode? FilterSemantic(SemanticNode? node)
        {
            if (node == null) return null;
            Rectangle? clipped = null;
            if (node.Bounds is { } bounds)
            {
                clipped = ClipToRegion(bounds, region);
                if (clipped == null) return null;
            }
            var children = node.Children
                .Select(FilterSemantic)
                .Where(c => c != null)
                .Select(c => c!)
                .ToList();
            if (node.ElementType != "desktop" && clipped == null &&
                children.Count == 0)
                return null;
            var copy = new SemanticNode
            {
                ControlType = node.ControlType,
                ElementType = node.ElementType,
                Name = node.Name,
                WindowName = node.WindowName,
                Center = clipped is { } cb ? CenterOf(cb) : node.Center,
                Bounds = clipped,
                Metadata = new Dictionary<string, object?>(node.Metadata),
                Children = children,
                Element = node.Element != null &&
                          clippedByOriginal.TryGetValue(node.Element, out var el)
                    ? el
                    : null,
            };
            return copy;
        }

        var root = FilterSemantic(tree.SemanticRoot);
        if (root != null)
        {
            root.Bounds = region;
            root.Center = CenterOf(region);
        }
        return new TreeCapture
        {
            Interactive = interactive,
            Scrollable = scrollable,
            DomInformative = domNode != null
                ? tree.DomInformative
                : new List<(string, string)>(),
            DomNode = domNode,
            DomVerticalScrollable = tree.DomVerticalScrollable,
            DomVerticalPercent = tree.DomVerticalPercent,
            SemanticRoot = root,
            Truncated = tree.Truncated,
            ElementLimit = tree.ElementLimit,
            FailedHandles = new List<long>(tree.FailedHandles),
            FailedWindows = new Dictionary<long, string>(tree.FailedWindows),
        };
    }

    // ---- Element access with cache (tree/cache_utils.py) ----

    private sealed class El
    {
        public AutomationElement Element { get; }
        public bool Cached { get; }
        public El(AutomationElement element, bool cached)
        {
            Element = element;
            Cached = cached;
        }

        public object? Prop(AutomationProperty property)
        {
            try
            {
                return Cached
                    ? Element.GetCachedPropertyValue(property)
                    : Element.GetCurrentPropertyValue(property);
            }
            catch { return AutomationElement.NotSupported; }
        }

        public string Str(AutomationProperty property) =>
            Prop(property) is string s ? s : "";
        public bool Bool(AutomationProperty property) =>
            Prop(property) is true;
        public int Int(AutomationProperty property) =>
            Prop(property) is int i ? i : 0;
        public double Double(AutomationProperty property) =>
            Prop(property) switch
            {
                double d => d,
                int i => i,
                _ => 0,
            };
        public Rectangle Bounds =>
            Prop(AutomationElement.BoundingRectangleProperty) is System.Windows.Rect r
                ? ToRectangle(r)
                : Rectangle.Empty;
        public string ControlTypeName
        {
            get
            {
                var type = Prop(AutomationElement.ControlTypeProperty) as ControlType
                           ?? Element.Current.ControlType;
                var name = type.ProgrammaticName; // "ControlType.Button"
                var dot = name.LastIndexOf('.');
                return (dot >= 0 ? name[(dot + 1)..] : name) + "Control";
            }
        }
        public string Name => Str(AutomationElement.NameProperty);
        public string LocalizedControlType =>
            Str(AutomationElement.LocalizedControlTypeProperty);
        public string AutomationId => Str(AutomationElement.AutomationIdProperty);
        public string ClassName => Str(AutomationElement.ClassNameProperty);
        public bool IsOffscreen => Bool(AutomationElement.IsOffscreenProperty);
        public bool IsEnabled => Bool(AutomationElement.IsEnabledProperty);
        public bool IsControlElement =>
            Bool(AutomationElement.IsControlElementProperty);
        public bool HasKeyboardFocus =>
            Bool(AutomationElement.HasKeyboardFocusProperty);
        public bool IsKeyboardFocusable =>
            Bool(AutomationElement.IsKeyboardFocusableProperty);
        public bool IsPassword => Bool(AutomationElement.IsPasswordProperty);
        public string AcceleratorKey =>
            Str(AutomationElement.AcceleratorKeyProperty);
        public string HelpText => Str(AutomationElement.HelpTextProperty);
        public string? RuntimeId =>
            Prop(AutomationElement.RuntimeIdProperty) is int[] ids && ids.Length > 0
                ? string.Join(",", ids)
                : null;

        public bool TryPattern(AutomationPattern pattern, out object result)
        {
            try
            {
                if (Cached && Element.GetCachedPattern(pattern) is { } cached)
                {
                    result = cached;
                    return true;
                }
            }
            catch { /* fall through to current */ }
            return Element.TryGetCurrentPattern(pattern, out result);
        }
    }

    private static CacheRequest MakeCacheRequest(TreeScope scope)
    {
        var request = new CacheRequest { TreeScope = scope };
        foreach (var property in new[]
                 {
                     AutomationElement.NameProperty,
                     AutomationElement.AutomationIdProperty,
                     AutomationElement.LocalizedControlTypeProperty,
                     AutomationElement.AcceleratorKeyProperty,
                     AutomationElement.ClassNameProperty,
                     AutomationElement.ControlTypeProperty,
                     AutomationElement.RuntimeIdProperty,
                     AutomationElement.IsContentElementProperty,
                     AutomationElement.FrameworkIdProperty,
                     AutomationElement.ClickablePointProperty,
                     AutomationElement.IsEnabledProperty,
                     AutomationElement.IsOffscreenProperty,
                     AutomationElement.IsControlElementProperty,
                     AutomationElement.HasKeyboardFocusProperty,
                     AutomationElement.IsKeyboardFocusableProperty,
                     AutomationElement.IsPasswordProperty,
                     AutomationElement.BoundingRectangleProperty,
                     AutomationElement.HelpTextProperty,
                     LegacyRoleProperty,
                     LegacyValueProperty,
                     LegacyDefaultActionProperty,
                     LegacyStateProperty,
                     ScrollPattern.HorizontallyScrollableProperty,
                     ScrollPattern.VerticallyScrollableProperty,
                     ScrollPattern.HorizontalScrollPercentProperty,
                     ScrollPattern.VerticalScrollPercentProperty,
                     ExpandCollapsePattern.ExpandCollapseStateProperty,
                     SelectionPattern.CanSelectMultipleProperty,
                     SelectionPattern.IsSelectionRequiredProperty,
                     SelectionPattern.SelectionProperty,
                     SelectionItemPattern.IsSelectedProperty,
                     SelectionItemPattern.SelectionContainerProperty,
                     WindowPattern.IsModalProperty,
                     TogglePattern.ToggleStateProperty,
                     RangeValuePattern.ValueProperty,
                     RangeValuePattern.MinimumProperty,
                     RangeValuePattern.MaximumProperty,
                 })
            request.Add(property);
        request.Add(ScrollPattern.Pattern);
        request.Add(WindowPattern.Pattern);
        request.Add(LegacyPattern);
        return request;
    }

    private static El BuildCached(AutomationElement element)
    {
        try
        {
            return new El(
                element.GetUpdatedCache(MakeCacheRequest(TreeScope.Element)),
                cached: true);
        }
        catch { return new El(element, cached: false); }
    }

    private static List<El> CachedChildren(El parent)
    {
        try
        {
            var updated = parent.Element.GetUpdatedCache(
                MakeCacheRequest(TreeScope.Children));
            var children = updated.CachedChildren;
            var result = new List<El>();
            foreach (AutomationElement child in children)
                result.Add(new El(child, cached: true));
            return result;
        }
        catch (Exception ex)
        {
            if (IsDeadElement(ex)) return new List<El>();
            if (IsTimeout(ex)) throw;
            try
            {
                var children = WalkerChildren(
                    parent.Element);
                var result = new List<El>();
                foreach (AutomationElement child in children)
                    result.Add(new El(child, cached: false));
                return result;
            }
            catch (Exception fallback)
            {
                if (IsDeadElement(fallback)) return new List<El>();
                throw;
            }
        }
    }

    // ---- Traversal (tree/service.py Tree) ----

    private static readonly HashSet<string> InteractiveTypes = new()
    {
        "ButtonControl", "ListItemControl", "MenuItemControl", "EditControl",
        "CheckBoxControl", "RadioButtonControl", "ComboBoxControl",
        "HyperlinkControl", "SplitButtonControl", "TabItemControl",
        "TreeItemControl", "DataItemControl", "HeaderItemControl",
        "TextBoxControl", "SpinnerControl", "SliderControl",
        "ScrollBarControl",
    };

    private static readonly HashSet<string> InformativeTypes = new()
    {
        "TextControl", "ImageControl", "StatusBarControl",
    };

    private static readonly HashSet<string> StructuralTypes = new()
    {
        "PaneControl", "GroupControl", "CustomControl", "ToolBarControl",
        "TabControl", "MenuBarControl",
    };

    private static readonly HashSet<string> InteractiveRoles = new()
    {
        "PushButton", "SplitButton", "ButtonDropDown", "ButtonMenu",
        "ButtonDropDownGrid", "OutlineButton", "Link", "Text", "IpAddress",
        "HotkeyField", "ComboBox", "DropList", "CheckButton", "RadioButton",
        "MenuItem", "ListItem", "PageTab", "OutlineItem", "Slider",
        "SpinButton", "Dial", "ScrollBar", "Grip", "ColumnHeader",
        "RowHeader", "Cell",
    };

    private static readonly string[] RoleNames =
    {
        "", "TitleBar", "MenuBar", "ScrollBar", "Grip", "Sound", "Cursor",
        "Caret", "Alert", "Window", "Client", "MenuPopup", "MenuItem",
        "ToolTip", "Application", "Document", "Pane", "Chart", "Dialog",
        "Border", "Grouping", "Separator", "Toolbar", "StatusBar", "Table",
        "ColumnHeader", "RowHeader", "Column", "Row", "Cell", "Link",
        "HelpBalloon", "Character", "List", "ListItem", "Outline",
        "OutlineItem", "PageTab", "PropertyPage", "Indicator", "Graphic",
        "StaticText", "Text", "PushButton", "CheckButton", "RadioButton",
        "ComboBox", "DropList", "ProgressBar", "Dial", "HotkeyField",
        "Slider", "SpinButton", "Diagram", "Animation", "Equation",
        "ButtonDropDown", "ButtonMenu", "ButtonDropDownGrid", "WhiteSpace",
        "PageTabList", "Clock", "SplitButton", "IpAddress", "OutlineButton",
    };

    private sealed class WalkState
    {
        public Budget Budget = new(500);
        public Rectangle ScreenBox;
        public AutomationElement? Dom;
        public Rectangle? DomBounds;
        public bool DomIsIa2 = false;
    }

    private static Rectangle IouBox(
        WalkState state, Rectangle windowBox, Rectangle elementBox)
    {
        var clipped = Rectangle.Intersect(
            Rectangle.Intersect(elementBox, windowBox), state.ScreenBox);
        return clipped.Width > 0 && clipped.Height > 0
            ? clipped
            : Rectangle.Empty;
    }

    private static string TitleCase(string text)
    {
        // Python str.title() on localized control types ("list item" -> "List Item").
        return Win32.TitleCase(text);
    }

    private static string Capitalize(string text) =>
        text.Length == 0
            ? text
            : char.ToUpperInvariant(text[0]) + text[1..].ToLowerInvariant();

    private static (int X, int Y) RandomPoint(Rectangle box)
    {
        // tree/utils.py random_point_within_bounding_box(scale_factor=0.8)
        var scaledWidth = (int)(box.Width * 0.8);
        var scaledHeight = (int)(box.Height * 0.8);
        var scaledLeft = box.Left + (box.Width - scaledWidth) / 2;
        var scaledTop = box.Top + (box.Height - scaledHeight) / 2;
        return (
            Random.Shared.Next(scaledLeft, scaledLeft + scaledWidth + 1),
            Random.Shared.Next(scaledTop, scaledTop + scaledHeight + 1));
    }

    private sealed class NodeLists
    {
        public List<ElementNode> Interactive = new();
        public List<ElementNode> Scrollable = new();
        public List<ElementNode> DomInteractive = new();
        public List<(string Text, string WindowName)> DomInformative = new();
    }

    private static bool MergeWordNodesEnabled() =>
        (Environment.GetEnvironmentVariable("WINDOWS_MCP_MERGE_WORD_NODES") ?? "")
            .Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

    private static List<(string Word, Rectangle Box)> MergeWordRuns(
        List<(string Word, Rectangle Box)> words)
    {
        var merged = new List<(string, Rectangle)>();
        foreach (var (word, box) in words)
        {
            if (merged.Count > 0)
            {
                var (prevWord, prevBox) = merged[^1];
                var overlap = Math.Min(prevBox.Bottom, box.Bottom) -
                              Math.Max(prevBox.Top, box.Top);
                var height = Math.Min(prevBox.Height, box.Height);
                var sameLine = height > 0 && overlap * 2 >= height;
                var gap = box.Left - prevBox.Right;
                var adjacent = box.Left >= prevBox.Left &&
                               gap <= Math.Max(2, Math.Max(prevBox.Height, box.Height));
                if (sameLine && adjacent)
                {
                    var wide = prevWord.Length > 0 &&
                               IsWide(prevWord[^1]) ||
                               word.Length > 0 && IsWide(word[0]);
                    merged[^1] = (
                        prevWord + (wide ? "" : " ") + word,
                        Rectangle.FromLTRB(
                            Math.Min(prevBox.Left, box.Left),
                            Math.Min(prevBox.Top, box.Top),
                            Math.Max(prevBox.Right, box.Right),
                            Math.Max(prevBox.Bottom, box.Bottom)));
                    continue;
                }
            }
            merged.Add((word, box));
        }
        return merged;

        static bool IsWide(char ch) =>
            ch is >= '\u1100' and <= '\u11FF' or >= '\u2E80' and <= '\u9FFF' or
                >= '\uA960' and <= '\uA97F' or >= '\uAC00' and <= '\uD7A3' or
                >= '\uF900' and <= '\uFAFF' or >= '\uFE30' and <= '\uFE6F' or
                >= '\uFF00' and <= '\uFF60';
    }

    private static void AppendWordNodes(
        WalkState state, List<(string Word, Rectangle Box)> wordElements,
        Rectangle referenceBox, string windowName,
        List<ElementNode> target, SemanticNode? semanticParent)
    {
        if (MergeWordNodesEnabled()) wordElements = MergeWordRuns(wordElements);
        foreach (var (word, rect) in wordElements)
        {
            if (!state.Budget.TryConsume()) break;
            var box = IouBox(state, referenceBox, rect);
            if (box.Width <= 0 || box.Height <= 0) continue;
            var node = new ElementNode
            {
                Name = word,
                ControlType = "Word",
                Bounds = box,
                Center = CenterOf(box),
                WindowName = windowName,
                Metadata = new() { ["is_enabled"] = true },
            };
            target.Add(node);
            semanticParent?.Children.Add(new SemanticNode
            {
                ControlType = "Word",
                ElementType = "interactive",
                Name = word,
                WindowName = windowName,
                Center = node.Center,
                Bounds = box,
                Metadata = new() { ["is_enabled"] = true },
                Element = node,
            });
        }
    }

    private static List<(string Word, Rectangle Box)> WordElements(El el)
    {
        var words = new List<(string, Rectangle)>();
        try
        {
            if (!el.Element.TryGetCurrentPattern(
                    TextPattern.Pattern, out var patternObj) ||
                patternObj is not TextPattern pattern)
                return words;
            double? fontSize = null;
            try
            {
                var attr = pattern.DocumentRange.GetAttributeValue(
                    TextPattern.FontSizeAttribute);
                if (attr is double d) fontSize = d;
            }
            catch { /* uniform size unknown */ }
            var dpi = DisplayInfo.Displays().FirstOrDefault()?.Dpi ?? 96;
            if (dpi <= 0) dpi = 96;
            foreach (var visible in pattern.GetVisibleRanges())
            {
                var range = visible.Clone();
                range.ExpandToEnclosingUnit(TextUnit.Word);
                var guard = 0;
                while (range.CompareEndpoints(
                           TextPatternRangeEndpoint.Start, visible,
                           TextPatternRangeEndpoint.End) < 0 &&
                       guard++ < 10000)
                {
                    var text = range.GetText(-1).Trim();
                    if (text.Length > 0)
                    {
                        var size = fontSize;
                        if (size == null)
                        {
                            try
                            {
                                if (range.GetAttributeValue(
                                        TextPattern.FontSizeAttribute) is double d)
                                    size = d;
                            }
                            catch { /* keep line-height rect */ }
                        }
                        foreach (var rect in range.GetBoundingRectangles())
                        {
                            var box = ToRectangle(rect);
                            if (size is { } points)
                                box = ShrinkToFontSize(box, points, dpi);
                            words.Add((text, box));
                        }
                    }
                    if (range.Move(TextUnit.Word, 1) == 0) break;
                }
            }
        }
        catch { /* words are best-effort, like the Python walk */ }
        return words;
    }

    private static Rectangle ShrinkToFontSize(Rectangle box, double points, int dpi)
    {
        var fontPx = points * dpi / 72.0;
        if (fontPx <= 0 || fontPx >= box.Height) return box;
        return Rectangle.FromLTRB(box.Left,
            (int)Math.Round(box.Bottom - fontPx), box.Right, box.Bottom);
    }

    private static El? FirstChild(El el)
    {
        try
        {
            var child = TreeWalker.ControlViewWalker.GetFirstChild(el.Element);
            return child == null ? null : new El(child, cached: false);
        }
        catch { return null; }
    }

    private static bool ElementHasChild(El el, string type, string childType)
    {
        if (el.LocalizedControlType != type) return false;
        var first = FirstChild(el);
        return first != null && first.LocalizedControlType == childType;
    }

    private static void DomCorrection(
        WalkState state, El node, NodeLists lists, string windowName)
    {
        var domInteractive = lists.DomInteractive;
        if (domInteractive.Count == 0) return;
        if (ElementHasChild(node, "list item", "link") ||
            ElementHasChild(node, "item", "link") ||
            ElementHasChild(node, "option", "button"))
        {
            domInteractive.RemoveAt(domInteractive.Count - 1);
            return;
        }
        if (node.ControlTypeName == "GroupControl")
        {
            domInteractive.RemoveAt(domInteractive.Count - 1);
            var focusable = node.ControlTypeName is "EditControl" or
                                "ButtonControl" or "CheckBoxControl" or
                                "RadioButtonControl" or "TabItemControl" ||
                            node.IsKeyboardFocusable;
            if (!focusable) return;
            var child = node;
            try
            {
                while (FirstChild(child) is { } next)
                {
                    if (InteractiveTypes.Contains(next.ControlTypeName)) return;
                    child = next;
                }
            }
            catch { return; }
            if (child.ControlTypeName == "TextControl") return;
            var box = IouBox(state, state.DomBounds ?? Rectangle.Empty, node.Bounds);
            var metadata = new Dictionary<string, object?>
            {
                ["has_focused"] = node.HasKeyboardFocus,
                ["is_enabled"] = node.IsEnabled,
            };
            if (node.AcceleratorKey.Length > 0)
                metadata["shortcut"] = node.AcceleratorKey;
            if (node.ControlTypeName == "EditControl")
            {
                var value = node.Str(
                    LegacyValueProperty);
                metadata["value"] = value.Trim().Length > 0 ? value.Trim() : "(empty)";
                if (node.HelpText.Length > 0)
                    metadata["help_text"] = AsciiOnly(node.HelpText);
            }
            if (child.Name.Trim().Length > 0)
                domInteractive.Add(new ElementNode
                {
                    Name = child.Name.Trim(),
                    ControlType = node.LocalizedControlType,
                    Bounds = box,
                    Center = CenterOf(box),
                    WindowName = windowName,
                    Metadata = metadata,
                });
        }
        else if (ElementHasChild(node, "link", "heading"))
        {
            domInteractive.RemoveAt(domInteractive.Count - 1);
            var child = FirstChild(node);
            if (child == null) return;
            var value = child.Str(
                LegacyValueProperty);
            _ = value;
            var box = IouBox(state, state.DomBounds ?? Rectangle.Empty, child.Bounds);
            var metadata = new Dictionary<string, object?>
            {
                ["has_focused"] = child.HasKeyboardFocus,
                ["is_enabled"] = child.IsEnabled,
            };
            if (child.Name.Trim().Length > 0)
                domInteractive.Add(new ElementNode
                {
                    Name = child.Name.Trim(),
                    ControlType = "link",
                    Bounds = box,
                    Center = CenterOf(box),
                    WindowName = windowName,
                    Metadata = metadata,
                });
        }
        else if (node.Name.Trim().Length == 0)
        {
            domInteractive.RemoveAt(domInteractive.Count - 1);
        }
    }

    private static string AsciiOnly(string text) =>
        new(text.Where(c => c < 128).ToArray());

    private static void Traverse(
        WalkState state, El node, Rectangle windowBox, string windowName,
        bool isBrowser, NodeLists lists, bool isDom, bool isDialog,
        SemanticNode? semanticParent, HashSet<string>? ancestors)
    {
        try
        {
            if (!node.Cached) node = BuildCached(node.Element);
            var isOffscreen = node.IsOffscreen;
            var controlTypeName = node.ControlTypeName;
            var semanticAdded = false;

            var runtimeId = node.RuntimeId;
            if (runtimeId != null)
            {
                if (ancestors != null && ancestors.Contains(runtimeId))
                    return; // cyclic branch
                ancestors = ancestors == null
                    ? new HashSet<string> { runtimeId }
                    : new HashSet<string>(ancestors) { runtimeId };
            }

            // Scrollable check
            if (!InteractiveTypes.Contains(controlTypeName) &&
                !InformativeTypes.Contains(controlTypeName) && !isOffscreen)
            {
                try
                {
                    if (node.TryPattern(ScrollPattern.Pattern, out var patternObj) &&
                        patternObj is ScrollPattern scroll)
                    {
                        bool vertically, horizontally;
                        double vPercent, hPercent;
                        try
                        {
                            var cached = scroll.Cached;
                            vertically = cached.VerticallyScrollable;
                            horizontally = cached.HorizontallyScrollable;
                            vPercent = cached.VerticalScrollPercent;
                            hPercent = cached.HorizontalScrollPercent;
                        }
                        catch
                        {
                            var current = scroll.Current;
                            vertically = current.VerticallyScrollable;
                            horizontally = current.HorizontallyScrollable;
                            vPercent = current.VerticalScrollPercent;
                            hPercent = current.HorizontalScrollPercent;
                        }
                        if (vertically)
                        {
                            var box = node.Bounds;
                            var center = RandomPoint(box);
                            var name = node.Name;
                            var semName = name.Trim().Length > 0
                                ? name.Trim()
                                : node.AutomationId.Length > 0
                                    ? node.AutomationId
                                    : Capitalize(node.LocalizedControlType) is { Length: > 0 } cap
                                        ? cap
                                        : "''";
                            var metadata = new Dictionary<string, object?>
                            {
                                ["has_focused"] = node.HasKeyboardFocus,
                                ["is_enabled"] = node.IsEnabled,
                                ["horizontal_scrollable"] = horizontally,
                                ["horizontal_scroll_percent"] =
                                    horizontally ? Math.Round(hPercent, 2) : 0,
                                ["vertical_scrollable"] = vertically,
                                ["vertical_scroll_percent"] =
                                    vertically ? Math.Round(vPercent, 2) : 0,
                            };
                            state.Budget.TryConsume();
                            var scrollNode = new ElementNode
                            {
                                Name = semName,
                                ControlType = TitleCase(node.LocalizedControlType),
                                Bounds = box,
                                Center = center,
                                WindowName = windowName,
                                Metadata = metadata,
                                IsScrollable = true,
                            };
                            lists.Scrollable.Add(scrollNode);
                            if (semanticParent != null && !isDom)
                            {
                                semanticParent.Children.Add(new SemanticNode
                                {
                                    ControlType = scrollNode.ControlType,
                                    ElementType = "scrollable",
                                    Name = semName,
                                    WindowName = windowName,
                                    Center = center,
                                    Bounds = box,
                                    Metadata = new Dictionary<string, object?>(metadata),
                                    Element = scrollNode,
                                });
                                semanticAdded = true;
                            }
                        }
                    }
                }
                catch { /* scroll pattern is optional */ }
            }

            var elementBox = node.Bounds;
            var area = (long)elementBox.Width * elementBox.Height;
            var isVisible = area > 0 &&
                            (!isOffscreen || controlTypeName == "EditControl" ||
                             controlTypeName == "ListItemControl" && isBrowser) &&
                            node.IsControlElement;

            if (isVisible && node.IsEnabled)
            {
                var isKeyboardFocusable = controlTypeName is
                    "EditControl" or "ButtonControl" or "CheckBoxControl" or
                    "RadioButtonControl" or "TabItemControl" or "ListItemControl" ||
                    node.IsKeyboardFocusable;

                var isInteractive = false;
                if (isBrowser && controlTypeName == "DataItemControl" &&
                    !isKeyboardFocusable)
                {
                    isInteractive = false;
                }
                else if (!isBrowser && controlTypeName == "ImageControl" &&
                         isKeyboardFocusable)
                {
                    isInteractive = true;
                }
                else if (InteractiveTypes.Contains(controlTypeName) ||
                         controlTypeName == "DocumentControl")
                {
                    var role = node.Int(
                        LegacyRoleProperty);
                    var roleName = role >= 0 && role < RoleNames.Length
                        ? RoleNames[role]
                        : "Default";
                    var isRoleInteractive = InteractiveRoles.Contains(roleName);
                    var isImage = controlTypeName == "ImageControl" &&
                                  (node.LocalizedControlType == "graphic" ||
                                   !isKeyboardFocusable);
                    if (isRoleInteractive && (!isImage || isKeyboardFocusable))
                        isInteractive = true;
                }
                else if (controlTypeName == "GroupControl" && isBrowser)
                {
                    var expand = node.Prop(
                        ExpandCollapsePattern.ExpandCollapseStateProperty);
                    if (expand is ExpandCollapseState) isInteractive = true;
                    var role = node.Int(
                        LegacyRoleProperty);
                    var roleName = role >= 0 && role < RoleNames.Length
                        ? RoleNames[role]
                        : "Default";
                    var isRoleInteractive = InteractiveRoles.Contains(roleName);
                    var defaultAction = node.Str(
                        LegacyDefaultActionProperty);
                    var isDefaultAction = defaultAction.Length > 0 &&
                        TitleCase(defaultAction) is "Click" or "Press" or "Jump" or
                            "Check" or "Uncheck" or "Double Click";
                    if (isRoleInteractive && (isDefaultAction || isKeyboardFocusable))
                        isInteractive = true;
                }
                if (controlTypeName == "DocumentControl") isInteractive = true;

                if (isInteractive)
                {
                    var clipBox = isBrowser && isDom
                        ? state.DomBounds ?? windowBox
                        : windowBox;
                    var visibleBox = IouBox(state, clipBox, elementBox);
                    isInteractive = visibleBox.Width > 0 && visibleBox.Height > 0;
                }

                if (isInteractive)
                {
                    var name = node.Name.Trim();
                    var metadata = new Dictionary<string, object?>
                    {
                        ["has_focused"] = node.HasKeyboardFocus,
                        ["is_enabled"] = true,
                    };
                    if (node.AcceleratorKey.Length > 0)
                        metadata["shortcut"] = node.AcceleratorKey;
                    if (node.HelpText.Length > 0)
                        metadata["help_text"] = AsciiOnly(node.HelpText);
                    try
                    {
                        if (node.Prop(SelectionItemPattern.IsSelectedProperty) is true)
                            metadata["is_selected"] = true;
                    }
                    catch { /* optional */ }

                    if (controlTypeName is "ButtonControl" or "CheckBoxControl")
                    {
                        try
                        {
                            if (node.Prop(TogglePattern.ToggleStateProperty)
                                is ToggleState toggle)
                            {
                                if (toggle == ToggleState.On)
                                    metadata["toggle_state"] = "on";
                                else if (toggle == ToggleState.Off)
                                    metadata["toggle_state"] = "off";
                            }
                        }
                        catch { /* optional */ }
                    }

                    var wordElements = new List<(string, Rectangle)>();
                    if (controlTypeName is "EditControl" or "DocumentControl" or
                        "ImageControl")
                    {
                        var isPassword = node.IsPassword;
                        if (isPassword) metadata["is_password"] = true;
                        try
                        {
                            var value = node.Str(
                                LegacyValueProperty);
                            metadata["value"] =
                                value.Trim().Length > 0 ? value.Trim() : "(empty)";
                            if (!isPassword && !isDom)
                                wordElements = WordElements(node);
                        }
                        catch { /* optional */ }
                        if (!isPassword)
                        {
                            try
                            {
                                if (node.Element.TryGetCurrentPattern(
                                        TextPattern.Pattern, out var tpObj) &&
                                    tpObj is TextPattern textPattern)
                                {
                                    var selection = textPattern.GetSelection();
                                    if (selection.Length > 0)
                                    {
                                        var selectedText = selection[0].GetText(-1);
                                        if (selectedText.Length > 0)
                                        {
                                            metadata["selected_text"] = selectedText;
                                            var document = textPattern.DocumentRange;
                                            var startsAtStart =
                                                selection[0].CompareEndpoints(
                                                    TextPatternRangeEndpoint.Start,
                                                    document,
                                                    TextPatternRangeEndpoint.Start) == 0;
                                            var endsAtEnd =
                                                selection[0].CompareEndpoints(
                                                    TextPatternRangeEndpoint.End,
                                                    document,
                                                    TextPatternRangeEndpoint.End) == 0;
                                            if (startsAtStart && endsAtEnd)
                                                metadata["all_selected"] = true;
                                        }
                                    }
                                }
                            }
                            catch { /* optional */ }
                        }
                    }

                    if (controlTypeName == "ComboBoxControl")
                    {
                        try
                        {
                            var value = node.Str(
                                LegacyValueProperty);
                            metadata["value"] =
                                value.Trim().Length > 0 ? value.Trim() : "(empty)";
                        }
                        catch { /* optional */ }
                        try
                        {
                            if (node.Prop(
                                    ExpandCollapsePattern.ExpandCollapseStateProperty)
                                is ExpandCollapseState expandState)
                            {
                                metadata["expand_collapse_state"] = expandState switch
                                {
                                    ExpandCollapseState.Expanded => "expanded",
                                    ExpandCollapseState.Collapsed => "collapsed",
                                    ExpandCollapseState.PartiallyExpanded =>
                                        "partially expanded",
                                    _ => null,
                                };
                                if (metadata["expand_collapse_state"] == null)
                                    metadata.Remove("expand_collapse_state");
                            }
                        }
                        catch { /* optional */ }
                        try
                        {
                            metadata["is_selection_required"] = node.Bool(
                                SelectionPattern.CanSelectMultipleProperty);
                        }
                        catch { /* optional */ }
                        try
                        {
                            metadata["is_selection_required"] = node.Bool(
                                SelectionPattern.IsSelectionRequiredProperty);
                        }
                        catch { /* optional */ }
                        try
                        {
                            if (node.Prop(SelectionPattern.SelectionProperty)
                                is AutomationElement[] selected)
                            {
                                var names = selected
                                    .Select(e => e.Current.Name ?? "")
                                    .Where(n => n.Length > 0)
                                    .ToList();
                                if (names.Count > 0)
                                    metadata["selection"] = names;
                            }
                        }
                        catch { /* optional */ }
                    }

                    if (controlTypeName == "SliderControl")
                    {
                        try
                        {
                            var value = node.Prop(RangeValuePattern.ValueProperty);
                            var minimum = node.Prop(RangeValuePattern.MinimumProperty);
                            var maximum = node.Prop(RangeValuePattern.MaximumProperty);
                            if (value is double v) metadata["value"] = Math.Round(v, 2);
                            if (minimum is double min) metadata["min"] = Math.Round(min, 2);
                            if (maximum is double max) metadata["max"] = Math.Round(max, 2);
                        }
                        catch { /* optional */ }
                    }

                    if (isBrowser && isDom)
                    {
                        var box = IouBox(
                            state, state.DomBounds ?? windowBox, elementBox);
                        var treeNode = new ElementNode
                        {
                            Name = name,
                            ControlType = TitleCase(node.LocalizedControlType),
                            Bounds = box,
                            Center = CenterOf(box),
                            WindowName = windowName,
                            Metadata = metadata,
                        };
                        state.Budget.TryConsume();
                        lists.DomInteractive.Add(treeNode);
                        DomCorrection(state, node, lists, windowName);
                        AppendWordNodes(state, wordElements,
                            state.DomBounds ?? windowBox, windowName,
                            lists.DomInteractive, null);
                    }
                    else
                    {
                        var box = IouBox(state, windowBox, elementBox);
                        if (name.Length > 0)
                        {
                            var treeNode = new ElementNode
                            {
                                Name = name,
                                ControlType = TitleCase(node.LocalizedControlType),
                                Bounds = box,
                                Center = CenterOf(box),
                                WindowName = windowName,
                                Metadata = metadata,
                            };
                            state.Budget.TryConsume();
                            lists.Interactive.Add(treeNode);
                            if (semanticParent != null)
                            {
                                semanticParent.Children.Add(new SemanticNode
                                {
                                    ControlType = treeNode.ControlType,
                                    ElementType = "interactive",
                                    Name = treeNode.Name,
                                    WindowName = windowName,
                                    Center = treeNode.Center,
                                    Bounds = box,
                                    Metadata = new Dictionary<string, object?>(metadata),
                                    Element = treeNode,
                                });
                                semanticAdded = true;
                            }
                        }
                        AppendWordNodes(state, wordElements, windowBox,
                            windowName, lists.Interactive, semanticParent);
                    }
                }

                // Informative (DOM text) check
                if (InformativeTypes.Contains(controlTypeName))
                {
                    var isText = true;
                    if (controlTypeName == "ImageControl")
                        isText = false;
                    if (isText && isBrowser && isDom)
                    {
                        state.Budget.TryConsume();
                        lists.DomInformative.Add((node.Name.Trim(), windowName));
                    }
                }
            }

            var semanticChildParent = semanticParent;
            if (semanticParent != null && !isDom && !isOffscreen &&
                !semanticAdded && StructuralTypes.Contains(controlTypeName))
            {
                try
                {
                    var structName = node.Name.Trim();
                    if (structName.Length > 0)
                    {
                        var structNode = new SemanticNode
                        {
                            ControlType = TitleCase(node.LocalizedControlType),
                            ElementType = "structural",
                            Name = structName,
                            WindowName = windowName,
                        };
                        semanticParent.Children.Add(structNode);
                        semanticChildParent = structNode;
                    }
                }
                catch { /* optional */ }
            }

            var children = CachedChildren(node);
            var ordered = isDom ? children : children.AsEnumerable().Reverse();
            foreach (var child in ordered)
            {
                if (state.Budget.Exhausted) break;
                try
                {
                    if (isBrowser && child.AutomationId == "RootWebArea")
                    {
                        var bounds = child.Bounds;
                        state.DomBounds = bounds;
                        state.Dom = child.Element;
                        Traverse(state, child, windowBox, windowName, isBrowser,
                            lists, isDom: true, isDialog, null, ancestors);
                    }
                    else if (child.ControlTypeName == "WindowControl")
                    {
                        if (!child.IsOffscreen)
                        {
                            if (isDom)
                            {
                                if (state.DomBounds is { } domBounds &&
                                    child.Bounds.Width > 0.8 * domBounds.Width)
                                    lists.DomInteractive.Clear();
                            }
                            else if (child.Bool(WindowPattern.IsModalProperty))
                            {
                                lists.Interactive.Clear();
                            }
                        }
                        Traverse(state, child, windowBox, windowName, isBrowser,
                            lists, isDom, isDialog: true,
                            semanticChildParent, ancestors);
                    }
                    else
                    {
                        Traverse(state, child, windowBox, windowName, isBrowser,
                            lists, isDom, isDialog,
                            semanticChildParent, ancestors);
                    }
                }
                catch (Exception ex)
                {
                    if (IsDeadElement(ex)) continue;
                    throw;
                }
            }
        }
        catch (Exception ex)
        {
            if (IsDeadElement(ex)) return;
            throw;
        }
    }

    private static string AppNameCorrection(string windowName) => windowName switch
    {
        "Progman" => "Desktop",
        "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" => "Taskbar",
        "Microsoft.UI.Content.PopupWindowSiteBridge" => "Context Menu",
        _ => windowName,
    };

    private static void ReverseChildren(SemanticNode node)
    {
        node.Children.Reverse();
        foreach (var child in node.Children) ReverseChildren(child);
    }

    private static (List<ElementNode> Interactive, List<ElementNode> Scrollable,
        List<(string, string)> Informative, SemanticNode? Semantic)
        GetNodes(WalkState state, long handle, bool isBrowser, bool useDom)
    {
        var element = AutomationElement.FromHandle(new IntPtr(handle));
        var windowBox = ToRectangle(element.Current.BoundingRectangle);
        var windowName = AppNameCorrection((element.Current.Name ?? "").Trim());
        var lists = new NodeLists();
        var windowSemantic = new SemanticNode
        {
            ControlType = "Window",
            ElementType = "window",
            Name = windowName,
            WindowName = windowName,
        };
        var traversalParent = isBrowser && useDom ? null : windowSemantic;
        Traverse(state, new El(element, cached: false), windowBox, windowName,
            isBrowser, lists, isDom: false, isDialog: false,
            traversalParent, ancestors: null);

        // Firefox IA2 fallback is not reproduced (no IAccessible walk in
        // BCL); a Firefox page with no RootWebArea yields no DOM nodes.
        ReverseChildren(windowSemantic);
        if (isBrowser)
        {
            foreach (var node in lists.DomInteractive)
                windowSemantic.Children.Add(new SemanticNode
                {
                    ControlType = node.ControlType,
                    ElementType = "interactive",
                    Name = node.Name,
                    WindowName = node.WindowName,
                    Center = node.Center,
                    Bounds = node.Bounds,
                    Metadata = new Dictionary<string, object?>(node.Metadata),
                    Element = node,
                });
            foreach (var (text, _) in lists.DomInformative)
                if (text.Length > 0)
                    windowSemantic.Children.Add(new SemanticNode
                    {
                        ControlType = "Text",
                        ElementType = "informative",
                        Name = text,
                        WindowName = windowName,
                    });
        }

        if (useDom)
        {
            return isBrowser
                ? (lists.DomInteractive, lists.Scrollable,
                    lists.DomInformative, windowSemantic)
                : (new List<ElementNode>(), new List<ElementNode>(),
                    new List<(string, string)>(), null);
        }
        lists.Interactive.AddRange(lists.DomInteractive);
        return (lists.Interactive, lists.Scrollable, lists.DomInformative,
            windowSemantic);
    }

    private static TreeCapture WalkWindows(
        long? activeHandle, List<long> otherHandles, bool useDom)
    {
        var state = new WalkState
        {
            Budget = new Budget(ResolveMaxTreeElements()),
            ScreenBox = Win32.VirtualScreenRect(),
        };
        var handles = new List<long>();
        if (activeHandle is { } active) handles.Add(active);
        handles.AddRange(otherHandles);

        var interactive = new List<ElementNode>();
        var scrollable = new List<ElementNode>();
        var informative = new List<(string, string)>();
        var failed = new List<long>();
        var windowSemantics = new List<SemanticNode>();

        var excluded = ExcludedProcessNames();
        var tasks = new List<(long Handle, bool IsBrowser)>();
        foreach (var handle in handles)
        {
            if (excluded.Count > 0)
            {
                var processName = Win32.WindowProcessName(new IntPtr(handle));
                if (processName.Length > 0 &&
                    excluded.Contains(processName.ToLowerInvariant()))
                    continue;
            }
            var isBrowser = false;
            try
            {
                var temp = AutomationElement.FromHandle(new IntPtr(handle));
                if (activeHandle != null &&
                    (temp.Current.ClassName ?? "") == "Progman")
                    continue;
                isBrowser = IsBrowserProcess((uint)temp.Current.ProcessId);
            }
            catch (Exception ex)
            {
                if (IsTimeout(ex))
                {
                    failed.Add(handle);
                    continue;
                }
                if (!Win32.IsWindow(new IntPtr(handle))) continue;
            }
            tasks.Add((handle, isBrowser));
        }

        foreach (var (handle, isBrowser) in tasks)
        {
            if (state.Budget.Exhausted) break;
            for (var attempt = 0; attempt <= 3; attempt++)
            {
                try
                {
                    var (nodes, scrollNodes, infoNodes, semantic) =
                        GetNodes(state, handle, isBrowser, useDom);
                    interactive.AddRange(nodes);
                    scrollable.AddRange(scrollNodes);
                    informative.AddRange(infoNodes);
                    if (semantic != null) windowSemantics.Add(semantic);
                    break;
                }
                catch (Exception ex)
                {
                    if (IsTimeout(ex))
                    {
                        failed.Add(handle);
                        break;
                    }
                    if (!Win32.IsWindow(new IntPtr(handle))) break;
                    if (attempt < 3)
                        Thread.Sleep((int)(500 * Math.Pow(2, attempt)));
                    else
                    {
                        failed.Add(handle);
                        break;
                    }
                }
            }
        }

        ElementNode? domNode = null;
        bool? domVerticalScrollable = null;
        var domVerticalPercent = 0.0;
        if (state.Dom != null && state.DomBounds is { } domBounds)
        {
            var metadata = new Dictionary<string, object?>();
            try
            {
                var domEl = new El(state.Dom, cached: false);
                var hasFocus = domEl.HasKeyboardFocus;
                bool hScrollable = false, vScrollable = false;
                double hPercent = 0, vPercent = 0;
                if (state.Dom.TryGetCurrentPattern(
                        ScrollPattern.Pattern, out var patternObj) &&
                    patternObj is ScrollPattern scroll)
                {
                    var current = scroll.Current;
                    hScrollable = current.HorizontallyScrollable;
                    vScrollable = current.VerticallyScrollable;
                    hPercent = hScrollable
                        ? Math.Round(current.HorizontalScrollPercent, 2) : 0;
                    vPercent = vScrollable
                        ? Math.Round(current.VerticalScrollPercent, 2) : 0;
                }
                metadata["has_focused"] = hasFocus;
                metadata["horizontal_scrollable"] = hScrollable;
                metadata["horizontal_scroll_percent"] = hPercent;
                metadata["vertical_scrollable"] = vScrollable;
                metadata["vertical_scroll_percent"] = vPercent;
                domVerticalScrollable = vScrollable;
                domVerticalPercent = vPercent;
                domNode = new ElementNode
                {
                    Name = "DOM",
                    ControlType = "DocumentControl",
                    Bounds = domBounds,
                    Center = CenterOf(domBounds),
                    WindowName = "DOM",
                    Metadata = metadata,
                    IsScrollable = true,
                };
            }
            catch { domNode = null; }
        }

        var root = new SemanticNode
        {
            ControlType = "Desktop",
            ElementType = "desktop",
            Name = "Desktop",
            WindowName = "Desktop",
        };
        foreach (var window in windowSemantics) root.Children.Add(window);
        PruneStructural(root);

        return new TreeCapture
        {
            Interactive = interactive,
            Scrollable = scrollable,
            DomInformative = informative,
            DomNode = domNode,
            DomVerticalScrollable = domVerticalScrollable,
            DomVerticalPercent = domVerticalPercent,
            SemanticRoot = root,
            Truncated = state.Budget.Truncated,
            ElementLimit = state.Budget.Limit,
            FailedHandles = failed.Distinct().ToList(),
        };
    }

    private static bool PruneStructural(SemanticNode node)
    {
        node.Children = node.Children.Where(PruneStructural).ToList();
        return !(node.ElementType == "structural" && node.Children.Count == 0);
    }

    // ---- Rendering (tree/views.py) ----

    internal static string EscapeLineBreaks(string text) =>
        text.Replace("\r", "\\r").Replace("\n", "\\n");

    private static string ActionFor(string controlType) =>
        controlType.ToLowerInvariant() switch
        {
            "edit" => "fill",
            "check box" or "checkbox" => "toggle",
            "combo box" or "combobox" => "select",
            "slider" => "slide",
            "radio button" => "select",
            "document" => "scroll",
            _ => "click",
        };

    internal static string FormatMetaValue(object? value) => value switch
    {
        null => "",
        bool b => b ? "True" : "False",
        double d => d.ToString(CultureInfo.InvariantCulture),
        List<string> list => "['" + string.Join("', '", list) + "']",
        _ => value.ToString() ?? "",
    };

    private static string NodeMeta(Dictionary<string, object?> metadata)
    {
        var parts = new List<string>();
        if (metadata.TryGetValue("has_focused", out var focused) && focused is true)
            parts.Add("focused");
        if (metadata.TryGetValue("is_password", out var password) && password is true)
            parts.Add("password");
        if (metadata.TryGetValue("value", out var value) && value != null &&
            FormatMetaValue(value) is not ("" or "(empty)"))
            parts.Add($"value:\"{FormatMetaValue(value)}\"");
        if (metadata.TryGetValue("min", out var min) && min != null &&
            metadata.TryGetValue("max", out var max) && max != null)
            parts.Add($"range:{FormatMetaValue(min)}-{FormatMetaValue(max)}");
        var selectedText = metadata.TryGetValue("selected_text", out var sel)
            ? sel as string
            : null;
        if (metadata.TryGetValue("all_selected", out var all) && all is true)
            parts.Add("selected:all");
        else if (!string.IsNullOrEmpty(selectedText))
        {
            var preview = selectedText.Length > 100
                ? selectedText[..100] + "..."
                : selectedText;
            parts.Add($"selected:\"{EscapeLineBreaks(preview)}\"");
        }
        if (metadata.TryGetValue("is_selected", out var isSelected) &&
            isSelected is true)
            parts.Add("selected");
        if (metadata.TryGetValue("toggle_state", out var toggle) &&
            toggle is string { Length: > 0 } toggleText)
            parts.Add($"toggle:{toggleText}");
        if (metadata.TryGetValue("expand_collapse_state", out var state) &&
            state is string { Length: > 0 } stateText)
            parts.Add($"state:{stateText}");
        if (metadata.TryGetValue("shortcut", out var shortcut) &&
            shortcut is string { Length: > 0 } shortcutText)
            parts.Add($"shortcut:{shortcutText}");
        return parts.Count == 0
            ? ""
            : "  " + string.Join("  ", parts.Select(p => $"[{p}]"));
    }

    private static string ScrollMeta(Dictionary<string, object?> metadata)
    {
        var parts = new List<string>();
        if (metadata.TryGetValue("has_focused", out var focused) && focused is true)
            parts.Add("focused");
        if (metadata.TryGetValue("vertical_scrollable", out var v) && v is true)
            parts.Add(
                $"v:{FormatMetaValue(metadata.GetValueOrDefault("vertical_scroll_percent", 0))}%");
        if (metadata.TryGetValue("horizontal_scrollable", out var h) && h is true)
            parts.Add(
                $"h:{FormatMetaValue(metadata.GetValueOrDefault("horizontal_scroll_percent", 0))}%");
        return parts.Count == 0
            ? ""
            : "  " + string.Join("  ", parts.Select(p => $"[{p}]"));
    }

    internal static string FormatFailedWindows(
        List<long> handles, Dictionary<long, string> names)
    {
        var noun = handles.Count == 1 ? "window" : "windows";
        var listed = string.Join(", ", handles.Select(h =>
            names.TryGetValue(h, out var name) && name.Length > 0
                ? $"\"{EscapeLineBreaks(name)}\" (handle {h})"
                : $"handle {h}"));
        return $"{handles.Count} {noun} failed UI Automation capture ({listed})";
    }

    private static List<string> CaptureNotes(TreeCapture tree)
    {
        var notes = new List<string>();
        if (tree.Truncated)
            notes.Add(
                $"... [truncated: reached the {tree.ElementLimit}-element capture limit — " +
                "some elements were not visited. Narrow the view (filter by window, scroll to " +
                "the area of interest, use_dom=True for a browser page) or raise " +
                "WINDOWS_MCP_MAX_TREE_ELEMENTS for a complete tree.]");
        if (tree.FailedHandles.Count > 0)
            notes.Add(
                $"... [incomplete: {FormatFailedWindows(tree.FailedHandles, tree.FailedWindows)} — elements from unresponsive or busy windows are " +
                "omitted. Retry once the window finishes loading, raise " +
                "WINDOWS_MCP_UIA_TRANSACTION_TIMEOUT_MS, or set WINDOWS_MCP_EXCLUDE_PROCESSES " +
                "to skip it.]");
        return notes;
    }

    internal static string SemanticTreeToString(TreeCapture tree)
    {
        var notes = CaptureNotes(tree);
        string text;
        if (tree.SemanticRoot == null)
        {
            text = "No elements";
        }
        else
        {
            var labels = new Dictionary<ElementNode, int>();
            var elements = tree.Interactive.Concat(tree.Scrollable).ToList();
            for (var i = 0; i < elements.Count; i++) labels[elements[i]] = i;
            var lines = new List<string>();
            RenderSemantic(tree.SemanticRoot, lines, "", isLast: true, labels);
            text = string.Join("\n", lines);
        }
        if (notes.Count > 0) text += "\n\n" + string.Join("\n\n", notes);
        return text;
    }

    private static string FormatSemanticNode(SemanticNode node, int? label)
    {
        var ctrl = node.ControlType.ToLowerInvariant();
        return node.ElementType switch
        {
            "window" => $"window \"{node.Name}\"",
            "structural" => $"{ctrl} \"{node.Name}\"",
            "interactive" or "scrollable" =>
                $"{(label is { } l ? $"[#{l}] " : "")}" +
                $"{(node.Center is { } c ? $"({c.X},{c.Y})" : "(?)")} {ctrl} " +
                $"\"{node.Name}\"  [action: {ActionFor(ctrl)}]" +
                (node.ElementType == "interactive"
                    ? NodeMeta(node.Metadata)
                    : ScrollMeta(node.Metadata)),
            _ => $"{ctrl} \"{node.Name}\"",
        };
    }

    private static void RenderSemantic(
        SemanticNode node, List<string> lines, string prefix, bool isLast,
        Dictionary<ElementNode, int> labels)
    {
        if (node.ElementType == "desktop")
        {
            lines.Add("desktop");
        }
        else
        {
            var connector = isLast ? "└── " : "├── ";
            int? label = node.Element != null &&
                         labels.TryGetValue(node.Element, out var found)
                ? found
                : null;
            lines.Add(prefix + connector +
                      EscapeLineBreaks(FormatSemanticNode(node, label)));
        }
        var extension = isLast ? "    " : "│   ";
        for (var i = 0; i < node.Children.Count; i++)
            RenderSemantic(node.Children[i], lines, prefix + extension,
                i == node.Children.Count - 1, labels);
    }

    // ---- Contract helpers for the system area ----

    public static List<UiNodeInfo> CollectForWaitFor(
        bool useDom, out List<string> failedWindows)
    {
        var capture = Capture(useDom, useUiTree: true, region: null);
        failedWindows = capture.Tree.FailedHandles.Select(h =>
            capture.Tree.FailedWindows.TryGetValue(h, out var name) &&
            name.Length > 0
                ? $"\"{EscapeLineBreaks(name)}\" (handle {h})"
                : $"handle {h}").ToList();
        var result = new List<UiNodeInfo>();
        foreach (var node in capture.Tree.Interactive.Concat(capture.Tree.Scrollable))
        {
            var value = node.Metadata.TryGetValue("value", out var v)
                ? FormatMetaValue(v)
                : "";
            var enabled = node.Metadata.TryGetValue("is_enabled", out var e) &&
                          e is true;
            var focused = node.Metadata.TryGetValue("has_focused", out var f) &&
                          f is true;
            var metadataText = string.Join(" ",
                node.Metadata.Values.Select(FormatMetaValue));
            result.Add(new UiNodeInfo(
                node.Name, value, enabled, focused, node.ControlType,
                node.WindowName, metadataText));
        }
        foreach (var (text, windowName) in capture.Tree.DomInformative)
            result.Add(new UiNodeInfo(
                text, "", true, false, "Text", windowName, ""));
        return result;
    }

    /// <summary>
    /// DOM text for Scrape use_dom: (content with header/footer lines,
    /// header, footer); content is null when no DOM was found.
    /// </summary>
    public static (string? Text, string Header, string Footer) CollectDomText()
    {
        var capture = Capture(useDom: true, useUiTree: true, region: null);
        if (capture.Tree.DomNode == null) return (null, "", "");
        var content = string.Join("\n",
            capture.Tree.DomInformative.Select(n => n.Text));
        string header, footer;
        if (capture.Tree.DomVerticalScrollable == false)
        {
            header = "Reached top";
            footer = "Reached bottom";
        }
        else
        {
            var percent = capture.Tree.DomVerticalPercent;
            header = percent <= 0 ? "Reached top" : "Scroll up to see more";
            footer = percent >= 100 ? "Reached bottom" : "Scroll down to see more";
        }
        return ($"{header}\n{content}\n{footer}", header, footer);
    }

    // ---- Legacy walk kept for existing callers ----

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
                if (depth == 1 && window == null) windowName = cur.Name ?? "";
                nodes.Add(new Node(cur.Name ?? "",
                    cur.ControlType?.ProgrammaticName ?? "",
                    (int)r.X, (int)r.Y, (int)r.Width, (int)r.Height,
                    cur.IsEnabled, depth, cur.HasKeyboardFocus, windowName));
            }
            catch { continue; }
            if (nodes.Count >= maxNodes) { truncated = queue.Count > 0; break; }
            if (depth >= maxDepth) continue;
            try
            {
                var children = WalkerChildren(el);
                foreach (AutomationElement child in children)
                    queue.Enqueue((child, depth + 1, windowName));
            }
            catch { /* element vanished mid-walk */ }
        }
        return (nodes, truncated);
    }

    public static (int X, int Y)? FindLabel(string label, IntPtr? window = null)
    {
        var (nodes, _) = Walk(window, maxDepth: 8, maxNodes: 2000);
        var match = nodes.FirstOrDefault(n =>
                        string.Equals(n.Name, label,
                            StringComparison.OrdinalIgnoreCase) &&
                        n.Width > 0 && n.Height > 0)
                    ?? nodes.FirstOrDefault(n =>
                        n.Name.Contains(label, StringComparison.OrdinalIgnoreCase) &&
                        n.Width > 0 && n.Height > 0);
        return match == null
            ? null
            : (match.X + match.Width / 2, match.Y + match.Height / 2);
    }

    public static bool AnyText(string text, IntPtr? window = null)
    {
        var (nodes, _) = Walk(window, maxDepth: 8, maxNodes: 2000);
        return nodes.Any(n =>
            n.Name.Contains(text, StringComparison.OrdinalIgnoreCase));
    }
}
