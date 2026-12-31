using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IOPath = System.IO.Path;
using SuperDock.Search;
using System.Windows.Shapes;

namespace SuperDock;

/// <summary>
/// 360 桌面助手风格的整理盒子：一块真正半透明的玻璃盒贴在桌面上，
/// 顶部标签切换分类查看；文件始终留在原地不移动。
/// 打开盒子时把桌面原始图标移出可视区，收起时精确还原。
/// 支持折叠/展开、锁定位置、小中大视图切换、右下角拖拽调大小。
/// </summary>
internal static class DeskPanels
{
    static DeskBoxWindow? box;
    static DispatcherTimer? iconGuard;

    public static bool IsOpen => box is { };

    public static void EnableWinDToggle(bool enabled)
    {
        winDToggleEnabled = enabled;
        if (enabled) EnsureWinDHook(); else StopWinDHook();
    }

    public static void Show()
    {
        Hide(restoreIcons: false);
        List<DeskOrganizer.DesktopItem> items;
        try { items = DeskOrganizer.Scan(); }
        catch (Exception ex) { ActivityStore.Write("桌面扫描失败", message: ex.Message); return; }
        box = new DeskBoxWindow(items);
        box.Show();
        SinkToDesktop(box);
        DesktopIconHost.Hide();
        StartIconGuard();
    }

    public static void Hide() => Hide(restoreIcons: true);

    static void Hide(bool restoreIcons)
    {
        StopIconGuard();
        var closing = box;
        if (closing is not null)
        {
            closing.SuppressIconRestore = !restoreIcons;
            box = null;
            try { closing.Close(); }
            catch { }
        }
        if (restoreIcons && DesktopIconHost.IsHidden) DesktopIconHost.Restore();
    }

    internal static void NotifyClosedSafe(DeskBoxWindow window)
    {
        StopIconGuard();
        if (ReferenceEquals(box, window)) box = null;
        if (!window.SuppressIconRestore && DesktopIconHost.IsHidden) DesktopIconHost.Restore();
    }

    public static void Toggle()
    {
        if (IsOpen) Hide(); else Show();
    }

    /// <summary>右键菜单动作：organize=展示盒子，restore=收起盒子。</summary>
    public static void RunAction(string action)
    {
        if (action == "organize") Show();
        else Hide();
    }

    /// <summary>盒子被外部最小化（Win+D/最小化全部窗口）时收起并还原桌面图标，不再强行拉回。</summary>
    internal static void OnBoxStateChanged(DeskBoxWindow win)
    {
        if (win.WindowState != WindowState.Minimized) return;
        win.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!ReferenceEquals(box, win)) return;
            CollapseByShowDesktop(win);
        }));
    }

    static void CollapseByShowDesktop(DeskBoxWindow win)
    {
        if (!ReferenceEquals(box, win)) return;
        ActivityStore.Write("桌面整理", message: "已随 Win+D 收起");
        Hide(restoreIcons: true);
    }

    static void ToggleByWinD()
    {
        // Win+D 作为桌面分组的显隐开关：只切换盒子可见性，不取消分组，也不还原桌面图标。
        // 盒子虽然 IsVisible，但被刚激活的窗口盖住时，按可见处理为“未显示”，再次 Win+D 拉到最前。
        if (box is not { } win)
        {
            Show();
            if (box is { } shown) BringToFront(shown);
            ActivityStore.Write("桌面整理", message: "Win+D 已显示桌面分组");
            return;
        }
        if (IsBoxShowing(win))
        {
            win.Hide();
            DesktopIconHost.KeepHidden();
            ActivityStore.Write("桌面整理", message: "Win+D 已隐藏桌面分组");
            return;
        }
        if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
        win.Show();
        BringToFront(win);
        DesktopIconHost.KeepHidden();
        StartIconGuard();
        ActivityStore.Write("桌面整理", message: "Win+D 已显示桌面分组");
    }

    static bool IsBoxShowing(DeskBoxWindow win)
    {
        if (!win.IsVisible) return false;
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            if (hwnd == IntPtr.Zero) return true;
            var center = win.PointToScreen(new Point(win.ActualWidth / 2, win.ActualHeight / 2));
            var hit = WindowFromPoint(new WPoint { X = (int)Math.Round(center.X), Y = (int)Math.Round(center.Y) });
            if (hit == IntPtr.Zero) return false;
            return hit == hwnd || GetAncestor(hit, 2) == hwnd;
        }
        catch { return true; }
    }

    static void BringToFront(DeskBoxWindow win)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, IntPtr.Zero /*HWND_TOP*/, 0, 0, 0, 0, 0x0001 /*NOSIZE*/ | 0x0002 /*NOMOVE*/ | 0x0010 /*NOACTIVATE*/);
            win.Activate();
        }
        catch { }
    }

    internal static void DismissForWindowSwitch(DeskBoxWindow win, IntPtr target)
    {
        if (!ReferenceEquals(box, win) || !win.IsVisible) return;
        try
        {
            var boxHwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            // 只有目标窗口和桌面分组在同一块屏幕上才会互相遮挡，跨屏跳转时保留桌面分组。
            if (target != IntPtr.Zero && boxHwnd != IntPtr.Zero &&
                MonitorFromWindow(boxHwnd, 2 /*MONITOR_DEFAULTTONEAREST*/) != MonitorFromWindow(target, 2))
                return;
        }
        catch { }
        win.Hide();
        DesktopIconHost.KeepHidden();
    }

    static bool IsCloaked(Window win)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            return hwnd != IntPtr.Zero && DwmGetWindowAttribute(hwnd, 14 /*DWMWA_CLOAKED*/, out int cloaked, 4) == 0 && cloaked != 0;
        }
        catch { return false; }
    }

    /// <summary>程序退出时收起盒子并还原桌面图标（强杀场景靠启动时的孤儿状态恢复）。</summary>
    public static void RestoreIconsOnExit()
    {
        EnableWinDToggle(false);
        StopIconGuard();
        box?.Close();
        box = null;
        if (DesktopIconHost.IsHidden) DesktopIconHost.Restore();
    }

    /// <summary>面板开着时定时兜底：Explorer 刷新桌面重新显示图标时不会盖在面板上；被 Win+D 隐藏时收起盒子并还原图标。</summary>
    static void StartIconGuard()
    {
        StopIconGuard();
        iconGuard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        iconGuard.Tick += (_, _) =>
        {
            if (box is null || !DesktopIconHost.IsHidden) { StopIconGuard(); return; }
            if (!box.IsVisible) return; // Win+D 主动隐藏分组时保留隐藏状态，不当作意外最小化
            if (box.WindowState == WindowState.Minimized || IsCloaked(box)) { CollapseByShowDesktop(box); return; }
            DesktopIconHost.KeepHidden();
        };
        iconGuard.Start();
    }

    static void StopIconGuard()
    {
        iconGuard?.Stop();
        iconGuard = null;
    }

    // Win+D 接管为桌面整理盒子的显隐开关；只吞掉 D，不吞 Win 抬起，避免 Win 键被系统认为一直按着，
    // 导致后续 Alt+D/F1 等全局快捷键失效。吞掉 D 后补一次 Shift 轻敲，防止 Windows 把 Win 抬起识别成开始菜单。
    const int WH_KEYBOARD_LL = 13;
    const int VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_D = 0x44;
    delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string? lpModuleName);
    static IntPtr winDHook;
    static LowLevelKeyboardProc? winDProc;
    static bool winKeyDown, winDToggleEnabled;

    static void EnsureWinDHook()
    {
        if (winDHook != IntPtr.Zero) return;
        try
        {
            winDProc = WinDKeyboardProc;
            winDHook = SetWindowsHookEx(WH_KEYBOARD_LL, winDProc, GetModuleHandle(null), 0);
            winKeyDown = false;
        }
        catch { winDHook = IntPtr.Zero; winDProc = null; }
    }

    static void StopWinDHook()
    {
        winKeyDown = false;
        winDProc = null;
        if (winDHook == IntPtr.Zero) return;
        try { UnhookWindowsHookEx(winDHook); } catch { }
        winDHook = IntPtr.Zero;
    }

    static bool WinKeyHeld() => (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;
    static void TapShift() { keybd_event(0xA0, 0, 0, UIntPtr.Zero); keybd_event(0xA0, 0, 2, UIntPtr.Zero); }

    static IntPtr WinDKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && winDToggleEnabled)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                int msg = wParam.ToInt32();
                bool down = msg is 0x100 or 0x104;
                bool up = msg is 0x101 or 0x105;
                if (down && (info.vkCode == VK_LWIN || info.vkCode == VK_RWIN)) winKeyDown = true;
                else if (up && (info.vkCode == VK_LWIN || info.vkCode == VK_RWIN)) winKeyDown = false;
                else if (down && info.vkCode == VK_D && (winKeyDown || WinKeyHeld()))
                {
                    TapShift();
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(ToggleByWinD));
                    return (IntPtr)1;
                }
            }
        }
        catch { }
        return CallNextHookEx(winDHook, nCode, wParam, lParam);
    }

    /// <summary>
    /// 把盒子插到桌面层（z-order 沉底，桌面上、普通窗口下）。
    /// Win+D“显示桌面”会用 DWM Cloak 把盒子隐藏，由 StartIconGuard 检测并收起盒子。
    /// </summary>
    public static void SinkToDesktop(Window win)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            var root = DesktopIconHost.DesktopRootWindow();
            if (hwnd == IntPtr.Zero || root == IntPtr.Zero) return;
            // 找紧邻桌面之上的窗口，把自己插到它下面（即桌面正上方）
            var above = GetWindow(root, 3 /*GW_HWNDPREV*/);
            if (above == IntPtr.Zero) above = (IntPtr)1 /*HWND_BOTTOM*/;
            SetWindowPos(hwnd, above, 0, 0, 0, 0,
                0x0001 /*NOSIZE*/ | 0x0002 /*NOMOVE*/ | 0x0010 /*NOACTIVATE*/);
        }
        catch { /* 沉底失败不影响功能 */ }
    }

    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [StructLayout(LayoutKind.Sequential)] struct WPoint { public int X, Y; }
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(WPoint point);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd,int attr,out int value,int size=4);
}

/// <summary>带分类标签的整理盒子窗口（真透明，壁纸透出）。</summary>
internal sealed class DeskBoxWindow : Window
{
    internal bool SuppressIconRestore { get; set; }
    const double HeaderH = 44;
    const double Pad = 12;
    const double FallbackCollapsedHeight = 52;
    const int MaxRows = 4;
    const string CollapseIconPath = "M4,11 L10,5 L16,11 M4,18 L10,12 L16,18";
    const string ExpandIconPath = "M4,5 L10,11 L16,5 M4,12 L10,18 L16,12";

    // 图标尺寸档位：极小 / 小 / 中 / 大 / 超大（Ctrl+滚轮在区域内连续缩放，列表 ↔ 图标无缝切换）
    static readonly double[] Scales = [0.58, 0.76, 1.0, 1.32, 1.72];
    static readonly string[] ScaleNames = ["极小图标", "小图标", "中等图标", "大图标", "超大图标"];

