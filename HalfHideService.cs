using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Assists;
using ClassIsland.Platforms.Abstraction.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HalfHideIsland;

/// <summary>
/// 半隐藏（偏移）服务（代理命中窗口版）：
/// - 主窗口保持 WS_EX_TRANSPARENT 穿透（透明区/行外始终穿透，系统级可靠，免疫设置实时变化）。
/// - 为每一行（MainWindowLine 的 PART_GridWrapper，含组件旁黑区）创建一个透明可命中代理窗口，
///   位置/大小用 PointToScreen 实时跟随（自动包含半隐藏 RenderTransform 偏移，免疫设置变化）。
///   点击/触摸代理窗口 → 触发半隐藏；若点击点被上层窗口覆盖则不触发。
/// - 偏移随停靠方向：顶停靠（:dock-top）→ 上移 30+oy；底停靠（:dock-bottom）→ 下移 30-oy
///   （oy 从内容当前位置几何反推，等效公式，不读偏移设置）。
/// - 偏移实现：只移动内容（WorkingRoot 的 RenderTransform），不碰窗口位置 → 无频闪。
/// - 不修改偏移设置（WindowDockingOffsetX/Y），主程序零改动。
/// </summary>
public class HalfHideService : IHostedService
{
    private const uint GW_HWNDPREV = 3;   // z 序上方窗口（注意：2 是 GW_HWNDNEXT 下方）
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const long WS_EX_TOPMOST = 0x00000008L;
    private const uint WM_WINDOWPOSCHANGED = 0x0047;
    private const uint SWP_NOZORDER = 0x0004;
    private const string MainWindowLineTypeName = "MainWindowLine";
    private const string GridWrapperName = "PART_GridWrapper";
    private const string RootLayoutTransformControlName = "RootLayoutTransformControl";
    private const string ZoomBorderName = "ZoomBorder";
    private const int ToggleThrottleMs = 250;

    private readonly ILogger<HalfHideService> _logger;

    private Window? _window;
    private Control? _contentRoot;
    private bool _offsetActive;
    private int _edgePx = 30;            // 移出屏幕边缘的像素（来自配置）
    private bool _enableIdleRestore = true;
    private int _idleSeconds = 300;
    private DispatcherTimer? _idleTimer;
    private DispatcherTimer? _syncTimer;
    private int _syncIntervalMs = 50;                    // 代理窗口刷新间隔（毫秒），来自配置
    private DispatcherTimer? _topmostTimer;                          // 模式 2/3（每 50ms/每 1ms）专用
    private IWindowRuleService? _windowRuleService;                  // 模式 1（前台窗口变化时）
    private EventHandler<ForegroundWindowChangedEventArgs>? _fgChangedHandler;
    private bool _subclassInstalled;                                 // 模式 0（窗口层级变化时）
    private static HalfHideService? _active;                         // 供子类化回调访问实例
    private double _scale = 1.0;
    private IntPtr _mainHwnd = IntPtr.Zero;
    private TranslateTransform? _contentTransform;
    private readonly List<Window> _proxyWindows = new();
    private readonly List<IntPtr> _proxyRegions = new();          // 每个代理窗口当前生效的窗口区域句柄（与 _proxyWindows 对齐）
    private readonly List<(int W, int H, int R)> _proxyRegionStates = new(); // 已应用的物理尺寸/圆角，避免重复重建区域
    private int _lastToggleTick = int.MinValue;        // 节流：距上次切换小于阈值则忽略
    private Control? _zoomBorder;

