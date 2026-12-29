using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SuperDock;

/// <summary>
/// 桌面图标隐藏/恢复：直接定位桌面图标视图（SHELLDLL_DefView 下的 SysListView32），
/// 读取真实可见状态后，再向 DefView 发送 WM_COMMAND 0x7402（资源管理器"查看 > 显示桌面图标"）。
/// 之前只发消息、不核对实际状态，一旦状态文件与实际不一致，会反向切换：
/// 打开盒子时桌面图标还在，点“还原”反而把图标全部隐藏。
/// </summary>
internal static class DesktopIconHost
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string className, string windowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string windowName);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder name, int count);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);

    delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    public static bool IsHidden { get; private set; }
    /// <summary>图标是不是我们隐藏的；用户自己隐藏的图标我们不接管、也不擅自恢复。</summary>
    static bool owned;

    /// <summary>包含桌面图标视图的顶层窗口（Progman 或 WorkerW），用于把整理盒子沉到桌面层。</summary>
    public static IntPtr DesktopRootWindow()
    {
        var list = DesktopListView(out var defView);
        if (defView == IntPtr.Zero) defView = FirstDefView();
        return defView == IntPtr.Zero ? IntPtr.Zero : GetAncestor(defView, 2 /*GA_ROOT*/);
    }

    /// <summary>隐藏状态持久化：强杀后下次启动能识别并还原。</summary>
    static readonly string StateFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SuperDock", "desk-icons-state.txt");

    static void WriteState(string state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
            File.WriteAllText(StateFile, state);
        }
        catch
        {
            // 状态文件只是自愈用的便利功能
        }
    }

    static string? ReadState()
    {
        try
        {
            return File.Exists(StateFile) ? File.ReadAllText(StateFile).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>隐藏桌面图标（幂等，按真实可见状态决定）。</summary>
    public static void Hide()
    {
        if (!TryIconsVisible(out var visible))
        {
            // 找不到图标列表时退回旧逻辑，只能尽力而为。
            if (!SetIconsVisible(false)) return;
            IsHidden = true;
            owned = true;
            WriteState("hidden");
            ActivityStore.Write("桌面整理", message: "已隐藏桌面原始图标");
            return;
        }
        if (!visible)
        {
            // 图标已经被本程序隐藏（例如 Win+D 收起盒子后保留隐藏状态）：继续持有隐藏状态。
            if (IsHidden && owned)
            {
                WriteState("hidden");
                return;
            }
            // 桌面图标本来就是关的（用户自己的设置）：不接管，关闭盒子时也不擅自打开。
            IsHidden = false;
            owned = false;
            WriteState("visible");
            return;
        }
        if (!SetIconsVisible(false))
        {
            ActivityStore.Write("桌面整理", message: "隐藏桌面图标失败（未找到桌面图标视图）");
            return;
        }
        IsHidden = true;
        owned = true;
        WriteState("hidden");
        ActivityStore.Write("桌面整理", message: "已隐藏桌面原始图标");
    }

    /// <summary>恢复桌面图标（幂等，只恢复我们自己隐藏的）。</summary>
    public static void Restore()
    {
        if (!IsHidden || !owned) return;
        if (!SetIconsVisible(true))
        {
            ActivityStore.Write("桌面整理", message: "恢复桌面图标失败（未找到桌面图标视图）");
            return;
        }
        IsHidden = false;
        owned = false;
        WriteState("visible");
        ActivityStore.Write("桌面整理", message: "已恢复桌面图标");
    }

    /// <summary>程序启动时发现上次退出时图标仍处于隐藏（含强杀），按真实状态还原。</summary>
    public static void RecoverIfOrphaned()
    {
        var state = ReadState();
        if (state != "hidden")
        {
            IsHidden = false;
            owned = false;
            return;
        }
        if (!TryIconsVisible(out var visible) || visible)
        {
            // 状态文件说隐藏，但实际是可见的：只修状态，不再反向切换。
            WriteState("visible");
            IsHidden = false;
            owned = false;
            return;
        }
        if (SetIconsVisible(true))
        {
            IsHidden = false;
            owned = false;
            WriteState("visible");
            ActivityStore.Write("桌面整理", message: "启动时发现上次残留的隐藏状态，已恢复桌面图标");
        }
    }

    static bool TryIconsVisible(out bool visible)
    {
        var list = DesktopListView(out _);
        if (list == IntPtr.Zero)
        {
            visible = true;
            return false;
        }
        visible = IsWindowVisible(list);
        return true;
    }

    /// <summary>
    /// 把桌面图标设成指定状态，返回是否成功。
    /// 只改图标列表的可见性（ShowWindow），不再发送"显示桌面图标"切换消息：
    /// 那条消息是相对翻转，Explorer 内部状态一旦和实际可见性不一致，
    /// 就会出现“关闭面板反而把图标全隐藏”的反向结果。
    /// </summary>
    static bool SetIconsVisible(bool visible)
    {
        try
        {
            var list = DesktopListView(out _);
            if (list == IntPtr.Zero)
            {
                ActivityStore.Write("桌面整理", message: "未找到桌面图标视图窗口");
                return false;
            }
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (IsWindowVisible(list) == visible) return true;
                ShowWindow(list, visible ? 5 /*SW_SHOW*/ : 0 /*SW_HIDE*/);
                Thread.Sleep(120);
            }
            if (IsWindowVisible(list) == visible) return true;
            ActivityStore.Write("桌面整理", message: $"桌面图标切换未生效（期望 visible={visible}）");
            return false;
        }
        catch (Exception ex)
        {
            ActivityStore.Write("桌面图标切换失败", message: ex.Message);
            return false;
        }
    }

    /// <summary>面板开着时兜底：Explorer 刷新桌面又把图标显示出来时，重新隐藏。</summary>
    public static void KeepHidden()
    {
        try
        {
            var list = DesktopListView(out _);
            if (list != IntPtr.Zero && IsWindowVisible(list)) ShowWindow(list, 0 /*SW_HIDE*/);
        }
        catch { }
    }

    /// <summary>
    /// 桌面图标列表：优先取“当前可见”的那个。系统里可能存在多个 Progman/WorkerW，
    /// FindWindow 拿到的第一个可能是隐藏的渲染宿主，向它发消息不会影响真正的桌面图标。
    /// </summary>
    static IntPtr DesktopListView(out IntPtr defView)
    {
        IntPtr bestDef = IntPtr.Zero, bestList = IntPtr.Zero;
        var bestVisible = false;

        void Consider(IntPtr host)
        {
            var def = FindWindowEx(host, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (def == IntPtr.Zero) return;
            var list = FindWindowEx(def, IntPtr.Zero, "SysListView32", null);
            if (list == IntPtr.Zero) return;
            var visible = IsWindowVisible(list);
            if (bestList == IntPtr.Zero || (visible && !bestVisible))
            {
                bestDef = def;
                bestList = list;
                bestVisible = visible;
            }
        }

        var progman = FindWindow("Progman", "Program Manager");
        if (progman != IntPtr.Zero) Consider(progman);
        EnumWindows((hWnd, _) =>
        {
            var name = new StringBuilder(64);
            GetClassName(hWnd, name, 64);
            if (name.ToString() == "WorkerW") Consider(hWnd);
            return true;
        }, IntPtr.Zero);

        defView = bestDef;
        return bestList;
    }

    /// <summary>兜底：任意一个 DefView（找不到图标列表时用于沉底计算）。</summary>
    static IntPtr FirstDefView()
    {
        var progman = FindWindow("Progman", "Program Manager");
        if (progman != IntPtr.Zero)
        {
            var def = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (def != IntPtr.Zero) return def;
        }
        IntPtr found = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            var name = new StringBuilder(64);
            GetClassName(hWnd, name, 64);
            if (name.ToString() != "WorkerW") return true;
            var def = FindWindowEx(hWnd, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (def == IntPtr.Zero) return true;
            found = def;
            return false;
        }, IntPtr.Zero);
        return found;
    }
}