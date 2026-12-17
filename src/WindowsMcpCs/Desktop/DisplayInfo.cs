using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace WindowsMcpCs.Desktop;

public sealed record DisplayRect(
    int Index, string Device, bool Primary,
    int Left, int Top, int Right, int Bottom,
    int WorkLeft, int WorkTop, int WorkRight, int WorkBottom,
    int Dpi, double Scale, string Orientation);

/// <summary>
/// Active display inventory, ported from uia/core.py GetDisplays:
/// index is the zero-based active display index (EnumDisplayDevices
/// attached-to-desktop order), geometry from EnumDisplayMonitors.
/// </summary>
public static class DisplayInfo
{
    private sealed record Detailed(
        DisplayRect Rect, bool HasWorkArea, bool HasDpi);

    private static Dictionary<string, int> ActiveDisplayIndices()
    {
        var indices = new Dictionary<string, int>();
        for (uint i = 0; ; i++)
        {
            var device = new Win32.DisplayDevice
            {
                Cb = (uint)Marshal.SizeOf<Win32.DisplayDevice>(),
                DeviceName = "", DeviceString = "", DeviceId = "", DeviceKey = "",
            };
            if (!Win32.EnumDisplayDevices(null, i, ref device, 0)) break;
            if ((device.StateFlags & 0x1) != 0) // ATTACHED_TO_DESKTOP
                indices[device.DeviceName.ToUpperInvariant()] = indices.Count;
        }
        return indices;
    }

    private static int? SystemDpi()
    {
        try
        {
            var dpi = Win32.GetDpiForSystem();
            if (dpi > 0) return (int)dpi;
        }
        catch { /* fall through */ }
        var hdc = Win32.GetDC(IntPtr.Zero);
        if (hdc != IntPtr.Zero)
        {
            try
            {
                var dpi = Win32.GetDeviceCaps(hdc, 88); // LOGPIXELSX
                if (dpi > 0) return dpi;
            }
            finally { Win32.ReleaseDC(IntPtr.Zero, hdc); }
        }
        return null;
    }

    private static int? MonitorDpi(IntPtr hMonitor)
    {
        try
        {
            if (Win32.GetDpiForMonitor(hMonitor, 0, out var dpiX, out _) == 0 &&
                dpiX > 0)
                return (int)dpiX;
        }
        catch { /* fall through */ }
        return SystemDpi();
    }

    private static string Orientation(string deviceName, int width, int height)
    {
        var devMode = new byte[220];
        BitConverter.GetBytes((ushort)220).CopyTo(devMode, 68); // dmSize
        try
        {
            if (Win32.EnumDisplaySettings(deviceName, -1, devMode))
            {
                var w = BitConverter.ToUInt32(devMode, 172);
                var h = BitConverter.ToUInt32(devMode, 176);
                if (w > 0 && h > 0) return w >= h ? "landscape" : "portrait";
            }
        }
        catch { /* fall through */ }
        return width >= height ? "landscape" : "portrait";
    }

    private static List<Detailed> DetailedDisplays()
    {
        var indices = ActiveDisplayIndices();
        var displays = new List<Detailed>();

        int NextFallbackIndex()
        {
            var used = new HashSet<int>(indices.Values);
            foreach (var d in displays) used.Add(d.Rect.Index);
            var index = 0;
            while (used.Contains(index)) index++;
            return index;
        }

        Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (hMonitor, _, ref rect, _) =>
            {
                var info = new Win32.MonitorInfoEx
                {
                    CbSize = (uint)Marshal.SizeOf<Win32.MonitorInfoEx>(),
                    SzDevice = "",
                };
                int left, top, right, bottom;
                int workLeft, workTop, workRight, workBottom;
                bool hasWork, primary;
                string deviceName;
                int index;
                if (Win32.GetMonitorInfo(hMonitor, ref info))
                {
                    left = info.RcMonitor.Left; top = info.RcMonitor.Top;
                    right = info.RcMonitor.Right; bottom = info.RcMonitor.Bottom;
                    workLeft = info.RcWork.Left; workTop = info.RcWork.Top;
                    workRight = info.RcWork.Right; workBottom = info.RcWork.Bottom;
                    hasWork = true;
                    deviceName = info.SzDevice;
                    index = indices.TryGetValue(
                        deviceName.ToUpperInvariant(), out var found)
                        ? found
                        : NextFallbackIndex();
                    primary = (info.DwFlags & 1) != 0;
                }
                else
                {
                    left = rect.Left; top = rect.Top;
                    right = rect.Right; bottom = rect.Bottom;
                    workLeft = workTop = workRight = workBottom = 0;
                    hasWork = false;
                    index = NextFallbackIndex();
                    deviceName = $"DISPLAY{index}";
                    primary = false;
                }
                var dpi = MonitorDpi(hMonitor);
                var display = new DisplayRect(
                    index, deviceName, primary,
                    left, top, right, bottom,
                    workLeft, workTop, workRight, workBottom,
                    dpi ?? 0,
                    dpi == null ? 0 : Math.Round(dpi.Value / 96.0, 6),
                    Orientation(deviceName, right - left, bottom - top));
                displays.Add(new Detailed(display, hasWork, dpi != null));
                return true;
            }, IntPtr.Zero);
        return displays.OrderBy(d => d.Rect.Index).ToList();
    }

    public static List<DisplayRect> Displays() =>
        DetailedDisplays().Select(d => d.Rect).ToList();

    private static JsonObject RectJson(int left, int top, int right, int bottom) =>
        new()
        {
            ["left"] = left,
            ["top"] = top,
            ["right"] = right,
            ["bottom"] = bottom,
            ["width"] = right - left,
            ["height"] = bottom - top,
        };

    public static JsonArray Inventory()
    {
        var result = new JsonArray();
        foreach (var detailed in DetailedDisplays())
        {
            var d = detailed.Rect;
            result.Add(new JsonObject
            {
                ["index"] = d.Index,
                ["device"] = d.Device,
                ["primary"] = d.Primary,
                ["bounds"] = RectJson(d.Left, d.Top, d.Right, d.Bottom),
                ["work_area"] = detailed.HasWorkArea
                    ? RectJson(d.WorkLeft, d.WorkTop, d.WorkRight, d.WorkBottom)
                    : null,
                ["resolution"] = $"{d.Right - d.Left}x{d.Bottom - d.Top}",
                ["orientation"] = d.Orientation,
                ["effective_dpi"] = detailed.HasDpi ? JsonValue.Create(d.Dpi) : null,
                ["scale"] = detailed.HasDpi ? JsonValue.Create(d.Scale) : null,
            });
        }
        return result;
    }
}