    public HalfHideService(ILogger<HalfHideService> logger)
    {
        _logger = logger;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom,
        int widthEllipse, int heightEllipse);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn,
        [MarshalAs(UnmanagedType.Bool)] bool bRedraw);

    private delegate IntPtr SUBCLASSPROC(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SUBCLASSPROC pfnSubclass,
        UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SUBCLASSPROC pfnSubclass,
        UIntPtr uIdSubclass);

    /// <summary>系统无输入时长（毫秒）。</summary>
    private static uint GetIdleMs()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info)
            ? unchecked((uint)(Environment.TickCount - (int)info.dwTime))
            : 0;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        AppBase.Current.AppStarted += OnAppStarted;
        Log("[HalfHideIsland] 已订阅 AppStarted，等待应用启动完成。");
        return Task.CompletedTask;
    }

    private void OnAppStarted(object? sender, EventArgs e)
    {
        // 窗口操作必须在 UI 线程
        Dispatcher.UIThread.InvokeAsync(() =>
        {
            try
            {
                if (AppBase.Current.MainWindow is not { } window)
                {
                    Log("[HalfHideIsland] AppStarted：MainWindow 为 null，放弃。");
                    return;
                }

                _window = window;
                _contentRoot = FindByName(window, "WorkingRoot");
                _mainHwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                _scale = ReadLayoutScale(window);
                _contentTransform = new TranslateTransform(0, 0);
                _contentTransform.Transitions = new Transitions
                {
                    new DoubleTransition
                    {
                        Property = TranslateTransform.YProperty,
                        Duration = TimeSpan.FromMilliseconds(250),
                        Easing = Easing.Parse("0.25, 1, 0.5, 1")
                    }
                };
                if (_contentRoot != null)
                {
                    _contentRoot.RenderTransform = _contentTransform; // 启动即挂上，此后不摘除
                }
                Log($"[HalfHideIsland] AppStarted：MainWindow 句柄={_mainHwnd}，WorkingRoot={(_contentRoot != null ? "已找到" : "未找到")}，Scale={_scale}");

                _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _idleTimer.Tick += OnIdleTimerTick;
                _idleTimer.Start();

                // 同步代理命中窗口（每行一个），实时跟随行位置（自动含半隐藏偏移）
                _syncIntervalMs = Math.Max(1, Views.SettingsPages.HalfHideSettingsPage.LoadConfig().SyncIntervalMs);
                SyncProxyWindows();
                _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(_syncIntervalMs) };
                _syncTimer.Tick += (_, _) =>
                {
                    try
                    {
                        SyncProxyWindows();
                    }
                    catch (Exception ex)
                    {
                        Log($"[HalfHideIsland] 同步代理窗口异常：{ex.Message}");
                    }
                };
                _syncTimer.Start();

                // 置顶层级刷新：与 CI「置顶状态刷新模式」完全一致（启动时读一次 CI 配置）
                var topmostMode = ReadCiTopmostRecheckMode();
                ApplyTopmostRefreshMode(topmostMode);
                Log($"[HalfHideIsland] 置顶刷新已启动，模式={topmostMode}。");

                // 禁用双击/滚轮缩放（非编辑模式），编辑模式保留缩放
                _zoomBorder = FindByName(window, ZoomBorderName);
                if (_zoomBorder != null)
                {
                    _zoomBorder.AddHandler(InputElement.PointerWheelChangedEvent, OnZoomWheel,
                        RoutingStrategies.Tunnel, handledEventsToo: true);
                    _zoomBorder.AddHandler(InputElement.DoubleTappedEvent, OnZoomDoubleTapped,
                        RoutingStrategies.Tunnel, handledEventsToo: true);
                    _zoomBorder.AddHandler(InputElement.PointerPressedEvent, OnZoomPointerPressed,
                        RoutingStrategies.Tunnel, handledEventsToo: true);
                    Log("[HalfHideIsland] 已挂 ZoomBorder 缩放拦截。");
                }
            }
            catch (Exception ex)
            {
                Log($"[HalfHideIsland] AppStarted 初始化异常：{ex}");
            }
        });
    }

    private void OnIdleTimerTick(object? sender, EventArgs e)
    {
        if (!_offsetActive || !_enableIdleRestore)
        {
            return; // 平时零开销
        }

        if (GetIdleMs() >= (uint)_idleSeconds * 1000)
        {
            Log("[HalfHideIsland] 空闲超时，自动恢复。");
            _offsetActive = false;
            ApplyOffsetState();
        }
    }

    /// <summary>是否日常条带模式（非编辑、非窗口）。</summary>
    private bool IsDashboardMode() =>
        _window != null && !_window.Classes.Contains(":edit-mode") && !_window.Classes.Contains(":windowed");

    // ===== 代理命中窗口 =====

    private Window CreateProxyWindow()
    {
        var w = new Window
        {
            Width = 1,
            Height = 1,
            SystemDecorations = SystemDecorations.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), // 近全透明（alpha=1 避免 0 透明度命中异常）
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent }, // 必须设置，否则透明无效
            TransparencyBackgroundFallback = Brushes.Transparent,
        };
        w.AddHandler(InputElement.PointerPressedEvent, OnProxyPointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);
        return w;
    }

    /// <summary>为每一行同步一个可命中代理窗口（位置/大小 = 行屏幕位置，含半隐藏偏移）。</summary>
    private void SyncProxyWindows()
    {
        if (_window == null)
        {
            return;
        }

        if (!IsDashboardMode())
        {
            HideProxyWindows();
            return;
        }

        var lines = new List<Grid>();
        foreach (var line in FindAllByTypeName(_window, MainWindowLineTypeName))
        {
            if (FindByName(line, GridWrapperName) is Grid gw && gw.IsAttachedToVisualTree())
            {
                lines.Add(gw);
            }
        }

        while (_proxyWindows.Count < lines.Count)
        {
            _proxyWindows.Add(CreateProxyWindow());
        }

        while (_proxyWindows.Count > lines.Count)
        {
            var last = _proxyWindows[^1];
            last.Close(); // 窗口销毁时系统自动释放其区域句柄，这里只清理缓存，勿再 DeleteObject
            _proxyWindows.RemoveAt(_proxyWindows.Count - 1);
            if (_proxyRegions.Count > 0)
            {
                _proxyRegions.RemoveAt(_proxyRegions.Count - 1);
            }

            if (_proxyRegionStates.Count > 0)
            {
                _proxyRegionStates.RemoveAt(_proxyRegionStates.Count - 1);
            }
        }

        var dpi = _window.Screens.ScreenFromWindow(_window)?.Scaling ?? 1.0;
        for (var i = 0; i < lines.Count; i++)
        {
            var gw = lines[i];
            var proxy = _proxyWindows[i];
            var pos = gw.PointToScreen(new Point(0, 0)); // 含 RenderTransform（半隐藏）偏移
            // 置顶层级由专用 _topmostTimer 跟随 CI「置顶状态刷新模式」刷新，此处不再处理
            proxy.Position = new PixelPoint(pos.X, pos.Y);
            proxy.Width = gw.Bounds.Width;
            proxy.Height = gw.Bounds.Height;
            if (!proxy.IsVisible)
            {
                proxy.Show();
            }

            EnsureNoActivate(proxy.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero); // 点击不抢前台焦点
            UpdateProxyRegion(proxy, gw, i, dpi); // 命中区域圆角，跟随"圆角半径"设置
        }
    }

    /// <summary>给代理窗口追加 WS_EX_NOACTIVATE，使其点击时不被激活、不抢焦点（幂等，每次同步都会检查）。</summary>
    private static void EnsureNoActivate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        if (((long)ex & WS_EX_NOACTIVATE) == 0)
        {
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, ex | (nint)WS_EX_NOACTIVATE);
        }
    }

    // ===== 置顶层级刷新（与 CI「置顶状态刷新模式」完全一致） =====

    private static readonly SUBCLASSPROC SubclassDelegate = TopmostSubclassProc;

    /// <summary>刷新代理窗口置顶状态：读取主窗口真实 WS_EX_TOPMOST 并镜像到所有代理窗口。</summary>
    private void RefreshTopmost()
    {
        if (_mainHwnd == IntPtr.Zero || _proxyWindows.Count == 0)
        {
            return;
        }

        var topmost = _mainHwnd != IntPtr.Zero &&
                      ((long)GetWindowLongPtr(_mainHwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
        foreach (var proxy in _proxyWindows)
        {
            if (proxy.Topmost != topmost)
            {
                proxy.Topmost = topmost; // 仅在变化时赋值，高频模式下避免无谓 SetWindowPos
            }
        }
    }

    private void SafeRefreshTopmost()
    {
        try
        {
            RefreshTopmost();
        }
        catch (Exception ex)
        {
            Log($"[HalfHideIsland] 置顶刷新异常：{ex.Message}");
        }
    }

    /// <summary>按 CI 置顶状态刷新模式应用对应刷新机制（0=窗口层级变化时/1=前台窗口变化时/2=每50ms/3=每1ms）。</summary>
    private void ApplyTopmostRefreshMode(int mode)
    {
        // 先停掉旧机制
        if (_topmostTimer != null)
        {
            _topmostTimer.Stop();
            _topmostTimer = null;
        }

        if (_windowRuleService != null && _fgChangedHandler != null)
        {
            _windowRuleService.ForegroundWindowChanged -= _fgChangedHandler;
            _fgChangedHandler = null;
        }

        UninstallSubclass();

        switch (mode)
        {
            case 3: // 每 1ms：与 CI HighFreqTopmostRecheckTimer 一致
                _topmostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1) };
                _topmostTimer.Tick += (_, _) => SafeRefreshTopmost();
                _topmostTimer.Start();
                break;
            case 2: // 每 50ms：与 CI 主计时器（LessonsService，50ms）一致
                _topmostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                _topmostTimer.Tick += (_, _) => SafeRefreshTopmost();
                _topmostTimer.Start();
                break;
            case 1: // 前台窗口变化时：与 CI WindowRuleService.ForegroundWindowChanged 一致
                // 插件无法直接引用 CI 主程序，经反射取 MainWindow 公开的 WindowRuleService 属性
                _windowRuleService = _window?.GetType().GetProperty("WindowRuleService")?.GetValue(_window)
                    as IWindowRuleService;
                if (_windowRuleService != null)
                {
                    _fgChangedHandler = (_, _) => SafeRefreshTopmost();
                    _windowRuleService.ForegroundWindowChanged += _fgChangedHandler;
                }

                break;
            default: // 0 窗口层级变化时：与 CI WM_WINDOWPOSCHANGED（z 序变化）一致
                InstallSubclass();
                break;
        }

        RefreshTopmost(); // 应用后立即同步一次
    }

    /// <summary>子类化主窗口 WndProc，捕获 z 序变化（模式 0）。</summary>
    private void InstallSubclass()
    {
        if (_subclassInstalled || _mainHwnd == IntPtr.Zero)
        {
            return;
        }

        _active = this;
        if (SetWindowSubclass(_mainHwnd, SubclassDelegate, (UIntPtr)0x4849, UIntPtr.Zero))
        {
            _subclassInstalled = true;
            Log("[HalfHideIsland] 已子类化主窗口（置顶刷新：窗口层级变化时）");
        }
        else
        {
            Log("[HalfHideIsland] 子类化主窗口失败（置顶刷新：窗口层级变化时）");
        }
    }

    private void UninstallSubclass()
    {
        if (!_subclassInstalled || _mainHwnd == IntPtr.Zero)
        {
            return;
        }

        RemoveWindowSubclass(_mainHwnd, SubclassDelegate, (UIntPtr)0x4849);
        _subclassInstalled = false;
    }

    private static IntPtr TopmostSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        if (uMsg == WM_WINDOWPOSCHANGED)
        {
            try
            {
                // 与 CI 一致：z 序发生变化（SWP_NOZORDER 标志未置位）时刷新置顶状态
                var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                if ((pos.flags & SWP_NOZORDER) == 0)
                {
                    _active?.RefreshTopmost();
                }
            }
            catch
            {
                // 忽略解析失败
            }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    /// <summary>读取 CI 配置文件中的置顶状态刷新模式（WindowTopmostRecheckMode）。失败按默认模式 0。</summary>
    private static int ReadCiTopmostRecheckMode()
    {
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "Settings.json");
            if (!System.IO.File.Exists(path))
            {
                return 0;
            }

            using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("WindowTopmostRecheckMode", out var el)
                   && el.TryGetInt32(out var mode)
                ? mode
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>把代理窗口的 OS 命中区域更新为与主界面一致的圆角矩形（跟随设置，仅命中区域，不涉及视觉）。</summary>
    private void UpdateProxyRegion(Window proxy, Grid gw, int index, double dpi)
    {
        var hwnd = proxy.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var radiusDips = MainWindowStylesAssist.GetCornerRadius(gw);
        var w = (int)(gw.Bounds.Width * dpi);
        var h = (int)(gw.Bounds.Height * dpi);
        var r = (int)Math.Max(0, Math.Min(Math.Min(radiusDips * dpi * _scale, w / 2.0), h / 2.0));

        while (_proxyRegions.Count <= index)
        {
            _proxyRegions.Add(IntPtr.Zero);
        }

        while (_proxyRegionStates.Count <= index)
        {
            _proxyRegionStates.Add((0, 0, -1));
        }

        if (_proxyRegionStates[index] == (w, h, r))
        {
            return; // 尺寸/圆角未变，无需重建区域
        }

        var newRgn = r < 1
            ? CreateRectRgn(0, 0, w, h)
            : CreateRoundRectRgn(0, 0, w, h, r * 2, r * 2);
        if (newRgn == IntPtr.Zero)
        {
            return;
        }

        if (SetWindowRgn(hwnd, newRgn, true) != 0)
        {
            // 成功：系统接管 newRgn，释放上一次设置的旧区域（系统不会自动释放旧区域）
            if (_proxyRegions[index] != IntPtr.Zero)
            {
                DeleteObject(_proxyRegions[index]);
            }

            _proxyRegions[index] = newRgn;
            _proxyRegionStates[index] = (w, h, r);
        }
        else
        {
            DeleteObject(newRgn);
        }
    }

    private void HideProxyWindows()
    {
        foreach (var w in _proxyWindows)
        {
            if (w.IsVisible)
            {
                w.Hide();
            }
        }
    }

    private void OnProxyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsDashboardMode() || _window == null || sender is not Window proxy)
        {
            return;
        }

        var hwnd = proxy.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        var screenPt = proxy.PointToScreen(e.GetPosition(proxy));

        // 覆盖判定：点击点被上层窗口覆盖则不触发（主窗口自身穿透，天然跳过）
        if (hwnd != IntPtr.Zero && IsCovered(hwnd, new POINT { X = screenPt.X, Y = screenPt.Y }))
        {
            return;
        }

        RequestToggle();
    }

    /// <summary>枚举 hwnd z 序上方的窗口：存在可见、非穿透、非最小化、矩形包含点击点的窗口 → 被覆盖。</summary>
    private bool IsCovered(IntPtr hwnd, POINT pt)
    {
        var h = GetWindow(hwnd, GW_HWNDPREV);
        for (var i = 0; i < 256 && h != IntPtr.Zero; i++)
        {
            if (IsWindowVisible(h) && !IsIconic(h))
            {
                var exStyle = GetWindowLongPtr(h, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TRANSPARENT) == 0 && GetWindowRect(h, out var rc)
                    && pt.X >= rc.Left && pt.X < rc.Right && pt.Y >= rc.Top && pt.Y < rc.Bottom)
                {
                    return true;
                }
            }

            h = GetWindow(h, GW_HWNDPREV);
        }

        return false;
    }

    // ===== 缩放拦截 =====

    private void OnZoomWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!IsDashboardMode())
        {
            return;
        }

        e.Handled = true; // 禁滚轮/手势缩放
    }

    private void OnZoomDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (!IsDashboardMode())
        {
            return;
        }

        e.Handled = true; // 禁双击缩放
    }

    private void OnZoomPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsDashboardMode())
        {
            return;
        }

        if (e.ClickCount >= 2)
        {
            e.Handled = true; // 兜底连击双击
        }
    }

    // ===== 切换与偏移 =====

    /// <summary>带节流的切换入口：同一物理点击只切换一次。</summary>
    private void RequestToggle()
    {
        var now = Environment.TickCount;
        if (_lastToggleTick != int.MinValue && now - _lastToggleTick < ToggleThrottleMs)
        {
            return;
        }

        _lastToggleTick = now;
        ToggleOffset();
    }

    private void ToggleOffset()
    {
        if (_window == null)
        {
            return;
        }

        // 读取配置：偏移大小 + 动画速度 + 空闲自动恢复 + 代理窗口刷新间隔（即改即生效）
        var cfg = Views.SettingsPages.HalfHideSettingsPage.LoadConfig();
        _edgePx = cfg.OffsetPx;
        _enableIdleRestore = cfg.EnableIdleRestore;
        _idleSeconds = cfg.IdleSeconds;
        _syncIntervalMs = Math.Max(1, cfg.SyncIntervalMs);
        if (_syncTimer != null)
        {
            _syncTimer.Interval = TimeSpan.FromMilliseconds(_syncIntervalMs);
        }

        RebuildTransitions(cfg.AnimationDurationMs);

        _offsetActive = !_offsetActive;
        ApplyOffsetState();
    }

    private void RebuildTransitions(int durationMs)
    {
        if (_contentTransform == null)
        {
            return;
        }

        _contentTransform.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.YProperty,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                Easing = Easing.Parse("0.25, 1, 0.5, 1")
            }
        };
    }

    private void ApplyOffsetState()
    {
        if (_contentRoot == null || _window == null)
        {
            return;
        }

        if (!_offsetActive)
        {
            if (_contentTransform != null)
            {
                _contentTransform.Y = 0; // Transitions 自动动画滑回
            }
            Log("[HalfHideIsland] 偏移切换 → 恢复（滑动）");
            return;
        }

        var screen = _window.Screens.ScreenFromWindow(_window);
        if (screen == null)
        {
            Log("[HalfHideIsland] 无法获取屏幕，跳过偏移。");
            return;
        }

        var dpi = screen.Scaling;
        var wa = screen.WorkingArea;

        // 收集行的屏幕顶/底
        double? minTopPx = null;
        double? maxBottomPx = null;
        foreach (var line in FindAllByTypeName(_window, MainWindowLineTypeName))
        {
            if (FindByName(line, GridWrapperName) is not Grid gw || !gw.IsAttachedToVisualTree())
            {
                continue;
            }

            var root = gw.PointToScreen(new Point(0, 0));
            var ch = gw.Bounds.Height * dpi * _scale;
            var top = root.Y;
            var bottom = root.Y + ch;
            minTopPx = Math.Min(minTopPx ?? top, top);
            maxBottomPx = Math.Max(maxBottomPx ?? bottom, bottom);
        }

        if (minTopPx == null || maxBottomPx == null)
        {
            Log("[HalfHideIsland] 未找到可测量的主界面行，跳过偏移。");
            return;
        }

        double deltaPx;
        string direction;
        if (_window.Classes.Contains(":dock-bottom"))
        {
            // 底停靠：向下偏移（30 - oy），内容底移到工作区下边缘外 30px
            deltaPx = (wa.Bottom + _edgePx) - maxBottomPx.Value;
            direction = "下移";
        }
        else
        {
            // 顶停靠：向上偏移（30 + oy），内容顶移到工作区上边缘外 30px
            deltaPx = (wa.Y - _edgePx) - minTopPx.Value;
            direction = "上移";
        }

        var dips = deltaPx / dpi;
        if (_contentTransform != null)
        {
            _contentTransform.Y = dips; // Transitions 自动动画滑出
        }
        Log($"[HalfHideIsland] 偏移切换 → {direction} {Math.Abs(deltaPx):F0}px（物理）");
    }

    /// <summary>读取主界面缩放（Settings.Scale），与主程序淡入判定用的 scale 同源。</summary>
    private static double ReadLayoutScale(Visual root)
    {
        if (FindByName(root, RootLayoutTransformControlName) is LayoutTransformControl ltc
            && ltc.LayoutTransform is TransformGroup group
            && group.Children.FirstOrDefault(t => t is ScaleTransform) is ScaleTransform scale)
        {
            return scale.ScaleX;
        }

        return 1.0;
    }

    private static Control? FindByName(Visual root, string name)
    {
        if (root is Control c && c.Name == name)
        {
            return c;
        }

        foreach (var child in root.GetVisualChildren())
        {
            var result = FindByName(child, name);
            if (result != null)
            {
                return result;
            }
        }

        return null;
    }

    private static IEnumerable<Visual> FindAllByTypeName(Visual root, string typeName)
    {
        if (root.GetType().Name == typeName)
        {
            yield return root;
        }

        foreach (var child in root.GetVisualChildren())
        {
            foreach (var result in FindAllByTypeName(child, typeName))
            {
                yield return result;
            }
        }
    }

    private void Log(string message)
    {
        _logger.LogInformation(message);
        Console.WriteLine(message);
        try
        {
            var dir = Plugin.Instance?.PluginConfigFolder;
            if (string.IsNullOrEmpty(dir))
            {
                return;
            }

            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(dir, "halfhide.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志写入失败不影响功能
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var w in _proxyWindows)
        {
            try
            {
                w.Close();
            }
            catch
            {
                // 忽略
            }
        }

        _proxyWindows.Clear();
        _proxyRegions.Clear();
        _proxyRegionStates.Clear();

        if (_idleTimer != null)
        {
            _idleTimer.Stop();
            _idleTimer = null;
        }

        if (_syncTimer != null)
        {
            _syncTimer.Stop();
            _syncTimer = null;
        }

        if (_topmostTimer != null)
        {
            _topmostTimer.Stop();
            _topmostTimer = null;
        }

        if (_windowRuleService != null && _fgChangedHandler != null)
        {
            _windowRuleService.ForegroundWindowChanged -= _fgChangedHandler;
            _fgChangedHandler = null;
        }

        UninstallSubclass();
        _active = null;

        if (_zoomBorder != null)
        {
            _zoomBorder.RemoveHandler(InputElement.PointerWheelChangedEvent, OnZoomWheel);
            _zoomBorder.RemoveHandler(InputElement.DoubleTappedEvent, OnZoomDoubleTapped);
            _zoomBorder.RemoveHandler(InputElement.PointerPressedEvent, OnZoomPointerPressed);
            _zoomBorder = null;
        }

        AppBase.Current.AppStarted -= OnAppStarted;
        return Task.CompletedTask;
    }
}
