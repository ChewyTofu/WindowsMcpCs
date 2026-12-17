using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WindowsMcpCs.Desktop;

/// <summary>One virtual desktop: COM id (braced GUID string) and display name.</summary>
public sealed record VirtualDesktopEntry(string Id, string Name);

/// <summary>
/// Virtual-desktop information for the desktop-tools area (port of
/// py vdm/core.py): current/all desktop id+name and whether a window is
/// on the current desktop, plus move/switch/create/remove/rename.
///
/// The documented IVirtualDesktopManager answers per-window questions;
/// listing desktops needs the undocumented internal manager whose IID and
/// vtable change per Windows build (26100 / 22621 / Windows 10), exactly
/// as in the original. Names come from the registry, falling back to
/// "Desktop N". Unsupported builds fall back to a single
/// "Default Desktop" entry, and per-window checks fail open (true / "").
/// A manager is cached per thread and forgotten after a failure, because
/// an Explorer restart invalidates the proxy.
/// </summary>
public static class VirtualDesktopInfo
{
    [ThreadStatic] private static Manager? _manager;

    private static Manager GetManager() => _manager ??= new Manager();

    private static void ForgetManager() => _manager = null;

    public static bool IsWindowOnCurrentDesktop(IntPtr hwnd) =>
        GetManager().IsWindowOnCurrentDesktop(hwnd);

    public static string GetWindowDesktopId(IntPtr hwnd) =>
        GetManager().GetWindowDesktopId(hwnd);

    public static void MoveWindowToDesktop(IntPtr hwnd, string desktopNameOrId) =>
        GetManager().MoveWindowToDesktop(hwnd, desktopNameOrId);

    public static VirtualDesktopEntry GetCurrentDesktop()
    {
        try { return GetManager().GetCurrentDesktop(); }
        catch { ForgetManager(); throw; }
    }

    public static List<VirtualDesktopEntry> GetAllDesktops()
    {
        try { return GetManager().GetAllDesktops(); }
        catch { ForgetManager(); throw; }
    }

    public static string CreateDesktop(string? name = null) =>
        GetManager().CreateDesktop(name);

    public static void RemoveDesktop(string desktopNameOrId) =>
        GetManager().RemoveDesktop(desktopNameOrId);

    public static void RenameDesktop(string desktopNameOrId, string newName) =>
        GetManager().RenameDesktop(desktopNameOrId, newName);

    public static void SwitchDesktop(string desktopNameOrId) =>
        GetManager().SwitchDesktop(desktopNameOrId);

    // ---- COM definitions -------------------------------------------------

