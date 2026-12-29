using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SuperDock;

/// <summary>调用资源管理器原生右键菜单（IContextMenu），失败时由调用方回退到内置菜单。</summary>
internal static class ShellContextMenu
{
    [ComImport]
    [Guid("000214E6-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string name, out uint eaten, out IntPtr pidl, ref uint attrs);
        [PreserveSig] int EnumObjects(IntPtr hwnd, uint flags, out IntPtr enumerator);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        [PreserveSig] int CreateViewObject(IntPtr hwnd, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl, ref uint attrs);
        [PreserveSig] int GetUIObjectOf(IntPtr hwnd, uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] apidl, ref Guid riid, IntPtr reserved, out IntPtr ppv);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint flags, IntPtr name);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, out IntPtr outPidl);
    }

    [ComImport]
    [Guid("000214e4-0000-0000-c000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint flags);
        [PreserveSig] int InvokeCommand(IntPtr pici);
        [PreserveSig] int GetCommandString(IntPtr idCmd, uint type, IntPtr reserved, IntPtr name, uint max);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CmdInfo
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        public IntPtr lpParameters;
        public IntPtr lpDirectory;
        public int nShow;
        public int dwHotKey;
        public IntPtr hIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    static extern int SHParseDisplayName(string name, IntPtr pbc, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);

    [DllImport("shell32.dll", PreserveSig = true)]
    static extern int SHBindToParent(IntPtr pidl, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellFolder parent, out IntPtr childPidl);

    [DllImport("shell32.dll")]
    static extern void ILFree(IntPtr pidl);

    [DllImport("user32.dll")]
    static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    static extern int TrackPopupMenuEx(IntPtr hMenu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    const uint CmdFirst = 1;
    const uint CmdLast = 0x7FFF;

    public static bool Show(Window owner, string path, Point screenPoint, Action? afterCommand = null)
        => Show(owner, [path], screenPoint, afterCommand);

    public static bool Show(Window owner, IReadOnlyList<string> paths, Point screenPoint, Action? afterCommand = null)
    {
        if (paths.Count == 0) return false;
        var hwnd = new WindowInteropHelper(owner).Handle;
        if (hwnd == IntPtr.Zero) return false;
        // 原生多选菜单要求同一父目录，跨目录时回退到内置批量菜单。
        var parentDir = Path.GetDirectoryName(paths[0]);
        if (paths.Any(p => !string.Equals(Path.GetDirectoryName(p), parentDir, StringComparison.OrdinalIgnoreCase))) return false;

        var fullPidls = new List<IntPtr>();
        IShellFolder? folder = null;
        IContextMenu? menu = null;
        var hMenu = IntPtr.Zero;
        try
        {
            var children = new List<IntPtr>();
            foreach (var path in paths)
            {
                if (SHParseDisplayName(path, IntPtr.Zero, out var full, 0, out _) != 0 || full == IntPtr.Zero) return false;
                fullPidls.Add(full);
                if (folder == null)
                {
                    var iidFolder = typeof(IShellFolder).GUID;
                    if (SHBindToParent(full, ref iidFolder, out folder, out var child) != 0 || folder == null || child == IntPtr.Zero) return false;
                    children.Add(child);
                }
                else
                {
                    if (!TryChildPidl(full, out var child)) return false;
                    children.Add(child);
                }
            }
            var iidMenu = typeof(IContextMenu).GUID;
            if (folder!.GetUIObjectOf(hwnd, (uint)children.Count, children.ToArray(), ref iidMenu, IntPtr.Zero, out var ppv) != 0 || ppv == IntPtr.Zero) return false;
            try
            {
                menu = (IContextMenu)Marshal.GetObjectForIUnknown(ppv);
            }
            finally { Marshal.Release(ppv); }
            hMenu = CreatePopupMenu();
            if (hMenu == IntPtr.Zero) return false;
            // CMF_NORMAL(0) | CMF_EXPLORE(4) | CMF_CANRENAME(0x10)
            if (menu.QueryContextMenu(hMenu, 0, CmdFirst, CmdLast, 0x4 | 0x10) < 0) return false;
            SetForegroundWindow(hwnd);
            var command = TrackPopupMenuEx(hMenu, 0x0100 /*TPM_RETURNCMD*/ | 0x0002 /*TPM_RIGHTBUTTON*/, (int)Math.Round(screenPoint.X), (int)Math.Round(screenPoint.Y), hwnd, IntPtr.Zero);
            PostMessage(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
            if (command == 0) return true;
            var info = new CmdInfo
            {
                cbSize = Marshal.SizeOf<CmdInfo>(),
                hwnd = hwnd,
                lpVerb = (IntPtr)(uint)(command - CmdFirst),
                nShow = 1,
            };
            var ptr = Marshal.AllocHGlobal(info.cbSize);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                var hr = menu.InvokeCommand(ptr);
                if (hr == 0) afterCommand?.Invoke();
                return hr == 0;
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hMenu != IntPtr.Zero) DestroyMenu(hMenu);
            if (menu != null) try { Marshal.ReleaseComObject(menu); } catch { }
            if (folder != null) try { Marshal.ReleaseComObject(folder); } catch { }
            foreach (var pidl in fullPidls) ILFree(pidl);
        }
    }

    static bool TryChildPidl(IntPtr fullPidl, out IntPtr child)
    {
        child = IntPtr.Zero;
        var iidFolder = typeof(IShellFolder).GUID;
        if (SHBindToParent(fullPidl, ref iidFolder, out var parent, out child) != 0 || parent == null) return false;
        // 同一父目录时只取子 PIDL，释放临时的父文件夹对象。
        Marshal.ReleaseComObject(parent);
        return child != IntPtr.Zero;
    }
}