    List<DeskOrganizer.DesktopItem> items;
    readonly StackPanel tabsPanel = new() { Orientation = Orientation.Horizontal };
    readonly WrapPanel iconGrid = new();
    readonly StackPanel listPanel = new();
    readonly Grid gridHost = new();
    readonly Dictionary<string, List<string>> orders = LoadOrders();
    static readonly string OrderFile = IOPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SuperDock", "DesktopOrganize", "order.json");
    static readonly string SortFile = IOPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SuperDock", "DesktopOrganize", "sort.json");
    static readonly string BoundsFile = IOPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SuperDock", "DesktopOrganize", "window.json");
    static readonly string ViewsFile = IOPath.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SuperDock", "DesktopOrganize", "views.json");
    readonly Dictionary<string, int> tabViews = LoadTabViews(); // 分类 → 视图样式（-1 列表，0..4 图标档位）
    sealed class WindowBounds
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
    }
    static readonly string[] SortNames = ["名称", "类型", "大小", "修改日期"];
    readonly Dictionary<string, (long Size, DateTime Modified)> fsCache = new(StringComparer.OrdinalIgnoreCase);
    string activeTab = "全部";
    int scaleIndex = 2;
    bool listMode;
    bool locked;
    bool collapsed;
    bool boundsRestored;
    bool manualSize;
    double expandedHeight;
    Button viewButton = null!;
    Button sortButton = null!;
    Button? lockButton, collapseButton, searchButton;
    TextBlock? lockGlyph;
    System.Windows.Shapes.Path? collapseIcon;
    Grid? titleRowHost;
    ScrollViewer? contentScroll;
    FrameworkElement? resizeGripHost;
    readonly List<FrameworkElement> hideWhenCollapsed = [];
    bool searchVisibleBeforeCollapse;
    Grid searchHost = null!;
    TextBox searchBox = null!;
    TextBlock searchPlaceholder = null!;
    SortMode sortMode = SortMode.Custom;
    bool sortAsc = true;
    string searchQuery = "";

    /// <summary>整理内容的排序方式：自定义 = 拖拽顺序，其余按属性排序（可反转升降序）。</summary>
    internal enum SortMode { Custom, Name, Type, Size, Modified }

    Point dragStart;
    FrameworkElement? dragTile;
    DeskOrganizer.DesktopItem? dragItem;
    bool dragCandidate;
    bool dragging;
    string? lastLaunchPath;
    long lastLaunchTicks;
    DispatcherTimer? clickTimer;
    DeskOrganizer.DesktopItem? pendingClickItem;

    // 批量选择：Ctrl/Shift 点选、空白处拖框、Ctrl+A 全选；选中项可批量拖出或删除。
    readonly HashSet<string> selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Border> tileByPath = new(StringComparer.OrdinalIgnoreCase);
    readonly List<(FrameworkElement Host, IntPtr Source)> windowPreviewHosts = [];
    readonly Dictionary<IntPtr, IntPtr> dwmThumbnails = new();
    readonly Dictionary<IntPtr, Image> windowPreviewSlots = new();
    readonly Dictionary<IntPtr, BitmapSource> windowSnapshots = new();
    readonly HashSet<IntPtr> pendingSnapshotCaptures = new();
    string? anchorPath;
    string? collapseOnUpPath;
    string? hoverPath;
    Border? marqueeBox;
    bool marqueeActive;
    Point marqueeStart;
    HashSet<string>? marqueeBase;
    Border? selectionBadge;
    TextBlock? selectionCountText;
    // 原地重命名（F2）：把当前图块/列表行的名称 TextBlock 换成输入框，Enter 提交、Esc 取消、失焦提交。
    TextBox? renameBox;
    TextBlock? renameLabel;
    DeskOrganizer.DesktopItem? renameItem;
    static readonly Brush TileHoverBrush = FrozenBrush(Color.FromArgb(32, 255, 255, 255));
    static readonly Brush TileSelectedBrush = FrozenBrush(Color.FromArgb(132, 58, 118, 230));
    static readonly Brush TileSelectedHoverBrush = FrozenBrush(Color.FromArgb(168, 78, 138, 250));
    static SolidColorBrush FrozenBrush(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }

    // 窗口位置拖动：不再依赖 DragMove（桌面上层窗口未被激活时 DragMove 会直接失败）。
    bool movingWindow;
    MouseButton moveButton = MouseButton.Left;
    Point moveCursorStart;
    double moveLeftStart;
    double moveTopStart;

    Panel ActiveGrid => listMode ? listPanel : iconGrid;
    double CellW => 88 * Scales[Math.Min(scaleIndex, Scales.Length - 1)];
    double CellH => 98 * Scales[Math.Min(scaleIndex, Scales.Length - 1)];
    double IconSize => 44 * Scales[Math.Min(scaleIndex, Scales.Length - 1)];

    public DeskBoxWindow(List<DeskOrganizer.DesktopItem> items)
    {
        this.items = items;
        Title = "桌面整理";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = false;
        ShowActivated = false;
        AllowDrop = true;
        DragOver += OnWorkspaceDragOver;
        Drop += OnWorkspaceDrop;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        Foreground = Theme.Text;
        UseLayoutRounding = true;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
        Resources.Add(typeof(ScrollBar), SlimScrollBarStyle());

        var area = SystemParameters.WorkArea;
        RestoreBounds(area);

        var (mode, asc) = LoadSortPrefs();
        sortMode = mode;
        sortAsc = asc;
        Content = Build();
        UpdateViewButton();
        UpdateSortButton();
        PreviewKeyDown += (_, e) =>
        {
            if (renameBox != null) return; // 内联重命名中由输入框自己处理 Enter/Esc
            if (e.Key == Key.Escape)
            {
                if (marqueeActive) { CancelMarquee(); e.Handled = true; return; }
                if (selectedPaths.Count > 0) { ClearSelection(); e.Handled = true; return; }
                if (searchHost is { Visibility: Visibility.Visible })
                {
                    // Esc：先清空搜索词，再按一次收起搜索框，最后才关窗口
                    if (searchBox.Text.Length > 0) searchBox.Clear();
                    else ToggleSearch();
                    e.Handled = true;
                    return;
                }
                Close();
                return;
            }
            if (searchBox is not null && searchBox.IsKeyboardFocused) return;
            if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
            {
                SelectAllVisible();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            {
                CopySelectedPaths();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.F2)
            {
                BeginRenameSelected();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.F5)
            {
                Rescan();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && selectedPaths.Count > 0)
            {
                LaunchSelected();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Delete && selectedPaths.Count > 0)
            {
                DeleteSelected();
                e.Handled = true;
            }
        };
        PreviewMouseMove += OnPointerMove;
        PreviewMouseLeftButtonUp += OnPointerUp;;
        PreviewMouseWheel += OnPreviewMouseWheel;
        // 鼠标手势：中键在盒子任意位置按住拖动；Alt + 左键也可在任意位置拖动窗口；Ctrl+中键在内容区切换图标样式。
        PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && contentScroll is not null && IsDescendantOf(e.OriginalSource as DependencyObject, contentScroll))
                {
                    ZoomView(1);
                    e.Handled = true;
                    return;
                }
                BeginWindowMove(MouseButton.Middle);
                if (movingWindow) e.Handled = true;
            }
            else if (e.ChangedButton == MouseButton.Left && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
            {
                BeginWindowMove(MouseButton.Left);
                if (movingWindow) e.Handled = true;
            }
        };
        PreviewMouseUp += (_, e) =>
        {
            if (movingWindow && e.ChangedButton == moveButton) EndWindowMove();
        };
        // 失焦后重新沉回桌面层，保证不压在其它窗口前面
        Deactivated += (_, _) => DeskPanels.SinkToDesktop(this);
        // Win+D“显示桌面”会把盒子最小化：ShowInTaskbar=false 时用户无法再找回它，
        // 桌面又会因为原生图标被隐藏而空白——所以拒绝保持最小化，立即恢复并沉回。
        StateChanged += (_, _) => DeskPanels.OnBoxStateChanged(this);
        Closed += (_, _) => DeskPanels.NotifyClosedSafe(this);
        Closed += (_, _) => CancelClickAction();
        Closed += (_, _) => SaveBounds();
        Loaded += (_, _) => StartAutoRefresh();
        LayoutUpdated += (_, _) => UpdateWindowThumbnails();
        Closed += (_, _) => StopAutoRefresh();
        Closed += (_, _) => ClearWindowThumbnails();
        ClipboardNotes.Changed += OnClipboardNotesChanged;
        Closed += (_, _) => ClipboardNotes.Changed -= OnClipboardNotesChanged;
        AttachResizeGrip();
    }

    // 位置与大小记忆：本地 window.json 保存上次拖到的位置和拖拽调整后的尺寸；跨重启恢复。
    static WindowBounds? LoadBounds()
    {
        try
        {
            if (!File.Exists(BoundsFile)) return null;
            var bounds = JsonSerializer.Deserialize<WindowBounds>(File.ReadAllText(BoundsFile));
            return bounds is not null && double.IsFinite(bounds.Left) && double.IsFinite(bounds.Top)
                && double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height) ? bounds : null;
        }
        catch { return null; }
    }

    void SaveBounds()
    {
        try
        {
            if (!double.IsFinite(Left) || !double.IsFinite(Top) || !double.IsFinite(Width)) return;
            var height = collapsed ? expandedHeight : Height;
            if (!double.IsFinite(height) || height <= 0) return;
            Directory.CreateDirectory(IOPath.GetDirectoryName(BoundsFile)!);
            File.WriteAllText(BoundsFile, JsonSerializer.Serialize(new WindowBounds { Left = Left, Top = Top, Width = Width, Height = height }));
        }
        catch { /* 位置保存失败不影响整理 */ }
    }

    void RestoreBounds(Rect area)
    {
        var minWidth = Math.Min(620, Math.Max(320, area.Width - 40));
        var maxWidth = Math.Max(minWidth, area.Width - 40);
        var baseHeight = HeaderH + 2 * CellH + Pad * 2;
        var minHeight = Math.Min(baseHeight, Math.Max(HeaderH + Pad, area.Height - 60));
        var maxHeight = Math.Max(minHeight, area.Height - 60);
        var defaultWidth = Math.Min(1180, Math.Max(1, area.Width - 60));
        var defaultHeight = HeaderH + Math.Min(MaxRows, 3) * CellH + Pad * 2;
        var saved = LoadBounds();
        boundsRestored = saved is not null;
        var width = Math.Clamp(saved is null ? defaultWidth : saved.Width, minWidth, maxWidth);
        var height = Math.Clamp(saved is null ? defaultHeight : saved.Height, minHeight, maxHeight);
        var left = saved is null ? area.Left + (area.Width - width) / 2 : Math.Clamp(saved.Left, area.Left, Math.Max(area.Left, area.Right - width));
        var top = saved is null ? area.Top + 28 : Math.Clamp(saved.Top, area.Top, Math.Max(area.Top, area.Bottom - height));
        Width = width;
        Height = height;
        expandedHeight = height;
        Left = left;
        Top = top;
    }

    // 自动刷新：监听用户/公共桌面目录的增删改名，并轮询回收站是否非空；检测到变化后防抖重扫，无需右键“重新扫描”。
    readonly List<FileSystemWatcher> desktopWatchers = new();
    DispatcherTimer? fileRefreshTimer, recycleTimer, workspaceTimer;
    bool recycleHasItems, autoRefreshActive;
    string workspaceSignature = "";

    void StartAutoRefresh()
    {
        StopAutoRefresh();
        autoRefreshActive = true;
        recycleHasItems = ShellIcons.RecycleBinHasItems();
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Desktop), Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) })
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                };
                watcher.Created += (_, _) => QueueAutoRescan();
                watcher.Deleted += (_, _) => QueueAutoRescan();
                watcher.Renamed += (_, _) => QueueAutoRescan();
                watcher.Error += (_, _) => QueueAutoRescan(700);
                watcher.EnableRaisingEvents = true;
                desktopWatchers.Add(watcher);
            }
            catch { /* 目录监视失败不影响手动刷新 */ }
        }
        fileRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        fileRefreshTimer.Tick += (_, _) => { fileRefreshTimer!.Stop(); AutoRescan(); };
        // 回收站空/满没有可靠的文件事件，定时查询当前状态，状态翻转时刷新图标。
        recycleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        recycleTimer.Tick += (_, _) =>
        {
            if (ShellIcons.RecycleBinHasItems() == recycleHasItems) return;
            recycleHasItems = !recycleHasItems;
            QueueAutoRescan();
        };
        recycleTimer.Start();
        DeskOrganizer.EnsureWorkspaceDirectory();
        try
        {
            var watcher = new FileSystemWatcher(DeskOrganizer.WorkspaceDirectory)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
            };
            watcher.Created += (_, _) => QueueAutoRescan();
            watcher.Deleted += (_, _) => QueueAutoRescan();
            watcher.Renamed += (_, _) => QueueAutoRescan();
            watcher.Error += (_, _) => QueueAutoRescan(700);
            watcher.EnableRaisingEvents = true;
            desktopWatchers.Add(watcher);
        }
        catch { /* 工作区目录监视失败不影响手动刷新 */ }
        workspaceSignature = DeskOrganizer.WorkspaceWindowsSignature();
        workspaceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        workspaceTimer.Tick += (_, _) =>
        {
            if (!autoRefreshActive || !IsLoaded || dragging || dragCandidate || marqueeActive || renameBox != null) return;
            var signature = DeskOrganizer.WorkspaceWindowsSignature();
            if (string.Equals(signature, workspaceSignature, StringComparison.Ordinal)) return;
            workspaceSignature = signature;
            Rescan();
        };
        workspaceTimer.Start();
    }

    void StopAutoRefresh()
    {
        autoRefreshActive = false;
        foreach (var watcher in desktopWatchers) { try { watcher.EnableRaisingEvents = false; watcher.Dispose(); } catch { } }
        desktopWatchers.Clear();
        fileRefreshTimer?.Stop(); fileRefreshTimer = null;
        recycleTimer?.Stop(); recycleTimer = null;
        workspaceTimer?.Stop(); workspaceTimer = null;
    }

    void QueueAutoRescan(int delayMs = 350)
    {
        if (!autoRefreshActive) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => QueueAutoRescan(delayMs))); return; }
        if (fileRefreshTimer is null) return;
        fileRefreshTimer.Stop();
        fileRefreshTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        fileRefreshTimer.Start();
    }

    void AutoRescan()
    {
        if (!autoRefreshActive || !IsLoaded) return;
        // 拖拽/按住图标/框选/重命名操作中不重建界面，等操作结束后再刷新。
        if (dragging || dragCandidate || marqueeActive || renameBox != null) { QueueAutoRescan(500); return; }
        Rescan();
    }

    FrameworkElement Build()
    {
        var shell = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0.6, 1),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(120, 22, 28, 42), 0),
                    new GradientStop(Color.FromArgb(92, 12, 16, 26), 1),
                },
            },
            BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
        };
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 标签 + 工具
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 标题栏：左侧拖动手柄 + 分类标签，右侧工具；除按钮/输入框等交互控件外，整条标题栏都可按住拖动。
        var titleRow = new Grid { Margin = new Thickness(8, 10, 8, 4), Background = Brushes.Transparent, Cursor = Cursors.SizeAll };
        titleRowHost = titleRow;
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.MouseDown += (_, e) =>
        {
            if (IsInteractive(e.OriginalSource as DependencyObject)) return;
            if (e.ChangedButton == MouseButton.Left)
            {
                if (e.ClickCount == 2) { ToggleCollapse(); e.Handled = true; return; }
                BeginWindowMove(MouseButton.Left);
                if (movingWindow) e.Handled = true;
            }
            else if (e.ChangedButton == MouseButton.Right)
            {
                // 标题栏空白处右键按住拖动也可移动窗口
                BeginWindowMove(MouseButton.Right);
                if (movingWindow) e.Handled = true;
            }
        };

        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        lockButton = GhostButton("\uE840", "锁定整理盒子位置（锁定后不能移动盒子或拖动图标）", () => ToggleLock());
        lockGlyph = (TextBlock)lockButton.Content;
        lockGlyph.FontSize = 14;
        lockGlyph.Opacity = .85;
        tools.Children.Add(lockButton);
        collapseButton = GhostButton("", "折叠为标题栏（双击标题栏也可切换）", () => ToggleCollapse());
        collapseIcon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(CollapseIconPath), Stroke = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)), StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Width = 13, Height = 13, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        collapseButton.Content = collapseIcon;
        tools.Children.Add(collapseButton);
        // 批量选择后显示的计数（未选中时隐藏，不占视觉；批量删除走 Delete 键或右键菜单）
        selectionCountText = new TextBlock { Text = "已选 0 项", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
        var selectBox = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(96, 58, 118, 230)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(160, 120, 170, 255)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand, Visibility = Visibility.Collapsed,
            Child = selectionCountText, Tag = "no-drag",
            ToolTip = "多选：Ctrl/Shift 点击，空白处拖动框选，Ctrl+A 全选；F2 重命名 · Enter 打开 · Delete 移入回收站 · Ctrl+C 复制路径 · F5 刷新；点击此处取消选择",
        };
        selectBox.MouseLeftButtonUp += (_, _) => ClearSelection();
        selectionBadge = selectBox;
        tools.Children.Add(selectBox);
        // 搜索入口：展开一个内联搜索框，在整理内容里按名称/类型快速过滤
        searchHost = BuildSearchBox();
        tools.Children.Add(searchHost);
        searchButton = GhostButton("\uE721", "搜索（在整理内容里快速查找）", () => ToggleSearch());
        tools.Children.Add(searchButton);
        viewButton = GhostButton("\uE8B2", "切换视图（极小 / 小 / 中 / 大 / 超大图标 / 列表）", () => ShowViewMenu());
        viewButton.Width = double.NaN;
        viewButton.Padding = new Thickness(8, 0, 8, 0);
        viewButton.Content = ViewButtonFace("\uE8B2", "中图标");
        tools.Children.Add(viewButton);
        // 排序方式：切换视图旁边的排序按钮（名称 / 类型 / 大小 / 修改日期，可反转升降序）
        sortButton = GhostButton("\uE8CB", "排序方式（名称 / 类型 / 大小 / 修改日期）", () => ShowSortMenu());
        sortButton.Width = double.NaN;
        sortButton.Padding = new Thickness(8, 0, 8, 0);
        sortButton.Content = ViewButtonFace("\uE8CB", "排序");
        tools.Children.Add(sortButton);
        tools.Children.Add(GhostButton("\uE711", "收起（还原桌面）", () => Close()));
        hideWhenCollapsed.Add(searchButton);
        hideWhenCollapsed.Add(viewButton);
        hideWhenCollapsed.Add(sortButton);
        var dragGrip = BuildDragGrip();
        titleRow.Children.Add(dragGrip);
        Grid.SetColumn(dragGrip, 0);
        titleRow.Children.Add(tools);
        Grid.SetColumn(tools, 2);
        tabsPanel.SetValue(Grid.ColumnProperty, 1);
        titleRow.Children.Add(tabsPanel);
        Grid.SetRow(titleRow, 0);
        root.Children.Add(titleRow);

        // 图标网格
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(12, 2, 6, 8),
            Background = Brushes.Transparent,
        };
        contentScroll = scroll;
        scroll.ScrollChanged += (_, _) => UpdateWindowThumbnails();
        iconGrid.Margin = new Thickness(6, 2, 6, 2);
        listPanel.Margin = new Thickness(6, 2, 6, 2);
        listPanel.Visibility = Visibility.Collapsed;
        gridHost.Background = Brushes.Transparent;
        marqueeBox = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(46, 74, 144, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(210, 120, 170, 255)),
            BorderThickness = new Thickness(1), Visibility = Visibility.Collapsed, IsHitTestVisible = false,
        };
        Panel.SetZIndex(marqueeBox, 10);
        gridHost.Children.Add(iconGrid);
        gridHost.Children.Add(listPanel);
        gridHost.Children.Add(marqueeBox);
        scroll.Content = gridHost;
        // 空白处按下：开始拖框多选（无修饰键时先清空已选）；用 Preview 保证在图块 MouseDown 之前分流
        scroll.PreviewMouseLeftButtonDown += OnCanvasMouseDown;
        gridHost.LostMouseCapture += (_, _) => { if (marqueeActive) CancelMarquee(); };
        // 拖动过程中若被系统抢走鼠标捕获（Alt+Tab 等），按当前位置落盘并复位，避免半拖状态卡住。
        iconGrid.LostMouseCapture += (_, _) => { if (dragging) CommitOrder(iconGrid); ResetDrag(); };
        listPanel.LostMouseCapture += (_, _) => { if (dragging) CommitOrder(listPanel); ResetDrag(); };
        LostMouseCapture += (_, _) =>
        {
            if (movingWindow) EndWindowMove();
            else if (dragging) { CommitOrder(ActiveGrid); BuildGrid(); }
            ResetDrag();
        };
        // 空白处右键：排序方式 + 多选操作 + 重新扫描（图块自身的右键仍弹系统菜单）
        gridHost.MouseRightButtonUp += (_, e) => { ShowBackgroundMenu(); e.Handled = true; };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        shell.Child = root;
        BuildTabs();
        ApplyTabView(activeTab, adjustHeight: !boundsRestored);
        BuildGrid();
        return shell;
    }

    // ------------------------------------------------------------------ 窗口移动 / 视图

    /// <summary>标题栏左侧的拖动手柄（六点抓握图标），提示可以按住拖动窗口。</summary>
    FrameworkElement BuildDragGrip()
    {
        var dots = new UniformGrid
        {
            Columns = 2, Rows = 3, Width = 9, Height = 13,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        for (var i = 0; i < 6; i++)
            dots.Children.Add(new Ellipse
            {
                Width = 2.6, Height = 2.6, Fill = new SolidColorBrush(Color.FromArgb(195, 255, 255, 255)),
                Margin = new Thickness(0.8), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
        var grip = new Border
        {
            Width = 22, Height = 26, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent,
            Cursor = Cursors.SizeAll, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0),
            Child = dots,
            ToolTip = "按住拖动整理盒子\nAlt + 左键 或 鼠标中键：在任意位置拖动\n右键按住标题栏也可拖动 · 双击标题栏折叠/展开",
        };
        grip.MouseEnter += (_, _) => grip.Background = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255));
        grip.MouseLeave += (_, _) => grip.Background = Brushes.Transparent;
        return grip;
    }

    static bool IsInteractive(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ButtonBase or TextBoxBase or ScrollBar or Thumb or ComboBox or MenuItem) return true;
            if (node is FrameworkElement fe && fe.Tag is string tag && tag == "no-drag") return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    static bool IsMouseButtonPressed(MouseButton button) => button switch
    {
        MouseButton.Left => Mouse.LeftButton == MouseButtonState.Pressed,
        MouseButton.Middle => Mouse.MiddleButton == MouseButtonState.Pressed,
        MouseButton.Right => Mouse.RightButton == MouseButtonState.Pressed,
        _ => false,
    };

    void BeginWindowMove(MouseButton button = MouseButton.Left)
    {
        if (locked) return;
        if (!GetCursorPos(out var cursor)) return;
        moveButton = button;
        moveCursorStart = new Point(cursor.X, cursor.Y);
        moveLeftStart = Left;
        moveTopStart = Top;
        movingWindow = true;
        try { Mouse.Capture(this); } catch { }
    }

    void EndWindowMove()
    {
        if (!movingWindow) return;
        movingWindow = false;
        if (Equals(Mouse.Captured, this)) Mouse.Capture(null);
        SaveBounds();
    }

    void OnPointerUp(object sender, MouseButtonEventArgs e)
    {
        if (marqueeActive)
        {
            EndMarquee();
            e.Handled = true;
            return;
        }
        // 关键：普通点击（按钮、标签、菜单）不能清鼠标捕获，
        // 否则 ButtonBase 收不到完整按下/抬起，会表现为所有按钮点了没反应。
        if (movingWindow) EndWindowMove();
        var clicked = dragItem;
        var plainClick = dragCandidate && !dragging && clicked is not null
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0;
        if (dragging)
        {
            CommitOrder(ActiveGrid);
            BuildGrid(); // 拖拽中可能静默切回了自定义顺序，按保存的顺序重排一次
        }
        else if (collapseOnUpPath is { Length: > 0 } collapse && selectedPaths.Count > 1)
        {
            // 在已多选的图块上普通单击（没有拖动）：松开后收敛为单选，符合资源管理器习惯。
            selectedPaths.Clear();
            selectedPaths.Add(collapse);
            anchorPath = collapse;
            RefreshSelectionVisuals();
            plainClick = false;
        }
        // 普通单击（未拖动、无修饰键）：延迟一个双击间隔再执行，程序已打开则切到已存在窗口，否则启动；
        // 若用户紧接着双击，ClickCount==2 分支会取消这里的延迟动作并改为打开新窗口。
        if (plainClick && clicked is not null) ScheduleClickAction(clicked);
        if (dragging || dragCandidate) ResetDrag();
    }

    void OnPointerMove(object sender, MouseEventArgs e)
    {
        if (marqueeActive)
        {
            if (e.LeftButton != MouseButtonState.Pressed) { EndMarquee(); return; }
            UpdateMarquee(e.GetPosition(gridHost));
            e.Handled = true;
            return;
        }
        if (movingWindow)
        {
            if (!IsMouseButtonPressed(moveButton)) { EndWindowMove(); return; }
            if (!GetCursorPos(out var cursor)) return;
            var dpi = VisualTreeHelper.GetDpi(this);
            Left = moveLeftStart + (cursor.X - moveCursorStart.X) / dpi.DpiScaleX;
            Top = moveTopStart + (cursor.Y - moveCursorStart.Y) / dpi.DpiScaleY;
            e.Handled = true;
            return;
        }
        if (!dragCandidate || dragTile is null) return;
        var panel = ActiveGrid;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            ResetDrag();
            return;
        }
        // 指针离开盒子窗口：切换为系统文件拖拽，可投给资源管理器、聊天工具等直接使用
        var windowPos = e.GetPosition(this);
        if (windowPos.X < -6 || windowPos.Y < -6 || windowPos.X > ActualWidth + 6 || windowPos.Y > ActualHeight + 6)
        {
            StartFileDragOut();
            e.Handled = true;
            return;
        }
        var position = e.GetPosition(panel);
        if (!dragging)
        {
            if (Math.Abs(position.X - dragStart.X) < 6 && Math.Abs(position.Y - dragStart.Y) < 6) return;
            if (locked || searchQuery.Length > 0) return; // 锁定/搜索过滤时只允许拖出，不重排
            if (sortMode != SortMode.Custom)
            {
                // 用户想手动重排：静默切回自定义顺序（重排意图优先于已选排序）
                sortMode = SortMode.Custom;
                UpdateSortButton();
                SaveSortPrefs();
            }
            dragging = true;
            CancelClickAction();
            collapseOnUpPath = null;
            dragTile.Opacity = .55;
            Mouse.OverrideCursor = Cursors.SizeAll;
        }
        MoveTile(panel, position);
        e.Handled = true;
    }

    /// <summary>拖出盒子：以系统文件拖拽发起，支持把当前批量选中的文件/文件夹一起拖出。</summary>
    void StartFileDragOut()
    {
        var item = dragItem;
        var source = dragTile;
        var paths = new List<string>();
        foreach (var selected in SelectedItems())
        {
            if (!selectedPaths.Contains(selected.FullPath)) continue;
            if (selected.FullPath.StartsWith("::")) continue; // 此电脑/回收站等虚拟项不支持文件拖拽
            if (File.Exists(selected.FullPath) || Directory.Exists(selected.FullPath)) paths.Add(selected.FullPath);
        }
        ResetDrag();
        if (paths.Count == 0 && item is not null && !item.FullPath.StartsWith("::") && (File.Exists(item.FullPath) || Directory.Exists(item.FullPath)))
            paths.Add(item.FullPath);
        if (paths.Count == 0 || source is null) return;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, paths.ToArray());
            DragDrop.DoDragDrop(source, data, DragDropEffects.Copy | DragDropEffects.Link);
        }
        catch { /* 拖拽失败不影响其他操作 */ }
    }

    // ------------------------------------------------------------------ 批量选择 / 框选 / 批量操作

    void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.Handled) return;
        var source = e.OriginalSource as DependencyObject;
        if (NoteAt(source) is { } note)
        {
            if (IsNoteDelete(source)) ClipboardNotes.Remove(note);
            else ClipboardNotes.Restore(note);
            e.Handled = true;
            return;
        }
        if (InsideTile(source) || InsideScrollBar(source)) return;
        if (dragCandidate || dragging) ResetDrag();
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (!ctrl && !shift) selectedPaths.Clear();
        anchorPath = null;
        collapseOnUpPath = null;
        marqueeBase = new HashSet<string>(selectedPaths, StringComparer.OrdinalIgnoreCase);
        marqueeActive = true;
        marqueeStart = e.GetPosition(gridHost);
        if (marqueeBox is not null)
        {
            marqueeBox.Margin = new Thickness(marqueeStart.X, marqueeStart.Y, 0, 0);
            marqueeBox.Width = 0;
            marqueeBox.Height = 0;
            marqueeBox.Visibility = Visibility.Visible;
        }
        try { gridHost.CaptureMouse(); } catch { }
        RefreshSelectionVisuals();
        e.Handled = true;
    }

    ClipboardNote? NoteAt(DependencyObject? node)
    {
        while (node is not null && !ReferenceEquals(node, gridHost))
        {
            if (node is Border { Tag: ClipboardNote note }) return note;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    bool IsNoteDelete(DependencyObject? node)
    {
        while (node is not null && !ReferenceEquals(node, gridHost))
        {
            if (node is FrameworkElement { Tag: "note-delete" }) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    bool InsideTile(DependencyObject? node)
    {
        while (node is not null && !ReferenceEquals(node, gridHost))
        {
            if (node is Border border && border.Tag is string tag && tag.Length > 0 && (tag == "note" || tileByPath.ContainsKey(tag))) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    static bool InsideScrollBar(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ScrollBar || node is TextBox) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    void UpdateMarquee(Point current)
    {
        var rect = new Rect(
            Math.Min(marqueeStart.X, current.X), Math.Min(marqueeStart.Y, current.Y),
            Math.Abs(current.X - marqueeStart.X), Math.Abs(current.Y - marqueeStart.Y));
        if (marqueeBox is not null)
        {
            marqueeBox.Margin = new Thickness(rect.X, rect.Y, 0, 0);
            marqueeBox.Width = Math.Max(1, rect.Width);
            marqueeBox.Height = Math.Max(1, rect.Height);
        }
        selectedPaths.Clear();
        if (marqueeBase is not null) selectedPaths.UnionWith(marqueeBase);
        if (rect.Width >= 2 || rect.Height >= 2)
        {
            foreach (var pair in tileByPath)
            {
                try
                {
                    var bounds = pair.Value.TransformToAncestor(gridHost).TransformBounds(new Rect(new Point(0, 0), pair.Value.RenderSize));
                    if (rect.IntersectsWith(bounds)) selectedPaths.Add(pair.Key);
                }
                catch { }
            }
        }
        anchorPath = null;
        RefreshSelectionVisuals();
    }

    void EndMarquee()
    {
        if (!marqueeActive) return;
        marqueeActive = false;
        marqueeBase = null;
        if (marqueeBox is not null) marqueeBox.Visibility = Visibility.Collapsed;
        if (Equals(Mouse.Captured, gridHost)) { try { gridHost.ReleaseMouseCapture(); } catch { } }
        RefreshSelectionVisuals();
    }

    void CancelMarquee()
    {
        if (!marqueeActive) return;
        marqueeActive = false;
        marqueeBase = null;
        if (marqueeBox is not null) marqueeBox.Visibility = Visibility.Collapsed;
        RefreshSelectionVisuals();
    }

    void RefreshSelectionVisuals()
    {
        foreach (var pair in tileByPath)
            ApplyTileBackground(pair.Value, pair.Key, string.Equals(hoverPath, pair.Key, StringComparison.OrdinalIgnoreCase));
        var count = selectedPaths.Count;
        if (selectionBadge is not null) selectionBadge.Visibility = count > 0 && !collapsed ? Visibility.Visible : Visibility.Collapsed;
        if (selectionCountText is not null) selectionCountText.Text = $"已选 {count} 项";
    }

    void ApplyTileBackground(Border tile, string path, bool hovered)
    {
        var selected = selectedPaths.Contains(path);
        tile.Background = selected ? (hovered ? TileSelectedHoverBrush : TileSelectedBrush)
            : hovered ? TileHoverBrush : Brushes.Transparent;
    }

    void SetTileHover(Border tile, DeskOrganizer.DesktopItem item, bool hovered)
    {
        if (hovered) hoverPath = item.FullPath;
        else if (string.Equals(hoverPath, item.FullPath, StringComparison.OrdinalIgnoreCase)) hoverPath = null;
        ApplyTileBackground(tile, item.FullPath, hovered);
    }

    void ClearSelection()
    {
        if (selectedPaths.Count == 0) return;
        selectedPaths.Clear();
        anchorPath = null;
        collapseOnUpPath = null;
        RefreshSelectionVisuals();
    }

    void SelectOnly(DeskOrganizer.DesktopItem item)
    {
        selectedPaths.Clear();
        selectedPaths.Add(item.FullPath);
        anchorPath = item.FullPath;
        collapseOnUpPath = null;
        RefreshSelectionVisuals();
    }

    void SelectAllVisible()
    {
        selectedPaths.Clear();
        foreach (var path in tileByPath.Keys) selectedPaths.Add(path);
        anchorPath = SelectedItems().FirstOrDefault()?.FullPath;
        collapseOnUpPath = null;
        RefreshSelectionVisuals();
    }

    void ToggleSelection(DeskOrganizer.DesktopItem item)
    {
        if (!selectedPaths.Remove(item.FullPath)) selectedPaths.Add(item.FullPath);
        anchorPath = item.FullPath;
        collapseOnUpPath = null;
        RefreshSelectionVisuals();
    }

    void SelectRangeTo(DeskOrganizer.DesktopItem item, bool add)
    {
        var visible = SelectedItems();
        var targetIndex = visible.FindIndex(i => string.Equals(i.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase));
        if (targetIndex < 0) return;
        var anchorIndex = visible.FindIndex(i => string.Equals(i.FullPath, anchorPath, StringComparison.OrdinalIgnoreCase));
        if (anchorIndex < 0)
        {
            anchorIndex = targetIndex;
            anchorPath = item.FullPath;
        }
        var from = Math.Min(anchorIndex, targetIndex);
        var to = Math.Max(anchorIndex, targetIndex);
        if (!add) selectedPaths.Clear();
        for (var i = from; i <= to; i++) selectedPaths.Add(visible[i].FullPath);
        collapseOnUpPath = null;
        RefreshSelectionVisuals();
    }

    void CopySelectedPaths()
    {
        var paths = SelectedItems().Where(i => selectedPaths.Contains(i.FullPath)).Select(i => i.FullPath).ToList();
        if (paths.Count == 0) return;
        ClipboardHelper.TrySetText(string.Join(Environment.NewLine, paths));
    }

    void LaunchSelected()
    {
        var targets = SelectedItems().Where(i => selectedPaths.Contains(i.FullPath)).ToList();
        if (targets.Count == 1) { Launch(targets[0]); return; }
        foreach (var item in targets) Launch(item);
    }

    // ------------------------------------------------------------------ F2 原地重命名
    void BeginRenameSelected()
    {
        if (renameBox != null) return;
        var selected = SelectedItems().Where(i => selectedPaths.Contains(i.FullPath)).ToList();
        if (selected.Count != 1) return;
        BeginRename(selected[0]);
    }

    void BeginRename(DeskOrganizer.DesktopItem item)
    {
        if (renameBox != null || collapsed) return;
        if (item.FullPath.StartsWith("::") || !(File.Exists(item.FullPath) || Directory.Exists(item.FullPath)))
        {
            ActivityStore.Write("桌面整理", message: "该项目不支持重命名");
            GlassDialog.Show("此项目不支持重命名", "桌面整理");
            return;
        }
        if (!tileByPath.TryGetValue(item.FullPath, out var tile)) return;
        var label = FindVisualChildren<TextBlock>(tile).FirstOrDefault(t => Equals(t.Tag, "item-name"));
        if (label?.Parent is not Panel parent) return;
        SelectOnly(item);
        var display = DisplayName(item);
        var box = new TextBox
        {
            Text = display, FontSize = label.FontSize, Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(242, 24, 30, 46)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(116, 168, 255)), BorderThickness = new Thickness(1),
            CaretBrush = Brushes.White, SelectionBrush = new SolidColorBrush(Color.FromArgb(150, 80, 145, 255)),
            Padding = new Thickness(4, 1, 4, 1), MinHeight = 22, VerticalAlignment = VerticalAlignment.Center, Tag = "no-drag",
        };
        if (parent is Grid grid && grid.ColumnDefinitions.Count > 0)
        {
            Grid.SetColumn(box, 1);
            box.Margin = label.Margin;
            box.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else
        {
            box.Width = Math.Max(64, parent.ActualWidth > 0 ? parent.ActualWidth : CellW - 10);
            box.HorizontalAlignment = HorizontalAlignment.Center;
            box.TextAlignment = TextAlignment.Center;
        }
        renameBox = box; renameLabel = label; renameItem = item;
        label.Visibility = Visibility.Collapsed;
        parent.Children.Add(box);
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; CommitRename(true); }
            else if (e.Key == Key.Escape) { e.Handled = true; CommitRename(false); }
        };
        box.LostKeyboardFocus += (_, _) =>
        {
            if (renameBox != box) return;
            Dispatcher.BeginInvoke(new Action(() => { if (renameBox == box) CommitRename(true); }), DispatcherPriority.Input);
        };
        box.Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (renameBox != box) return;
            Activate();
            box.Focus();
            Keyboard.Focus(box);
            var ext = item.IsDirectory ? "" : IOPath.GetExtension(item.Name);
            if (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)) box.SelectAll();
            else if (!item.IsDirectory && ext.Length > 0 && display.Length > ext.Length) box.Select(0, display.Length - ext.Length);
            else box.SelectAll();
        }), DispatcherPriority.Input);
    }

    /// <summary>仅关闭内联编辑框并恢复原名称文本（不提交文件系统修改）。</summary>
    void CloseRenameEditor()
    {
        var box = renameBox;
        var label = renameLabel;
        renameBox = null; renameLabel = null; renameItem = null;
        if (box?.Parent is Panel parent) parent.Children.Remove(box);
        if (label != null) label.Visibility = Visibility.Visible;
    }

    void CommitRename(bool save)
    {
        var box = renameBox;
        var item = renameItem;
        if (box == null || item == null) return;
        var input = box.Text.Trim();
        CloseRenameEditor();
        if (!save) return;
        if (input.Length == 0)
        {
            GlassDialog.Show("名称不能为空", "桌面整理");
            return;
        }
        if (input.IndexOfAny(IOPath.GetInvalidFileNameChars()) >= 0)
        {
            GlassDialog.Show("名称不能包含下列字符：\\ / : * ? \" < > |", "桌面整理");
            return;
        }
        var ext = item.IsDirectory ? "" : IOPath.GetExtension(item.Name);
        var hiddenExt = !item.IsDirectory && (ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".url", StringComparison.OrdinalIgnoreCase));
        var targetName = input;
        if (hiddenExt)
        {
            // .lnk / .url 在整理盒里隐藏扩展名，输入 "foo.lnk" 或 "foo" 都得到 foo.lnk
            if (targetName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) targetName = targetName[..^ext.Length].TrimEnd();
            if (targetName.Length == 0)
            {
                GlassDialog.Show("名称不能为空", "桌面整理");
                return;
            }
            targetName += ext;
        }
        if (string.Equals(targetName, item.Name, StringComparison.Ordinal)) return;
        var dir = IOPath.GetDirectoryName(item.FullPath);
        if (string.IsNullOrEmpty(dir)) return;
        var target = IOPath.Combine(dir, targetName);
        if (!string.Equals(target, item.FullPath, StringComparison.OrdinalIgnoreCase) && (File.Exists(target) || Directory.Exists(target)))
        {
            GlassDialog.Show($"已存在名为「{targetName}」的项目", "桌面整理");
            return;
        }
        try
        {
            if (string.Equals(target, item.FullPath, StringComparison.Ordinal))
            {
                // 仅大小写变化：先移到临时名再改成目标名，避免被系统当成同名目标
                var temp = IOPath.Combine(dir, "__windock_rename_" + Guid.NewGuid().ToString("N"));
                if (item.IsDirectory) Directory.Move(item.FullPath, temp); else File.Move(item.FullPath, temp);
                try { if (item.IsDirectory) Directory.Move(temp, target); else File.Move(temp, target); }
                catch
                {
                    try { if (item.IsDirectory) Directory.Move(temp, item.FullPath); else File.Move(temp, item.FullPath); } catch { }
                    throw;
                }
            }
            else if (item.IsDirectory) Directory.Move(item.FullPath, target);
            else File.Move(item.FullPath, target);
            var orderChanged = false;
            foreach (var list in orders.Values)
                for (var i = 0; i < list.Count; i++)
                    if (string.Equals(list[i], item.FullPath, StringComparison.OrdinalIgnoreCase)) { list[i] = target; orderChanged = true; }
            if (orderChanged) SaveOrders();
            selectedPaths.Clear();
            selectedPaths.Add(target);
            anchorPath = target;
            ActivityStore.Write("桌面整理", message: $"已重命名：{item.Name} → {targetName}");
            Rescan();
        }
        catch (Exception ex)
        {
            ActivityStore.Write("重命名失败", message: $"{item.Name}: {ex.Message}", error: ex);
            GlassDialog.Show("重命名失败：" + ex.Message, "桌面整理");
            Rescan();
        }
    }

    void DeleteSelected()
    {
        var targets = SelectedItems().Where(i => selectedPaths.Contains(i.FullPath)
            && !i.FullPath.StartsWith("::") && (File.Exists(i.FullPath) || Directory.Exists(i.FullPath))).ToList();
        if (targets.Count == 0)
        {
            ActivityStore.Write("桌面整理", message: "选中的项目不支持移入回收站");
            return;
        }
        var message = targets.Count == 1
            ? $"确定将「{DisplayName(targets[0])}」移入回收站？"
            : $"确定将选中的 {targets.Count} 项移入回收站？";
        if (!GlassDialog.Confirm(message, "桌面整理", "移入回收站", danger: true)) return;
        try
        {
            MoveToRecycleBin(targets.Select(t => t.FullPath).ToList());
            selectedPaths.Clear();
            anchorPath = null;
            Rescan();
        }
        catch (Exception ex)
        {
            ActivityStore.Write("移入回收站失败", message: ex.Message, error: ex);
            GlassDialog.Show("移入回收站失败：" + ex.Message, "桌面整理");
        }
    }

    static void MoveToRecycleBin(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        // SHFileOperation 的 pFrom 以 \0 分隔多个路径，结尾再补一个 \0；一次操作在回收站里算同一步撤销。
        var from = string.Join("\0", paths) + "\0\0";
        var operation = new ShFileOpStruct
        {
            wFunc = 3 /*FO_DELETE*/,
            pFrom = from,
            fFlags = (ushort)(0x0040 /*FOF_ALLOWUNDO*/ | 0x0010 /*FOF_NOCONFIRMATION*/ | 0x0004 /*FOF_SILENT*/ | 0x0400 /*FOF_NOERRORUI*/),
        };
        var result = SHFileOperation(ref operation);
        if (result != 0) throw new IOException($"回收站操作失败（错误码 {result}）");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref ShFileOpStruct lpFileOp);

    static FrameworkElement? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T hit) return hit as FrameworkElement;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    /// <summary>视图按钮：图标 + 当前模式文字，点击弹出四档菜单。</summary>
    static StackPanel ViewButtonFace(string glyph, string label)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 10.5,
            Margin = new Thickness(4, 0, 0, 0),
            Foreground = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        return stack;
    }

    void UpdateViewButton()
    {
        if (viewButton?.Content is StackPanel stack)
        {
            var label = stack.Children.OfType<TextBlock>().LastOrDefault();
            if (label is not null) label.Text = listMode ? "列表" : ScaleNames[Math.Min(scaleIndex, ScaleNames.Length - 1)];
        }
        if (viewButton is not null)
            viewButton.ToolTip = (listMode ? "切换视图 · 当前列表" : $"切换视图 · 当前{ScaleNames[Math.Min(scaleIndex, ScaleNames.Length - 1)]}")
                + "\n在整理区域按住 Ctrl + 鼠标滚轮：缩放图标样式（各分类独立保存）";
    }

    static Dictionary<string, int> LoadTabViews()
    {
        try
        {
            if (!File.Exists(ViewsFile)) return new Dictionary<string, int>(StringComparer.Ordinal);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(ViewsFile));
            return loaded is null ? new Dictionary<string, int>(StringComparer.Ordinal) : new Dictionary<string, int>(loaded, StringComparer.Ordinal);
        }
        catch { return new Dictionary<string, int>(StringComparer.Ordinal); }
    }

    void SaveTabViews()
    {
        try
        {
            Directory.CreateDirectory(IOPath.GetDirectoryName(ViewsFile)!);
            File.WriteAllText(ViewsFile, JsonSerializer.Serialize(tabViews));
        }
        catch { /* 视图偏好保存失败不影响使用 */ }
    }

    void RememberCurrentTabView()
    {
        if (string.IsNullOrEmpty(activeTab)) return;
        tabViews[activeTab] = listMode ? -1 : Math.Clamp(scaleIndex, 0, Scales.Length - 1);
        SaveTabViews();
    }

    void ApplyTabView(string tab, bool adjustHeight)
    {
        // 每个分类标签独立记住自己的形态：列表或某一档图标大小；新分类默认中等图标。
        if (tabViews.TryGetValue(tab, out var saved))
        {
            if (saved < 0) { listMode = true; scaleIndex = 0; }
            else { listMode = false; scaleIndex = Math.Clamp(saved, 0, Scales.Length - 1); }
        }
        else { listMode = false; scaleIndex = 2; }
        UpdateViewButton();
        if (adjustHeight && !manualSize) ResizeForCurrentView();
    }

    void ResizeForCurrentView()
    {
        if (collapsed) return;
        var area = SystemParameters.WorkArea;
        var target = HeaderH + (listMode ? 8 * 44 : Math.Min(MaxRows, 3) * CellH) + Pad * 2;
        var minHeight = HeaderH + 2 * CellH + Pad * 2;
        expandedHeight = Math.Min(target, Math.Max(minHeight, area.Height - 60));
        Height = expandedHeight;
    }

    bool AutoFitTab => activeTab == "工作区" || activeTab == "便签";

    void QueueWorkspaceAutoFit()
    {
        if (manualSize || collapsed || !AutoFitTab) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitHeightToContent));
    }

    void FitHeightToContent()
    {
        if (manualSize || collapsed || !AutoFitTab || contentScroll is null) return;
        var extent = contentScroll.ExtentHeight;
        var viewport = contentScroll.ViewportHeight;
        if (extent <= 0 || viewport <= 0) return;
        var chrome = Height - viewport;
        var area = SystemParameters.WorkArea;
        var minHeight = Math.Min(HeaderH + 2 * CellH + Pad * 2, Math.Max(HeaderH + Pad, area.Height - 60));
        var maxHeight = Math.Max(minHeight, area.Height - 60);
        var target = Math.Clamp(Math.Ceiling(chrome + extent + 1), minHeight, maxHeight);
        if (Math.Abs(Height - target) < 1) return;
        Height = target;
        expandedHeight = target;
    }

    void ShowViewMenu()
    {
        var menu = new ContextMenu
        {
            PlacementTarget = viewButton,
            Placement = PlacementMode.Bottom,
            MinWidth = 140,
        };
        void Add(string label, int scale, bool list)
        {
            var item = new MenuItem
            {
                Header = label,
                IsChecked = list ? listMode : (!listMode && scaleIndex == scale),
            };
            item.Click += (_, _) => SetView(scale, list);
            menu.Items.Add(item);
        }
        for (var i = 0; i < Scales.Length; i++) Add(ScaleNames[i], i, false);
        Add("列表", 0, true);
        viewButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    void SetView(int scale, bool list)
    {
        scaleIndex = Math.Clamp(scale, 0, Scales.Length - 1);
        listMode = list;
        UpdateViewButton();
        if (!manualSize) ResizeForCurrentView();
        RememberCurrentTabView();
        BuildGrid();
    }

    void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || e.Delta == 0 || contentScroll is null) return;
        if (!IsDescendantOf(e.OriginalSource as DependencyObject, contentScroll)) return;
        ZoomView(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    void ZoomView(int direction)
    {
        // 样式顺序：列表 ↔ 极小 ↔ 小 ↔ 中等 ↔ 大 ↔ 超大
        if (listMode)
        {
            if (direction > 0) SetView(0, false);
            return;
        }
        var next = scaleIndex + direction;
        if (next < 0) SetView(0, true);
        else if (next < Scales.Length) SetView(next, false);
    }

    // ------------------------------------------------------------------ 排序与搜索

    void UpdateSortButton()
    {
        if (sortButton?.Content is StackPanel stack)
        {
            var label = stack.Children.OfType<TextBlock>().LastOrDefault();
            if (label is not null)
                label.Text = sortMode == SortMode.Custom ? "排序" : SortNames[(int)sortMode - 1] + (sortAsc ? " ↑" : " ↓");
        }
        if (sortButton is not null)
            sortButton.ToolTip = sortMode == SortMode.Custom
                ? "排序方式：自定义（可拖拽）；点菜单可切换按名称/类型/大小/修改日期"
                : $"排序方式：{SortNames[(int)sortMode - 1]}（{(sortAsc ? "升序" : "降序")}，再选一次可反转）";
    }

    void ShowSortMenu()
    {
        var menu = new ContextMenu
        {
            PlacementTarget = sortButton,
            Placement = PlacementMode.Bottom,
            MinWidth = 168,
        };
        AddSortOptions(menu);
        sortButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>空白处右键菜单：排序方式 + 批量选择操作 + 重新扫描。</summary>
    void ShowBackgroundMenu()
    {
        var menu = new ContextMenu();
        var sortRoot = new MenuItem { Header = "排序方式" };
        AddSortOptions(sortRoot);
        menu.Items.Add(sortRoot);
        if (selectedPaths.Count > 0)
        {
            if (selectedPaths.Count == 1) AddMenu(menu, "重命名（F2）", BeginRenameSelected);
            AddMenu(menu, $"复制选中路径（{selectedPaths.Count} 项）", CopySelectedPaths);
            AddMenu(menu, $"移入回收站（{selectedPaths.Count} 项）", DeleteSelected);
            AddMenu(menu, "取消选择", ClearSelection);
        }
        else
        {
            AddMenu(menu, "全选", SelectAllVisible);
        }
        AddMenu(menu, "重新扫描", Rescan);
        menu.IsOpen = true;
    }

    void AddSortOptions(ItemsControl container)
    {
        foreach (var (label, mode) in new[]
        {
            ("自定义（拖拽顺序）", SortMode.Custom),
            ("按名称", SortMode.Name),
            ("按类型", SortMode.Type),
            ("按大小", SortMode.Size),
            ("按修改日期", SortMode.Modified),
        })
        {
            var header = mode == sortMode && mode != SortMode.Custom
                ? $"{label}（{(sortAsc ? "升序" : "降序")}，再点一次反转）"
                : label;
            var item = new MenuItem { Header = header, IsChecked = sortMode == mode };
            item.Click += (_, _) =>
            {
                if (sortMode == mode && mode != SortMode.Custom)
                {
                    sortAsc = !sortAsc; // 已是当前方式：反转升降序
                }
                else
                {
                    sortMode = mode;
                    sortAsc = mode is SortMode.Size or SortMode.Modified ? false : true;
                }
                UpdateSortButton();
                SaveSortPrefs();
                BuildGrid();
            };
            container.Items.Add(item);
        }
    }

    Grid BuildSearchBox()
    {
        searchBox = new TextBox
        {
            Height = 26,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            SelectionBrush = new SolidColorBrush(Color.FromArgb(110, 90, 160, 255)),
            FontSize = 11.5,
        };
        // 深色玻璃上的圆角输入框：自绘模板（默认模板是亮色白底，与盒子风格不符）
        var template = new ControlTemplate(typeof(TextBox));
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "bd";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)));
        border.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        var host = new FrameworkElementFactory(typeof(ScrollViewer));
        host.Name = "PART_ContentHost";
        host.SetValue(FrameworkElement.MarginProperty, new Thickness(7, 0, 7, 0));
        host.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(host);
        template.VisualTree = border;
        var focusTrigger = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
        focusTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(150, 130, 180, 255))));
        template.Triggers.Add(focusTrigger);
        searchBox.Template = template;
        searchPlaceholder = new TextBlock
        {
            Text = "搜索名称或类型…",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        searchHost = new Grid { Width = 172, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        searchHost.Children.Add(searchBox);
        searchHost.Children.Add(searchPlaceholder);
        searchBox.TextChanged += (_, _) =>
        {
            searchPlaceholder.Visibility = searchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            searchQuery = searchBox.Text.Trim();
            BuildGrid();
        };
        return searchHost;
    }

    void ToggleSearch()
    {
        if (searchHost.Visibility == Visibility.Visible)
        {
            searchHost.Visibility = Visibility.Collapsed;
            searchBox.Text = "";
            searchQuery = "";
            BuildGrid();
        }
        else
        {
            searchHost.Visibility = Visibility.Visible;
            searchBox.Visibility = Visibility.Visible;
            searchBox.Focus();
        }
    }

    void Rescan()
    {
        try { items = DeskOrganizer.Scan(); }
        catch (Exception ex) { ActivityStore.Write("桌面扫描失败", message: ex.Message); }
        fsCache.Clear(); // 桌面内容可能已变化，大小/时间缓存作废
        var beforeTab = activeTab;
        BuildTabs();
        if (!string.Equals(beforeTab, activeTab, StringComparison.Ordinal))
            ApplyTabView(activeTab, adjustHeight: true);
        BuildGrid();
    }

    Button GhostButton(string glyph, string tip, Action click)
    {
        var text = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var button = new Button
        {
            Content = text,
            Width = 30,
            Height = 26,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ToolTip = tip,
            Cursor = Cursors.Hand,
            Focusable = false,
            Margin = new Thickness(2, 0, 2, 0),
        };
        var template = new ControlTemplate(typeof(Button));
        var face = new FrameworkElementFactory(typeof(Border));
        face.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        face.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        face.AppendChild(presenter);
        template.VisualTree = face;
        button.Template = template;
        button.Click += (_, _) => click();
        button.MouseEnter += (_, _) => button.Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        button.MouseLeave += (_, _) => button.Background = Brushes.Transparent;
        return button;
    }

    void ToggleLock()
    {
        locked = !locked;
        ResetDrag();
        if (lockGlyph is not null)
        {
            lockGlyph.Text = locked ? "\uE841" : "\uE840";
            lockGlyph.Foreground = locked ? new SolidColorBrush(Color.FromRgb(126, 190, 255)) : new SolidColorBrush(Color.FromArgb(215, 255, 255, 255));
            lockGlyph.Opacity = locked ? 1 : .85;
        }
        if (lockButton is not null)
            lockButton.ToolTip = locked ? "已锁定位置 · 点击解锁（解锁后可移动盒子和拖动图标）" : "锁定整理盒子位置（锁定后不能移动盒子或拖动图标）";
        if (titleRowHost is not null) titleRowHost.Cursor = locked ? Cursors.Arrow : Cursors.SizeAll;
    }

    static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T matched) yield return matched;
            foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }

    void ToggleCollapse()
    {
        if (collapsed) ExpandBox(); else CollapseBox();
    }

    void CollapseBox()
    {
        if (collapsed) return;
        expandedHeight = Math.Max(Height, HeaderH + 2 * CellH + Pad * 2);
        collapsed = true;
        ApplyCollapseState();
        SaveBounds();
    }

    void ExpandBox()
    {
        if (!collapsed) return;
        collapsed = false;
        ApplyCollapseState();
        SaveBounds();
    }

    double CollapsedHeightForCurrentHeader()
    {
        if (titleRowHost is { ActualHeight: > 0 } row)
            return Math.Ceiling(row.ActualHeight + row.Margin.Top + row.Margin.Bottom + 2);
        return FallbackCollapsedHeight;
    }

    void ApplyCollapseState()
    {
        // 折叠时彻底隐藏内容区、缩放手柄和搜索/视图/排序等控件，只保留分类标签 + 锁定/展开/收起；
        // 高度按标题栏实际高度精确收缩，不残留内容细条。
        if (contentScroll is not null) contentScroll.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (resizeGripHost is not null) resizeGripHost.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (searchHost is not null)
        {
            if (collapsed)
            {
                searchVisibleBeforeCollapse = searchHost.Visibility == Visibility.Visible;
                searchHost.Visibility = Visibility.Collapsed;
            }
            else searchHost.Visibility = searchVisibleBeforeCollapse ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var element in hideWhenCollapsed)
            element.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        if (collapseIcon is not null) collapseIcon.Data = Geometry.Parse(collapsed ? ExpandIconPath : CollapseIconPath);
        if (collapseButton is not null) collapseButton.ToolTip = collapsed ? "展开整理盒子（双击标题栏也可切换）" : "折叠为标题栏（双击标题栏也可切换）";
        Height = collapsed ? CollapsedHeightForCurrentHeader() : expandedHeight;
        RefreshSelectionVisuals();
    }


    void BuildTabs()
    {
        tabsPanel.Children.Clear();
        // 工作区始终显示（放在便签右边）；其余只展示非空分类；标签不带数字
        var categories = DeskOrganizer.AllCategories.Select(DeskOrganizer.CategoryName)
            .Where(name => items.Any(i => DeskOrganizer.CategoryName(i.Cat) == name)).ToList();
        categories.Add("便签");
        categories.Add("工作区");
        if (activeTab == "全部" || !categories.Contains(activeTab))
            activeTab = categories.Contains("工作区") ? "工作区" : categories[0];
        foreach (var tab in categories)
        {
            var selected = tab == activeTab;
            // 扁平标签：无背景无阴影，选中项下方一条线
            var label = new TextBlock
            {
                Text = tab,
                FontSize = 12.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = selected ? Brushes.White : new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var underline = new Border
            {
                Height = 2,
                CornerRadius = new CornerRadius(1),
                Background = selected ? Brushes.White : Brushes.Transparent,
                Margin = new Thickness(4, 4, 4, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var content = new StackPanel { Children = { label, underline } };
            var tabButton = new Button
            {
                Content = content,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(26, 6, 26, 6),
                Margin = new Thickness(0, 0, 42, 0),
                Cursor = Cursors.Hand,
                Focusable = false,
            };
            var template = new ControlTemplate(typeof(Button));
            var face = new FrameworkElementFactory(typeof(Border));
            face.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            face.AppendChild(presenter);
            template.VisualTree = face;
            tabButton.Template = template;
            tabButton.Click += (_, _) =>
            {
                activeTab = tab;
                if (collapsed) ExpandBox(); // 折叠条上点分类标签：直接展开并切到该分类
                ApplyTabView(tab, adjustHeight: false);
                BuildTabs();
                BuildGrid();
            };
            tabsPanel.Children.Add(tabButton);
        }
    }

    void BuildGrid()
    {
        CloseRenameEditor();
        ResetDrag();
        hoverPath = null;
        tileByPath.Clear();
        ClearWindowThumbnails();
        iconGrid.Children.Clear();
        listPanel.Children.Clear();
        iconGrid.Visibility = listMode ? Visibility.Collapsed : Visibility.Visible;
        listPanel.Visibility = listMode ? Visibility.Visible : Visibility.Collapsed;
        if (marqueeBox is not null) marqueeBox.Visibility = Visibility.Collapsed;
        marqueeActive = false;
        marqueeBase = null;
        if (activeTab == "便签")
        {
            selectedPaths.Clear();
            anchorPath = null;
            iconGrid.Visibility = Visibility.Visible;
            listPanel.Visibility = Visibility.Collapsed;
            BuildNotesGrid();
            return;
        }
        var visible = SelectedItems();
        var visiblePaths = new HashSet<string>(visible.Select(i => i.FullPath), StringComparer.OrdinalIgnoreCase);
        selectedPaths.RemoveWhere(path => !visiblePaths.Contains(path));
        if (anchorPath is not null && !visiblePaths.Contains(anchorPath)) anchorPath = null;
        if (visible.Count == 0)
        {
            ActiveGrid.Children.Add(new TextBlock
            {
                Text = searchQuery.Length > 0 ? $"没有找到“{searchQuery}”相关的项目" : activeTab == "工作区" ? "工作区为空 · 把文件或文件夹拖到这里" : "这里还没有内容",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
                Margin = new Thickness(18, 26, 0, 0),
            });
            RefreshSelectionVisuals();
            QueueWorkspaceAutoFit();
            return;
        }
        foreach (var item in visible)
        {
            var element = listMode ? BuildListRow(item) : BuildIconCell(item);
            ActiveGrid.Children.Add(element);
            if (element is Border tile && tile.Tag is string path) tileByPath[path] = tile;
        }
        RefreshSelectionVisuals();
        EnsureMinimizedSnapshots();
        QueueWorkspaceAutoFit();
    }

    void OnClipboardNotesChanged()
    {
        if (activeTab != "便签") return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (activeTab == "便签") BuildGrid();
        }));
    }

    void BuildNotesGrid()
    {
        var list = ClipboardNotes.Items;
        if (list.Count == 0)
        {
            iconGrid.Children.Add(new TextBlock
            {
                Text = "便签为空 · 复制文字或图片后会自动出现在这里（保留 24 小时）",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
                Margin = new Thickness(18, 26, 0, 0),
            });
            QueueWorkspaceAutoFit();
            return;
        }
        foreach (var note in list) iconGrid.Children.Add(BuildNoteCard(note));
        QueueWorkspaceAutoFit();
    }

    Border BuildNoteCard(ClipboardNote note)
    {
        var card = new Border
        {
            Tag = note,
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(84, 16, 22, 34)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = "点击复制到剪贴板并重新计时 24 小时\n右键删除",
        };
        var layout = new Grid();
        var content = new StackPanel();
        double cardWidth;
        if (note.Kind == "image")
        {
            var bitmap = ClipboardNotes.LoadBitmap(note);
            if (bitmap is not null)
            {
                const double maxWidth = 300;
                const double maxHeight = 220;
                var scale = Math.Min(1d, Math.Min(maxWidth / bitmap.Width, maxHeight / bitmap.Height));
                var displayWidth = Math.Max(60, bitmap.Width * scale);
                var displayHeight = Math.Max(40, bitmap.Height * scale);
                var preview = new Image
                {
                    Source = bitmap,
                    Width = displayWidth,
                    Height = displayHeight,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(10, 10, 10, 4),
                };
                RenderOptions.SetBitmapScalingMode(preview, BitmapScalingMode.HighQuality);
                content.Children.Add(preview);
                cardWidth = Math.Max(120, displayWidth + 20);
            }
            else
            {
                content.Children.Add(new TextBlock
                {
                    Text = "图片已失效",
                    Foreground = new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)),
                    Margin = new Thickness(12, 12, 12, 4),
                });
                cardWidth = 120;
            }
        }
        else
        {
            var text = note.Text.Length > 300 ? note.Text[..300] + "…" : note.Text;
            var block = new TextBlock
            {
                Text = text,
                FontSize = 12,
                LineHeight = 17,
                Foreground = new SolidColorBrush(Color.FromArgb(240, 255, 255, 255)),
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 270,
            };
            block.Measure(new Size(270, double.PositiveInfinity));
            var textWidth = Math.Clamp(Math.Ceiling(block.DesiredSize.Width), 60, 270);
            block.Width = textWidth;
            block.Margin = new Thickness(12, 10, 12, 4);
            content.Children.Add(block);
            cardWidth = textWidth + 26;
        }
        var localTime = DateTimeOffset.FromUnixTimeSeconds(note.Time).ToLocalTime().ToString("HH:mm");
        content.Children.Add(new TextBlock
        {
            Text = $"{(note.Kind == "image" ? "图片" : "文字")} · {localTime} 复制",
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
            Margin = new Thickness(12, 0, 12, 8),
        });
        layout.Children.Add(content);
        var deleteButton = new Button
        {
            Content = "✕",
            Width = 22,
            Height = 22,
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)),
            Background = new SolidColorBrush(Color.FromArgb(150, 18, 22, 32)),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 6, 0),
            Opacity = 0,
            Cursor = Cursors.Hand,
            Focusable = false,
            ToolTip = "删除这条便签",
        };
        deleteButton.Tag = "note-delete";
        layout.Children.Add(deleteButton);
        content.Measure(new Size(Math.Max(0, cardWidth - 2), double.PositiveInfinity));
        card.Width = cardWidth;
        card.Height = Math.Ceiling(content.DesiredSize.Height) + 2;
        card.Child = layout;
        card.MouseEnter += (_, _) =>
        {
            card.Background = new SolidColorBrush(Color.FromArgb(120, 24, 34, 52));
            card.BorderBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255));
            deleteButton.Opacity = 1;
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = new SolidColorBrush(Color.FromArgb(84, 16, 22, 34));
            card.BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255));
            deleteButton.Opacity = 0;
        };
        var menu = new ContextMenu();
        var delete = new MenuItem { Header = "删除这条便签" };
        delete.Click += (_, _) => ClipboardNotes.Remove(note);
        menu.Items.Add(delete);
        card.ContextMenu = menu;
        return card;
    }

    List<DeskOrganizer.DesktopItem> SelectedItems()
    {
        // 搜索时在全部整理内容里找（不受当前分类标签限制），否则只看当前标签
        IEnumerable<DeskOrganizer.DesktopItem> selected = searchQuery.Length > 0
            ? items
            : items.Where(i => activeTab == "全部" || DeskOrganizer.CategoryName(i.Cat) == activeTab);
        if (searchQuery.Length > 0)
            selected = selected.Where(i =>
                DisplayName(i).Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ||
                TypeText(i).Contains(searchQuery, StringComparison.OrdinalIgnoreCase));
        var list = selected.ToList();
        switch (sortMode)
        {
            case SortMode.Name:
                list = list.OrderBy(i => DisplayName(i), StringComparer.OrdinalIgnoreCase).ToList();
                break;
            case SortMode.Type:
                list = list
                    .OrderBy(i => i.Cat)
                    .ThenBy(i => IOPath.GetExtension(i.Name), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(i => DisplayName(i), StringComparer.OrdinalIgnoreCase)
                    .ToList();
                break;
            case SortMode.Size:
                list = list
                    .OrderBy(i => EntryOf(i).Size)
                    .ThenBy(i => DisplayName(i), StringComparer.OrdinalIgnoreCase)
                    .ToList();
                break;
            case SortMode.Modified:
                list = list
                    .OrderBy(i => EntryOf(i).Modified)
                    .ThenBy(i => DisplayName(i), StringComparer.OrdinalIgnoreCase)
                    .ToList();
                break;
            default:
            {
                var workspace = activeTab == "工作区";
                if (!orders.TryGetValue(activeTab, out var order) || order.Count == 0)
                {
                    var byName = list.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase);
                    return workspace
                        ? byName.OrderBy(i => DeskOrganizer.IsWindowPath(i.FullPath) ? 0 : 1).ToList()
                        : byName.ToList();
                }
                // 用户拖出来的顺序优先；工作区里新打开的窗口排在最前，新拖入/解压的文件排末尾。
                var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < order.Count; i++) rank[order[i]] = i;
                if (workspace)
                {
                    var ranked = list.Where(i => rank.ContainsKey(i.FullPath)).OrderBy(i => rank[i.FullPath]).ToList();
                    var newWindows = list.Where(i => !rank.ContainsKey(i.FullPath) && DeskOrganizer.IsWindowPath(i.FullPath))
                        .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase);
                    var newFiles = list.Where(i => !rank.ContainsKey(i.FullPath) && !DeskOrganizer.IsWindowPath(i.FullPath))
                        .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase);
                    return newWindows.Concat(ranked).Concat(newFiles).ToList();
                }
                return list
                    .OrderBy(i => rank.TryGetValue(i.FullPath, out var index) ? index : int.MaxValue)
                    .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
        if (!sortAsc) list.Reverse();
        return list;
    }

    /// <summary>文件大小 / 修改时间（带实例级缓存）。虚拟系统项（此电脑/回收站）返回 0/MinValue。</summary>
    (long Size, DateTime Modified) EntryOf(DeskOrganizer.DesktopItem item)
    {
        if (fsCache.TryGetValue(item.FullPath, out var cached)) return cached;
        long size = 0;
        var modified = DateTime.MinValue;
        try
        {
            if (!item.FullPath.StartsWith("::") && !DeskOrganizer.IsWindowPath(item.FullPath))
            {
                if (item.IsDirectory)
                {
                    var dir = new DirectoryInfo(item.FullPath);
                    size = DirSize(dir, 0);
                    modified = dir.LastWriteTime;
                }
                else
                {
                    var file = new FileInfo(item.FullPath);
                    size = file.Length;
                    modified = file.LastWriteTime;
                }
            }
        }
        catch { }
        cached = (size, modified);
        fsCache[item.FullPath] = cached;
        return cached;
    }

    static long DirSize(DirectoryInfo dir, int depth)
    {
        if (depth > 6) return 0;
        long total = 0;
        try { foreach (var file in dir.EnumerateFiles()) total += file.Length; } catch { }
        try { foreach (var sub in dir.EnumerateDirectories()) total += DirSize(sub, depth + 1); } catch { }
        return total;
    }

    static (SortMode Mode, bool Asc) LoadSortPrefs()
    {
        try
        {
            if (File.Exists(SortFile))
            {
                var value = JsonSerializer.Deserialize<int[]>(File.ReadAllText(SortFile));
                if (value is [var mode, var asc] && mode is >= 0 and <= 4)
                    return ((SortMode)mode, asc != 0);
            }
        }
        catch { }
        return (SortMode.Custom, true);
    }

    void SaveSortPrefs()
    {
        try
        {
            Directory.CreateDirectory(IOPath.GetDirectoryName(SortFile)!);
            File.WriteAllText(SortFile, JsonSerializer.Serialize(new[] { (int)sortMode, sortAsc ? 1 : 0 }));
        }
        catch { /* 排序偏好保存失败不影响使用 */ }
    }

    static Dictionary<string, List<string>> LoadOrders()
    {
        try
        {
            if (!File.Exists(OrderFile)) return new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(OrderFile));
            return loaded is null
                ? new Dictionary<string, List<string>>(StringComparer.Ordinal)
                : new Dictionary<string, List<string>>(loaded, StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }
    }

    void SaveOrders()
    {
        try
        {
            Directory.CreateDirectory(IOPath.GetDirectoryName(OrderFile)!);
            File.WriteAllText(OrderFile, JsonSerializer.Serialize(orders));
        }
        catch { /* 顺序保存失败不影响拖拽 */ }
    }

    void OnWorkspaceDragOver(object sender, DragEventArgs e)
    {
        e.Effects = activeTab == "工作区" && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void OnWorkspaceDrop(object sender, DragEventArgs e)
    {
        if (activeTab != "工作区") return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            DeskOrganizer.ImportIntoWorkspace(paths);
            selectedPaths.Clear();
            anchorPath = null;
            Rescan();
            ActivityStore.Write("桌面整理", message: $"已加入工作区：{paths.Length} 项");
        }
        e.Handled = true;
    }

    async void LoadIconAsync(Image image, DeskOrganizer.DesktopItem item, int pixelSize)
    {
        image.Source = ShellIcons.ForExtension(item.IsDirectory ? "folder" : IOPath.GetExtension(item.FullPath));
        try
        {
            ImageSource? source = null;
            if (DeskOrganizer.IsWindowPath(item.FullPath))
            {
                if (!string.IsNullOrWhiteSpace(item.Target)) source = await ShellIcons.LoadAsync(item.Target);
                if (source != null) image.Source = source;
                return;
            }
            if (pixelSize > 32 && ShellThumb.CanThumbnail(item.FullPath) && !item.IsDirectory)
                source = await Task.Run(() => ShellThumb.Get(item.FullPath, pixelSize));
            source ??= await ShellIcons.LoadAsync(item.FullPath);
            if (source != null) image.Source = source;
        }
        catch { }
    }

    FrameworkElement BuildWindowCard(DeskOrganizer.DesktopItem item)
    {
        var scale = Scales[Math.Min(scaleIndex, Scales.Length - 1)];
        var cardWidth = Math.Max(124, 188 * scale);
        var previewHeight = Math.Max(78, 116 * scale);
        var snapshot = new Image
        {
            Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed,
        };
        RenderOptions.SetBitmapScalingMode(snapshot, BitmapScalingMode.LowQuality);
        var previewHost = new Grid
        {
            Width = cardWidth,
            Height = previewHeight,
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromArgb(100, 0, 0, 0)),
        };
        previewHost.Children.Add(snapshot);
        var title = new TextBlock
        {
            Text = DisplayName(item),
            FontSize = 10.5 * scale,
            Foreground = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(8, 5, 8, 6),
            ToolTip = item.Name,
        };
        var card = new Border
        {
            Width = cardWidth,
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(8),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(4, 4, 4, 4),
            Cursor = Cursors.Hand,
            Child = new StackPanel { Children = { previewHost, title } },
        };
        WireTile(card, card, item);
        card.MouseEnter += (_, _) => SetTileHover(card, item, true);
        card.MouseLeave += (_, _) => SetTileHover(card, item, false);
        var sourceHandle = DeskOrganizer.WindowHandleOf(item.FullPath);
        windowPreviewHosts.Add((previewHost, sourceHandle));
        windowPreviewSlots[sourceHandle] = snapshot;
        ApplyCachedSnapshot(snapshot, sourceHandle);
        return card;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ThumbRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct DwmThumbnailProperties
    {
        public int dwFlags;
        public ThumbRect rcDestination;
        public ThumbRect rcSource;
        public byte opacity;
        public int fVisible;
        public int fSourceClientAreaOnly;
    }
    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr hwndDestination, IntPtr hwndSource, out IntPtr thumbnailId);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumbnailId, ref DwmThumbnailProperties properties);
    [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumbnailId);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out ThumbRect rect);

    void ClearWindowThumbnails()
    {
        foreach (var thumb in dwmThumbnails.Values)
        {
            try { DwmUnregisterThumbnail(thumb); } catch { }
        }
        dwmThumbnails.Clear();
        windowPreviewHosts.Clear();
        windowPreviewSlots.Clear();
    }

    void UpdateWindowThumbnails()
    {
        if (windowPreviewHosts.Count == 0) return;
        var boxHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (boxHwnd == IntPtr.Zero) return;
        var origin = PointToScreen(new Point(0, 0));
        var dpi = VisualTreeHelper.GetDpi(this);
        double viewLeft = 0, viewTop = 0, viewRight = 0, viewBottom = 0;
        if (contentScroll is not null)
        {
            var viewOrigin = contentScroll.PointToScreen(new Point(0, 0));
            viewLeft = viewOrigin.X - origin.X;
            viewTop = viewOrigin.Y - origin.Y;
            viewRight = viewLeft + contentScroll.ActualWidth * dpi.DpiScaleX;
            viewBottom = viewTop + contentScroll.ActualHeight * dpi.DpiScaleY;
        }
        foreach (var (host, source) in windowPreviewHosts)
        {
            if (source == IntPtr.Zero || !IsWindow(source) || !host.IsVisible || host.ActualWidth < 1 || host.ActualHeight < 1) continue;
            if (IsIconic(source))
            {
                // 最小化窗口没有 DWM 缩略画面，改用 PrintWindow 截取的真实画面
                HideThumbnail(source);
                if (!windowSnapshots.ContainsKey(source) && pendingSnapshotCaptures.Add(source))
                    _ = CaptureMinimizedSnapshotAsync(source);
                continue;
            }
            var topLeft = host.PointToScreen(new Point(0, 0));
            var x = (int)Math.Round(topLeft.X - origin.X) + 1;
            var y = (int)Math.Round(topLeft.Y - origin.Y) + 1;
            var w = (int)Math.Round(host.ActualWidth * dpi.DpiScaleX) - 2;
            var h = (int)Math.Round(host.ActualHeight * dpi.DpiScaleY) - 2;
            if (w <= 0 || h <= 0) continue;
            if (!dwmThumbnails.TryGetValue(source, out var thumb))
            {
                if (DwmRegisterThumbnail(boxHwnd, source, out thumb) != 0) continue;
                dwmThumbnails[source] = thumb;
            }
            // 卡片只露出一部分时，把缩略图裁剪到可见区域而不是整张隐藏，这样滚动中的卡片也能看到真实内容
            int left = x, top = y, right = x + w, bottom = y + h;
            if (contentScroll is not null && viewRight > viewLeft && viewBottom > viewTop)
            {
                left = Math.Max(left, (int)Math.Ceiling(viewLeft));
                top = Math.Max(top, (int)Math.Ceiling(viewTop));
                right = Math.Min(right, (int)Math.Floor(viewRight));
                bottom = Math.Min(bottom, (int)Math.Floor(viewBottom));
            }
            if (right <= left || bottom <= top) { HideThumbnail(source); continue; }
            var flags = 0x1 | 0x4 | 0x8;
            var rcSource = new ThumbRect();
            if (left != x || top != y || right != x + w || bottom != y + h)
            {
                if (!GetWindowRect(source, out var windowRect) || windowRect.Right <= windowRect.Left || windowRect.Bottom <= windowRect.Top)
                {
                    HideThumbnail(source);
                    continue;
                }
                int sourceWidth = windowRect.Right - windowRect.Left, sourceHeight = windowRect.Bottom - windowRect.Top;
                flags |= 0x2;
                rcSource = new ThumbRect
                {
                    Left = (int)Math.Round((left - x) * (double)sourceWidth / w),
                    Top = (int)Math.Round((top - y) * (double)sourceHeight / h),
                    Right = (int)Math.Round((right - x) * (double)sourceWidth / w),
                    Bottom = (int)Math.Round((bottom - y) * (double)sourceHeight / h),
                };
            }
            var properties = new DwmThumbnailProperties
            {
                dwFlags = flags,
                rcDestination = new ThumbRect { Left = left, Top = top, Right = right, Bottom = bottom },
                rcSource = rcSource,
                opacity = 255,
                fVisible = 1,
                fSourceClientAreaOnly = 0,
            };
            try { DwmUpdateThumbnailProperties(thumb, ref properties); } catch { }
        }
    }

    void HideThumbnail(IntPtr source)
    {
        if (!dwmThumbnails.TryGetValue(source, out var thumb)) return;
        var properties = new DwmThumbnailProperties { dwFlags = 0x8, fVisible = 0 };
        try { DwmUpdateThumbnailProperties(thumb, ref properties); } catch { }
    }

    void ApplyCachedSnapshot(Image snapshot, IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !windowSnapshots.TryGetValue(hwnd, out var cached)) return;
        snapshot.Source = cached;
        snapshot.Visibility = Visibility.Visible;
    }

    void EnsureMinimizedSnapshots()
    {
        foreach (var (hwnd, snapshot) in windowPreviewSlots)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsIconic(hwnd)) continue;
            if (windowSnapshots.ContainsKey(hwnd))
            {
                ApplyCachedSnapshot(snapshot, hwnd);
                continue;
            }
            if (!pendingSnapshotCaptures.Add(hwnd)) continue;
            _ = CaptureMinimizedSnapshotAsync(hwnd);
        }
    }

    // 最小化窗口的 DWM 缩略图拿不到画面，这里在 cloak 保护下临时恢复一次窗口给 PrintWindow 截真图，
    // 随后立刻最小化回原位，用户看不到窗口被还原。
    async Task CaptureMinimizedSnapshotAsync(IntPtr hwnd)
    {
        try
        {
            if (!IsWindow(hwnd) || !IsIconic(hwnd)) return;
            var placement = new WindowPlacement { length = Marshal.SizeOf<WindowPlacement>() };
            if (!GetWindowPlacement(hwnd, ref placement)) return;
            var cloaked = 1;
            DwmSetWindowAttribute(hwnd, 13, ref cloaked, sizeof(int));
            ShowWindow(hwnd, 4);
            await Task.Delay(320);
            var bitmap = CaptureWindowBitmap(hwnd, 480, 300);
            ShowWindow(hwnd, 6);
            cloaked = 0;
            DwmSetWindowAttribute(hwnd, 13, ref cloaked, sizeof(int));
            SetWindowPlacement(hwnd, ref placement);
            if (bitmap is null || !IsLoaded) return;
            windowSnapshots[hwnd] = bitmap;
            foreach (var (handle, snapshot) in windowPreviewSlots)
            {
                if (handle == hwnd) ApplyCachedSnapshot(snapshot, hwnd);
            }
        }
        catch { }
        finally { pendingSnapshotCaptures.Remove(hwnd); }
    }

    static BitmapSource? CaptureWindowBitmap(IntPtr hwnd, int width, int height)
    {
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;
        var memDc = CreateCompatibleDC(screenDc);
        if (memDc == IntPtr.Zero) { ReleaseDC(IntPtr.Zero, screenDc); return null; }
        var info = new BitmapInfo
        {
            bmiHeader = new BitmapInfoHeader
            {
                biSize = Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
            },
        };
        var dib = CreateDIBSection(memDc, ref info, 0, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || bits == IntPtr.Zero) { DeleteDC(memDc); ReleaseDC(IntPtr.Zero, screenDc); return null; }
        var previous = SelectObject(memDc, dib);
        BitmapSource? result = null;
        try
        {
            if (PrintWindow(hwnd, memDc, 2))
            {
                var pixels = new byte[width * height * 4];
                Marshal.Copy(bits, pixels, 0, pixels.Length);
                var lit = 0;
                var total = 0;
                for (var i = 0; i + 3 < pixels.Length; i += 4 * 37)
                {
                    total++;
                    if (pixels[i] + pixels[i + 1] + pixels[i + 2] > 24) lit++;
                }
                if (lit > total / 50)
                {
                    var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
                    source.Freeze();
                    result = source;
                }
            }
        }
        catch { result = null; }
        finally
        {
            SelectObject(memDc, previous);
            DeleteObject(dib);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)] struct WinPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct WindowPlacement
    {
        public int length, flags, showCmd;
        public WinPoint minPosition, maxPosition;
        public ThumbRect normalPosition;
    }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfoHeader
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfo
    {
        public BitmapInfoHeader bmiHeader;
        public int bmiColors;
    }
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")] static extern bool SetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);

    FrameworkElement BuildIconCell(DeskOrganizer.DesktopItem item)
    {
        if (DeskOrganizer.IsWindowPath(item.FullPath)) return BuildWindowCard(item);
        var cell = new StackPanel
        {
            Width = CellW - 10,
            Height = CellH - 8,
            Margin = new Thickness(5, 4, 5, 4),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
        };
        var image = new Image
        {
            Width = IconSize,
            Height = IconSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 5),
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        LoadIconAsync(image, item, 128);
        cell.Children.Add(image);
        cell.Children.Add(new TextBlock
        {
            Tag = "item-name",
            Text = DisplayName(item),
            FontSize = 10.5 * Scales[Math.Min(scaleIndex, Scales.Length - 1)],
            Foreground = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 28,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var hover = new Border
        {
            CornerRadius = new CornerRadius(7),
            Background = Brushes.Transparent,
            ToolTip = "单击打开 · 右键菜单 · 拖出可直接使用",
            Child = cell,
        };
        WireTile(hover, cell, item);
        hover.MouseEnter += (_, _) => SetTileHover(hover, item, true);
        hover.MouseLeave += (_, _) => SetTileHover(hover, item, false);
        return hover;
    }

    FrameworkElement BuildListRow(DeskOrganizer.DesktopItem item)
    {
        var row = new Grid { Height = 42, Margin = new Thickness(8, 0, 12, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var image = new Image { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        LoadIconAsync(image, item, 32);
        row.Children.Add(image);

        var name = new TextBlock
        {
            Tag = "item-name",
            Text = DisplayName(item),
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(8, 0, 12, 0),
        };
        Grid.SetColumn(name, 1);
        row.Children.Add(name);

        var meta = new TextBlock
        {
            Text = TypeText(item),
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(meta, 2);
        row.Children.Add(meta);

        var tile = new Border
        {
            Height = 42,
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Margin = new Thickness(2, 1, 2, 1),
            Child = row,
        };
        WireTile(tile, tile, item);
        tile.MouseEnter += (_, _) => SetTileHover(tile, item, true);
        tile.MouseLeave += (_, _) => SetTileHover(tile, item, false);
        return tile;
    }

    /// <summary>图标与列表行共用：双击启动、Ctrl/Shift 多选、右键系统菜单、按下后盒内拖动重排 / 拖出盒子直接使用。</summary>
    void WireTile(Border tile, FrameworkElement hit, DeskOrganizer.DesktopItem item)
    {
        tile.Tag = item.FullPath;
        hit.MouseDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (e.ClickCount == 2)
            {
                CancelClickAction();
                SelectOnly(item);
                LaunchOnce(item);
                e.Handled = true;
                ResetDrag();
                return;
            }
            var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            collapseOnUpPath = null;
            if (shift)
            {
                SelectRangeTo(item, add: ctrl);
            }
            else if (ctrl)
            {
                ToggleSelection(item);
            }
            else
            {
                if (!selectedPaths.Contains(item.FullPath))
                {
                    SelectOnly(item);
                }
                else if (selectedPaths.Count > 1)
                {
                    // 在多选状态中普通点击某一项：先保留整组便于拖出，若松手前没有拖动则收敛为单选。
                    collapseOnUpPath = item.FullPath;
                }
                anchorPath = item.FullPath;
            }
            RefreshSelectionVisuals();
            if (!selectedPaths.Contains(item.FullPath)) return;
            // 记录拖拽候选：盒内移动=重排（自动切回自定义顺序）；移出盒子=系统文件拖拽（多选时整组拖出）
            dragItem = item;
            dragStart = e.GetPosition(ActiveGrid);
            dragTile = tile;
            dragCandidate = true;
            dragging = false;
            // 立即捕获鼠标：快速把图标拖出盒子时，窗口外的移动事件只有捕获后才收得到
            try { CaptureMouse(); } catch { }
        };
        hit.MouseRightButtonUp += (_, e) =>
        {
            // 右键未选中项：先单选它；右键已选中项：保留整组选中，弹出多选菜单。
            if (!selectedPaths.Contains(item.FullPath))
            {
                SelectOnly(item);
                RefreshSelectionVisuals();
            }
            ShowItemMenu(item, hit, e);
            e.Handled = true;
        };
    }

    void ShowItemMenu(DeskOrganizer.DesktopItem item, FrameworkElement source, MouseButtonEventArgs e)
    {
        if (DeskOrganizer.IsWindowPath(item.FullPath))
        {
            var windowMenu = new ContextMenu();
            AddMenu(windowMenu, "切换到窗口", () => Launch(item));
            windowMenu.IsOpen = true;
            return;
        }
        if (DeskOrganizer.IsZipArchive(item.FullPath))
        {
            var zipMenu = new ContextMenu();
            AddMenu(zipMenu, "解压到同名文件夹", () =>
            {
                var (ok, result) = DeskOrganizer.ExtractZipToFolder(item.FullPath);
                if (ok)
                {
                    selectedPaths.Clear();
                    selectedPaths.Add(result);
                    anchorPath = result;
                    Rescan();
                }
                else
                {
                    GlassDialog.Show("解压失败：" + result, "桌面整理");
                }
            });
            AddMenu(zipMenu, "打开（Enter）", () => Launch(item));
            AddMenu(zipMenu, "打开所在位置", () => Reveal(item));
            AddMenu(zipMenu, "复制路径（Ctrl+C）", CopySelectedPaths);
            AddMenu(zipMenu, "移入回收站（Delete）", DeleteSelected);
            AddMenu(zipMenu, "重新扫描（F5）", Rescan);
            zipMenu.IsOpen = true;
            return;
        }
        var selected = SelectedItems().Where(i => selectedPaths.Contains(i.FullPath)).ToList();
        if (selected.Count > 1)
        {
            // 多选：优先原生多选菜单（同父目录时与资源管理器一致），失败则回退内置批量菜单。
            var shownMulti = ShellContextMenu.Show(this, selected.Select(i => i.FullPath).ToList(), source.PointToScreen(e.GetPosition(source)),
                afterCommand: () => Dispatcher.BeginInvoke(new Action(Rescan), DispatcherPriority.Background));
            if (shownMulti) return;
            ShowMultiSelectionMenu(selected);
            return;
        }
        // 首选原生资源管理器右键菜单（含打开/打开所在位置/删除/重命名等全部系统项）
        var shown = ShellContextMenu.Show(this, item.FullPath, source.PointToScreen(e.GetPosition(source)),
            afterCommand: () => Dispatcher.BeginInvoke(new Action(Rescan), DispatcherPriority.Background));
        if (shown) return;
        var menu = new ContextMenu();
        AddMenu(menu, "打开（Enter）", () => Launch(item));
        AddMenu(menu, "重命名（F2）", () => BeginRename(item));
        AddMenu(menu, "复制路径（Ctrl+C）", CopySelectedPaths);
        AddMenu(menu, "打开所在位置", () => Reveal(item));
        AddMenu(menu, "移入回收站（Delete）", DeleteSelected);
        AddMenu(menu, "重新扫描（F5）", Rescan);
        menu.IsOpen = true;
    }

    void ShowMultiSelectionMenu(List<DeskOrganizer.DesktopItem> selected)
    {
        var menu = new ContextMenu();
        AddMenu(menu, $"已选 {selected.Count} 项", () => { });
        AddMenu(menu, $"移入回收站（{selected.Count} 项）", DeleteSelected);
        AddMenu(menu, "复制选中路径", CopySelectedPaths);
        AddMenu(menu, "全选", SelectAllVisible);
        AddMenu(menu, "取消选择", ClearSelection);
        AddMenu(menu, "重新扫描", Rescan);
        menu.IsOpen = true;
    }

    static string DisplayName(DeskOrganizer.DesktopItem item) =>
        IOPath.GetExtension(item.Name).ToLowerInvariant() is ".lnk" or ".url"
            ? IOPath.GetFileNameWithoutExtension(item.Name)
            : item.Name;

    static string TypeText(DeskOrganizer.DesktopItem item)
    {
        if (DeskOrganizer.IsWindowPath(item.FullPath))
            return string.IsNullOrWhiteSpace(item.Target) ? "已打开窗口" : "已打开窗口 · " + IOPath.GetFileNameWithoutExtension(item.Target);
        if (item.IsDirectory) return "文件夹";
        var ext = IOPath.GetExtension(item.Name).TrimStart('.').ToUpperInvariant();
        var category = DeskOrganizer.CategoryName(item.Cat);
        return string.IsNullOrEmpty(ext) ? category : $"{category} · {ext}";
    }

    void MoveTile(Panel panel, Point position)
    {
        if (dragTile is null) return;
        var others = panel.Children.OfType<FrameworkElement>()
            .Where(child => !ReferenceEquals(child, dragTile)).ToList();
        var index = 0;
        foreach (var child in others)
        {
            var bounds = child.TransformToAncestor(panel)
                .TransformBounds(new Rect(new Point(0, 0), child.RenderSize));
            var centerX = bounds.Left + bounds.Width / 2;
            if (panel is WrapPanel)
            {
                if (position.Y > bounds.Top + bounds.Height * .7) index++;
                else if (position.Y >= bounds.Top && position.X > centerX) index++;
            }
            else if (position.Y > bounds.Top + bounds.Height / 2)
            {
                index++;
            }
        }
        index = Math.Clamp(index, 0, others.Count);
        var current = panel.Children.IndexOf(dragTile);
        if (current < 0 || current == index) return;
        panel.Children.Remove(dragTile);
        panel.Children.Insert(index, dragTile);
    }

    void CommitOrder(Panel panel)
    {
        // 非自定义排序 / 搜索过滤时不应把临时可见顺序写进保存的自定义顺序
        if (sortMode != SortMode.Custom || searchQuery.Length > 0) return;
        var sequence = panel.Children.OfType<FrameworkElement>()
            .Select(child => child.Tag as string)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .ToList();
        if (sequence.Count > 0) orders[activeTab] = sequence;
        SaveOrders();
    }

    void ResetDrag()
    {
        if (dragTile is not null) dragTile.Opacity = 1;
        dragCandidate = false;
        dragging = false;
        dragTile = null;
        collapseOnUpPath = null;
        Mouse.OverrideCursor = null;
        if (!marqueeActive && Mouse.Captured is not null) Mouse.Capture(null);
    }

    static void AddMenu(ContextMenu menu, string label, Action action)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    void ScheduleClickAction(DeskOrganizer.DesktopItem item)
    {
        CancelClickAction();
        pendingClickItem = item;
        clickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(250, GetDoubleClickTime())) };
        clickTimer.Tick += (_, _) =>
        {
            clickTimer?.Stop();
            var target = pendingClickItem;
            pendingClickItem = null;
            clickTimer = null;
            if (target is null) return;
            if (!TryActivateRunning(target)) LaunchOnce(target);
        };
        clickTimer.Start();
    }

    void CancelClickAction()
    {
        clickTimer?.Stop();
        clickTimer = null;
        pendingClickItem = null;
    }

    bool TryActivateRunning(DeskOrganizer.DesktopItem item)
    {
        try
        {
            if (DeskOrganizer.IsWindowPath(item.FullPath))
            {
                var hwnd = DeskOrganizer.WindowHandleOf(item.FullPath);
                if (!RunningWindows.Exists(hwnd)) return false;
                RunningWindows.Activate(hwnd);
                DeskPanels.DismissForWindowSwitch(this, hwnd);
                ActivityStore.Write("桌面整理", name: item.Name, target: item.FullPath, message: "切换到已打开窗口");
                return true;
            }
            if (item.FullPath.StartsWith("::")) return false;
            var target = RunningWindows.WindowTarget(item.FullPath);
            if (!IOPath.GetExtension(target).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return false;
            var windows = RunningWindows.Find(target);
            if (windows.Count == 0) return false;
            RunningWindows.Activate(windows[0].Handle);
            DeskPanels.DismissForWindowSwitch(this, windows[0].Handle);
            ActivityStore.Write("桌面整理", name: item.Name, target: item.FullPath, message: "切换到已打开窗口");
            return true;
        }
        catch { return false; }
    }

    void LaunchOnce(DeskOrganizer.DesktopItem item)
    {
        var now = Environment.TickCount64;
        if (string.Equals(lastLaunchPath, item.FullPath, StringComparison.OrdinalIgnoreCase) && now - lastLaunchTicks < 600) return;
        lastLaunchPath = item.FullPath;
        lastLaunchTicks = now;
        Launch(item);
    }

    static void Launch(DeskOrganizer.DesktopItem item)
    {
        try
        {
            if (DeskOrganizer.IsWindowPath(item.FullPath))
            {
                var hwnd = DeskOrganizer.WindowHandleOf(item.FullPath);
                if (RunningWindows.Exists(hwnd)) { RunningWindows.Activate(hwnd); return; }
            }
            if (item.FullPath.StartsWith("::"))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.FullPath}\""));
            else
                Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
            ActivityStore.Write("桌面整理", name: item.Name, target: item.FullPath, message: "从整理盒子打开");
        }
        catch (Exception ex)
        {
            ActivityStore.Write("启动失败", message: $"{item.Name}: {ex.Message}");
        }
    }

    static void Reveal(DeskOrganizer.DesktopItem item)
    {
        if (DeskOrganizer.IsWindowPath(item.FullPath)) return;
        try
        {
            if (item.IsDirectory) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.FullPath}\""));
            else Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FullPath}\""));
        }
        catch (Exception ex)
        {
            ActivityStore.Write("打开位置失败", message: $"{item.Name}: {ex.Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X; public int Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] static extern uint GetDoubleClickTime();

    /// <summary>右下角拖拽调大小：隐形热区，悬停时浮现细斜纹。</summary>
    void AttachResizeGrip()
    {
        var grip = new Thumb
        {
            Width = 26,
            Height = 26,
            Cursor = Cursors.SizeNWSE,
            Background = Brushes.Transparent,
            ToolTip = "拖动调整大小",
        };
        // Thumb 默认主题模板有可见背景，换成完全透明的
        var gripTemplate = new ControlTemplate(typeof(Thumb));
        var gripFace = new FrameworkElementFactory(typeof(Border));
        gripFace.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        gripTemplate.VisualTree = gripFace;
        grip.Template = gripTemplate;
        grip.DragDelta += (_, e) =>
        {
            var area = SystemParameters.WorkArea;
            var maxWidth = Math.Max(620, area.Width - 40);
            var maxHeight = Math.Max(HeaderH + 2 * CellH + Pad * 2, area.Height - 60);
            Width = Math.Clamp(Width + e.HorizontalChange, Math.Min(620, Math.Max(320, area.Width - 40)), maxWidth);
            Height = Math.Clamp(Height + e.VerticalChange, Math.Min(HeaderH + 2 * CellH + Pad * 2, Math.Max(HeaderH + Pad, area.Height - 60)), maxHeight);
            manualSize = true;
            if (!collapsed) expandedHeight = Height;
        };
        grip.DragCompleted += (_, _) => SaveBounds();
        // 斜纹视觉：默认几乎不可见，悬停时浮现
        var points = new PointCollection();
        foreach (var p in new[] { new Point(20, 6), new Point(6, 20), new Point(20, 12), new Point(12, 20), new Point(20, 18) }) points.Add(p);
        var lines = new Polyline
        {
            Points = points,
            Stroke = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)),
            StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        var host = new Grid
        {
            Width = 26,
            Height = 26,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 6, 4),
            ToolTip = "拖动调整大小",
        };
        host.Children.Add(lines);
        host.Children.Add(grip);
        resizeGripHost = host;
        grip.MouseEnter += (_, _) => lines.Stroke = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255));
        grip.MouseLeave += (_, _) => lines.Stroke = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255));
        if (Content is Border shell && shell.Child is Grid root)
        {
            Grid.SetRow(host, 2);
            root.Children.Add(host);
        }
    }

    static Style SlimScrollBarStyle()
    {
        var xaml = """
<ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                 xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                 TargetType="{x:Type ScrollBar}">
  <Grid Background="Transparent" Width="6">
    <Track x:Name="PART_Track" Orientation="Vertical" IsDirectionReversed="True"
           Minimum="{TemplateBinding Minimum}" Maximum="{TemplateBinding Maximum}"
           Value="{TemplateBinding Value}" ViewportSize="{TemplateBinding ViewportSize}">
      <Track.DecreaseRepeatButton>
        <RepeatButton Focusable="False" Command="{x:Static ScrollBar.PageUpCommand}">
          <RepeatButton.Template>
            <ControlTemplate TargetType="{x:Type RepeatButton}">
              <Border Background="Transparent"/>
            </ControlTemplate>
          </RepeatButton.Template>
        </RepeatButton>
      </Track.DecreaseRepeatButton>
      <Track.Thumb>
        <Thumb MinHeight="28" Width="3" HorizontalAlignment="Center">
          <Thumb.Template>
            <ControlTemplate TargetType="{x:Type Thumb}">
              <Border Background="#5FFFFFFF" CornerRadius="1.5" Margin="0,1"/>
            </ControlTemplate>
          </Thumb.Template>
        </Thumb>
      </Track.Thumb>
      <Track.IncreaseRepeatButton>
        <RepeatButton Focusable="False" Command="{x:Static ScrollBar.PageDownCommand}">
          <RepeatButton.Template>
            <ControlTemplate TargetType="{x:Type RepeatButton}">
              <Border Background="Transparent"/>
            </ControlTemplate>
          </RepeatButton.Template>
        </RepeatButton>
      </Track.IncreaseRepeatButton>
    </Track>
  </Grid>
</ControlTemplate>
""";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xaml));
        var style = new Style(typeof(ScrollBar));
        style.Setters.Add(new Setter(FrameworkElement.WidthProperty, 6.0));
        style.Setters.Add(new Setter(Control.TemplateProperty, (ControlTemplate)System.Windows.Markup.XamlReader.Load(stream)));
        return style;
    }
}