    [ComImport, Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, out int onCurrentDesktop);
        [PreserveSig] int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);
        [PreserveSig] int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    [ComImport, Guid("6d5140c1-7436-11ce-8034-00aa006009fa"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
    }

    [ComImport, Guid("92ca9dcd-5622-4bba-a805-5e9f541bd8c9"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, ref Guid riid, out IntPtr ppv);
    }

    // IVirtualDesktop (22621+ IID; Windows 10 uses ff72ffdd-...). Only
    // GetID is needed; earlier slots are placeholders to keep the vtable.
    [ComImport, Guid("3f07f4be-b107-441a-af0f-39d82529072c"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktop
    {
        [PreserveSig] int IsViewVisible(IntPtr view, out uint visible);
        [PreserveSig] int GetID(out Guid id);
        [PreserveSig] int GetName(out IntPtr name);
        [PreserveSig] int GetWallpaperPath(out IntPtr path);
        [PreserveSig] int IsRemote(out IntPtr hwnd);
    }

    [ComImport, Guid("ff72ffdd-be7e-43fc-9c03-ad81681e88e4"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopWin10
    {
        [PreserveSig] int IsViewVisible(IntPtr view, out uint visible);
        [PreserveSig] int GetID(out Guid id);
        [PreserveSig] int GetName(out IntPtr name);
        [PreserveSig] int GetWallpaperPath(out IntPtr path);
        [PreserveSig] int IsRemote(out IntPtr hwnd);
    }

    // Internal manager, build >= 26100.
    [ComImport, Guid("53f5ca0b-158f-4124-900c-057158060b27"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInternal26100
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int MoveViewToDesktop(IntPtr view, IntPtr desktop);
        [PreserveSig] int CanViewMoveDesktops(IntPtr view, out uint canMove);
        [PreserveSig] int GetCurrentDesktop(out IntPtr desktop);
        [PreserveSig] int GetDesktops(out IntPtr array);
        [PreserveSig] int GetAdjacentDesktop(IntPtr desktop, uint direction, out IntPtr adjacent);
        [PreserveSig] int SwitchDesktop(IntPtr desktop);
        [PreserveSig] int SwitchDesktopAndMoveForegroundView(IntPtr desktop);
        [PreserveSig] int CreateDesktopW(out IntPtr desktop);
        [PreserveSig] int MoveDesktop(IntPtr desktop, uint index);
        [PreserveSig] int RemoveDesktop(IntPtr destroy, IntPtr fallback);
        [PreserveSig] int FindDesktop(ref Guid id, out IntPtr desktop);
        [PreserveSig] int GetDesktopSwitchIncludeExcludeViews(IntPtr desktop, out IntPtr include, out IntPtr exclude);
        [PreserveSig] int SetName(IntPtr desktop, IntPtr name);
    }

    // Internal manager, build >= 22621 (no SwitchDesktopAndMoveForegroundView).
    [ComImport, Guid("a3175f2d-239c-4bd2-8aa0-eeba8b0b138e"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInternal22621
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int MoveViewToDesktop(IntPtr view, IntPtr desktop);
        [PreserveSig] int CanViewMoveDesktops(IntPtr view, out uint canMove);
        [PreserveSig] int GetCurrentDesktop(out IntPtr desktop);
        [PreserveSig] int GetDesktops(out IntPtr array);
        [PreserveSig] int GetAdjacentDesktop(IntPtr desktop, uint direction, out IntPtr adjacent);
        [PreserveSig] int SwitchDesktop(IntPtr desktop);
        [PreserveSig] int CreateDesktopW(out IntPtr desktop);
        [PreserveSig] int MoveDesktop(IntPtr desktop, uint index);
        [PreserveSig] int RemoveDesktop(IntPtr destroy, IntPtr fallback);
        [PreserveSig] int FindDesktop(ref Guid id, out IntPtr desktop);
        [PreserveSig] int GetDesktopSwitchIncludeExcludeViews(IntPtr desktop, out IntPtr include, out IntPtr exclude);
        [PreserveSig] int SetName(IntPtr desktop, IntPtr name);
    }

    // Internal manager, Windows 10 (no SetName).
    [ComImport, Guid("f31574d6-b682-4cdc-bd56-1827860abec6"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInternalWin10
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int MoveViewToDesktop(IntPtr view, IntPtr desktop);
        [PreserveSig] int CanViewMoveDesktops(IntPtr view, out uint canMove);
        [PreserveSig] int GetCurrentDesktop(out IntPtr desktop);
        [PreserveSig] int GetDesktops(out IntPtr array);
        [PreserveSig] int GetAdjacentDesktop(IntPtr desktop, uint direction, out IntPtr adjacent);
        [PreserveSig] int SwitchDesktop(IntPtr desktop);
        [PreserveSig] int CreateDesktopW(out IntPtr desktop);
        [PreserveSig] int MoveDesktop(IntPtr desktop, uint index);
        [PreserveSig] int RemoveDesktop(IntPtr destroy, IntPtr fallback);
        [PreserveSig] int FindDesktop(ref Guid id, out IntPtr desktop);
    }

    private static readonly Guid ClsidVirtualDesktopManager =
        new("aa509086-5ca9-4c25-8f95-589d3c07b48a");
    private static readonly Guid ClsidImmersiveShell =
        new("c2f03a33-21f5-47fa-b4bb-156362a2f239");
    private static readonly Guid ClsidInternalManager =
        new("c5e0cdca-7b6e-41b2-9fc4-d93975cc467b");

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr ppv);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string text, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    private sealed class Manager
    {
        private readonly IVirtualDesktopManager? _manager;
        private readonly object? _internal; // IInternal26100 / 22621 / Win10
        private readonly int _build = Environment.OSVersion.Version.Build;

        public Manager()
        {
            try
            {
                var iid = typeof(IVirtualDesktopManager).GUID;
                var clsid = ClsidVirtualDesktopManager;
                if (CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out var ptr) == 0
                    && ptr != IntPtr.Zero)
                {
                    _manager = (IVirtualDesktopManager)Marshal.GetObjectForIUnknown(ptr);
                    Marshal.Release(ptr);
                }
            }
            catch
            {
                _manager = null;
            }
            try
            {
                var shellIid = typeof(IServiceProvider).GUID;
                var shellClsid = ClsidImmersiveShell;
                if (CoCreateInstance(ref shellClsid, IntPtr.Zero, 1, ref shellIid, out var shellPtr) != 0
                    || shellPtr == IntPtr.Zero)
                    return;
                try
                {
                    var provider = (IServiceProvider)Marshal.GetObjectForIUnknown(shellPtr);
                    var service = ClsidInternalManager;
                    var internalIid = InternalIid();
                    if (provider.QueryService(ref service, ref internalIid, out var internalPtr) == 0
                        && internalPtr != IntPtr.Zero)
                    {
                        _internal = Marshal.GetObjectForIUnknown(internalPtr);
                        Marshal.Release(internalPtr);
                    }
                }
                finally
                {
                    Marshal.Release(shellPtr);
                }
            }
            catch
            {
                _internal = null;
            }
        }

        private Guid InternalIid() => _build switch
        {
            >= 26100 => typeof(IInternal26100).GUID,
            >= 22621 => typeof(IInternal22621).GUID,
            _ => typeof(IInternalWin10).GUID,
        };

        private Guid DesktopIid() => _build >= 22621
            ? typeof(IVirtualDesktop).GUID
            : typeof(IVirtualDesktopWin10).GUID;

        private Guid DesktopId(IntPtr desktopPtr)
        {
            var desktop = Marshal.GetObjectForIUnknown(desktopPtr);
            Guid id;
            int hr;
            if (_build >= 22621)
                hr = ((IVirtualDesktop)desktop).GetID(out id);
            else
                hr = ((IVirtualDesktopWin10)desktop).GetID(out id);
            if (hr != 0) throw new InvalidOperationException($"IVirtualDesktop.GetID failed: 0x{hr:X8}");
            return id;
        }

        // Internal-manager calls, dispatched on the build's vtable shape.
        private int InternalGetCurrentDesktop(out IntPtr desktop)
        {
            switch (_internal)
            {
                case IInternal26100 m: return m.GetCurrentDesktop(out desktop);
                case IInternal22621 m: return m.GetCurrentDesktop(out desktop);
                case IInternalWin10 m: return m.GetCurrentDesktop(out desktop);
                default: desktop = IntPtr.Zero; return -1;
            }
        }

        private int InternalGetDesktops(out IntPtr array)
        {
            switch (_internal)
            {
                case IInternal26100 m: return m.GetDesktops(out array);
                case IInternal22621 m: return m.GetDesktops(out array);
                case IInternalWin10 m: return m.GetDesktops(out array);
                default: array = IntPtr.Zero; return -1;
            }
        }

        private int InternalSwitchDesktop(IntPtr desktop) => _internal switch
        {
            IInternal26100 m => m.SwitchDesktop(desktop),
            IInternal22621 m => m.SwitchDesktop(desktop),
            IInternalWin10 m => m.SwitchDesktop(desktop),
            _ => -1,
        };

        private int InternalCreateDesktop(out IntPtr desktop)
        {
            switch (_internal)
            {
                case IInternal26100 m: return m.CreateDesktopW(out desktop);
                case IInternal22621 m: return m.CreateDesktopW(out desktop);
                case IInternalWin10 m: return m.CreateDesktopW(out desktop);
                default: desktop = IntPtr.Zero; return -1;
            }
        }

        private int InternalRemoveDesktop(IntPtr destroy, IntPtr fallback) => _internal switch
        {
            IInternal26100 m => m.RemoveDesktop(destroy, fallback),
            IInternal22621 m => m.RemoveDesktop(destroy, fallback),
            IInternalWin10 m => m.RemoveDesktop(destroy, fallback),
            _ => -1,
        };

        private int InternalFindDesktop(ref Guid id, out IntPtr desktop)
        {
            switch (_internal)
            {
                case IInternal26100 m: return m.FindDesktop(ref id, out desktop);
                case IInternal22621 m: return m.FindDesktop(ref id, out desktop);
                case IInternalWin10 m: return m.FindDesktop(ref id, out desktop);
                default: desktop = IntPtr.Zero; return -1;
            }
        }

        private bool InternalSetName(IntPtr desktop, string name)
        {
            if (_internal is not (IInternal26100 or IInternal22621)) return false;
            if (WindowsCreateString(name, (uint)name.Length, out var hstring) != 0)
                return false;
            try
            {
                var hr = _internal switch
                {
                    IInternal26100 m => m.SetName(desktop, hstring),
                    IInternal22621 m => m.SetName(desktop, hstring),
                    _ => -1,
                };
                return hr == 0;
            }
            finally
            {
                WindowsDeleteString(hstring);
            }
        }

        public bool IsWindowOnCurrentDesktop(IntPtr hwnd)
        {
            if (_manager == null) return true; // Fallback: assume visible.
            try
            {
                return _manager.IsWindowOnCurrentVirtualDesktop(hwnd, out var onCurrent) != 0
                    || onCurrent != 0;
            }
            catch
            {
                return true; // Fail open.
            }
        }

        public string GetWindowDesktopId(IntPtr hwnd)
        {
            if (_manager == null) return "";
            try
            {
                return _manager.GetWindowDesktopId(hwnd, out var id) == 0
                    ? id.ToString("B").ToUpperInvariant()
                    : "";
            }
            catch
            {
                return "";
            }
        }

        private static string? NameFromRegistry(string guid)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops\Desktops\"
                    + guid);
                return key?.GetValue("Name") as string;
            }
            catch
            {
                return null;
            }
        }

        private static string FormatId(Guid id) => id.ToString("B").ToUpperInvariant();

        public List<VirtualDesktopEntry> GetAllDesktops()
        {
            if (_internal == null)
                return new List<VirtualDesktopEntry>
                {
                    new("{00000000-0000-0000-0000-000000000000}", "Default Desktop"),
                };
            if (InternalGetDesktops(out var arrayPtr) != 0 || arrayPtr == IntPtr.Zero)
                throw new InvalidOperationException("IVirtualDesktopManagerInternal.GetDesktops failed");
            try
            {
                var array = (IObjectArray)Marshal.GetObjectForIUnknown(arrayPtr);
                array.GetCount(out var count);
                var result = new List<VirtualDesktopEntry>();
                for (uint i = 0; i < count; i++)
                {
                    try
                    {
                        var iid = DesktopIid();
                        if (array.GetAt(i, ref iid, out var desktopPtr) != 0
                            || desktopPtr == IntPtr.Zero)
                            continue;
                        try
                        {
                            var guid = FormatId(DesktopId(desktopPtr));
                            var name = NameFromRegistry(guid) ?? $"Desktop {i + 1}";
                            result.Add(new VirtualDesktopEntry(guid, name));
                        }
                        finally
                        {
                            Marshal.Release(desktopPtr);
                        }
                    }
                    catch
                    {
                        // Skip a desktop that cannot be read, as the original does.
                    }
                }
                return result;
            }
            finally
            {
                Marshal.Release(arrayPtr);
            }
        }

        public VirtualDesktopEntry GetCurrentDesktop()
        {
            if (_internal == null)
                return new VirtualDesktopEntry(
                    "{00000000-0000-0000-0000-000000000000}", "Default Desktop");
            if (InternalGetCurrentDesktop(out var desktopPtr) != 0 || desktopPtr == IntPtr.Zero)
                throw new InvalidOperationException(
                    "IVirtualDesktopManagerInternal.GetCurrentDesktop failed");
            string guid;
            try
            {
                guid = FormatId(DesktopId(desktopPtr));
            }
            finally
            {
                Marshal.Release(desktopPtr);
            }
            foreach (var desktop in GetAllDesktops())
                if (desktop.Id == guid) return desktop;
            return new VirtualDesktopEntry(guid, "Unknown");
        }

        private Guid? ResolveToGuid(string name)
        {
            try
            {
                foreach (var desktop in GetAllDesktops())
                {
                    if (string.Equals(desktop.Name, name, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(desktop.Id, name, StringComparison.OrdinalIgnoreCase))
                        return Guid.Parse(desktop.Id);
                }
            }
            catch
            {
                return null;
            }
            return null;
        }

        public void MoveWindowToDesktop(IntPtr hwnd, string desktopName)
        {
            if (_manager == null) return;
            var guid = ResolveToGuid(desktopName);
            if (guid is not { } id) return;
            _manager.MoveWindowToDesktop(hwnd, ref id);
        }

        public string CreateDesktop(string? name = null)
        {
            if (_internal == null)
                throw new InvalidOperationException("Internal VDM not initialized");
            if (InternalCreateDesktop(out var desktopPtr) != 0 || desktopPtr == IntPtr.Zero)
                throw new InvalidOperationException("CreateDesktopW failed");
            string guid;
            try
            {
                guid = FormatId(DesktopId(desktopPtr));
            }
            finally
            {
                Marshal.Release(desktopPtr);
            }
            if (!string.IsNullOrEmpty(name))
            {
                RenameDesktopByGuid(guid, name);
                return name;
            }
            var desktops = GetAllDesktops();
            return desktops[^1].Name;
        }

        public void RemoveDesktop(string desktopName)
        {
            if (_internal == null) return;
            var guid = ResolveToGuid(desktopName);
            if (guid is not { } id) return;
            if (InternalFindDesktop(ref id, out var target) != 0 || target == IntPtr.Zero)
                return;
            try
            {
                // Find a fallback desktop (any other one).
                IntPtr fallback = IntPtr.Zero;
                if (InternalGetDesktops(out var arrayPtr) == 0 && arrayPtr != IntPtr.Zero)
                {
                    try
                    {
                        var array = (IObjectArray)Marshal.GetObjectForIUnknown(arrayPtr);
                        array.GetCount(out var count);
                        for (uint i = 0; i < count && fallback == IntPtr.Zero; i++)
                        {
                            var iid = DesktopIid();
                            if (array.GetAt(i, ref iid, out var candidate) != 0
                                || candidate == IntPtr.Zero)
                                continue;
                            if (DesktopId(candidate) != id) fallback = candidate;
                            else Marshal.Release(candidate);
                        }
                    }
                    finally
                    {
                        Marshal.Release(arrayPtr);
                    }
                }
                if (fallback == IntPtr.Zero) return; // Cannot delete the only desktop.
                try
                {
                    InternalRemoveDesktop(target, fallback);
                }
                finally
                {
                    Marshal.Release(fallback);
                }
            }
            finally
            {
                Marshal.Release(target);
            }
        }

        public void RenameDesktop(string desktopName, string newName)
        {
            var guid = ResolveToGuid(desktopName);
            if (guid is { } id) RenameDesktopByGuid(FormatId(id), newName);
        }

        private void RenameDesktopByGuid(string guid, string newName)
        {
            if (_internal == null) return;
            var id = Guid.Parse(guid);
            if (InternalFindDesktop(ref id, out var desktop) != 0 || desktop == IntPtr.Zero)
                return;
            try
            {
                InternalSetName(desktop, newName);
            }
            finally
            {
                Marshal.Release(desktop);
            }
        }

        public void SwitchDesktop(string desktopName)
        {
            if (_internal == null)
                throw new InvalidOperationException("Internal VDM not initialized");
            var guid = ResolveToGuid(desktopName);
            if (guid is not { } id) return;
            if (InternalFindDesktop(ref id, out var desktop) != 0 || desktop == IntPtr.Zero)
                return;
            try
            {
                InternalSwitchDesktop(desktop);
            }
            finally
            {
                Marshal.Release(desktop);
            }
        }
    }
}
