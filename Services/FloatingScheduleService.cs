﻿﻿﻿﻿﻿using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AdvancedTimeIsland.Helpers;
using AdvancedTimeIsland.Models;
using AdvancedTimeIsland.Shared.FloatingSchedule;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Shared;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.Models.Profile;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AdvancedTimeIsland.Services;

public class FloatingScheduleService : IHostedService, IDisposable
{
    // ===================== Win32 平台特定 API（仅 Windows 下生效，保留长期有益的部分；已重置拖拽方案A → 删除 GetCursorPos/子类化等手动拖拽 API）=====================
#if WINDOWS
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    // 注意：GetWindowLong / SetWindowLong 32 位返回值 int，但在 .NET 7+ / net10.0 + Avalonia 双 TFM 上使用 IntPtr 作为第三个参数/返回类型
    //   可同时兼容 32/64 位 且 与 nint (net8.0 net7.0 默认) 隐式互转，避免 CS1503 nint → int 转换错误。
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLong(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    // 【修复闪烁·z-order 条件断言】稳态（已到位）时定时器 Tick 直接跳过 SetWindowPos，
    //  从根源消除"每 50ms/1ms 重设 z-order → DWM 重合成 → 窗口闪烁"。
    //   - 置顶：GetWindow(GW_HWNDFIRST)==hwnd 判定已在链首（真实 Z 序探测，非记忆状态）；
    //   - 置底：GetWindow(GW_HWNDLAST)==hwnd 不可用——HWND 链最底端是桌面 Shell（Progman/WorkerW），
    //     正确置底时本窗永远 ≠ 链底 → 每 Tick 恒定误判"需重设" → 回到高频闪烁。
    //     改用 IsRaisedAboveForeignWindowAv 向下（GW_HWNDNEXT）扫描真实 Z 序（见该方法注释）。
    //  注意：GW_HWNDFIRST=0 / GW_HWNDLAST=1 / GW_HWNDNEXT=2；旧代码把 GW_HWNDLAST 写成 2（实为
    //  GW_HWNDNEXT）属笔误，勿再照抄。
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    private const uint GW_HWNDFIRST_AV = 0;

    // 【真实 Z 序探测·置底】排除本进程窗口（对话框/托盘浮层等同属本进程，不构成"被抬起"）
    private static readonly uint OwnProcessIdAv = (uint)Environment.ProcessId;
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    // 置顶窗口（任务栏、置顶播放器等）永远在普通层之上，不参与"本窗是否被抬起"判断
    private const int WS_EX_TOPMOST_AV = 0x00000008;

    private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private static readonly IntPtr HWND_TOP_AV = new IntPtr(0);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOZORDER_AV = 0x0004;
    private const uint SWP_NOSENDCHANGING_AV = 0x0400;
    // 【★ 彻底置底】SetWindowPos 完整标志：SWP_NOOWNERZORDER/SWP_NOREPOSITION = 0x0200（同值），
    //  防止递归影响 owner 窗口/重排；对齐 ClassIsland WindowPlatformService.Bottommost 实现。
    private const uint SWP_NOOWNERZORDER_AV = 0x0200;
    private const uint SWP_NOREPOSITION_AV = 0x0200;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    // 【★ 点击穿透失效根因】WS_EX_COMPOSITED(0x02000000) 不能与点击穿透同时存在：
    //  Windows 对 GWL_EXSTYLE 的一次写入若同时含 COMPOSITED 与 TRANSPARENT，会静默丢弃这两位
    //  （实测 2026-09 Win11 / Avalonia 12.1.1 DComp 窗口：写入 LAYERED|TRANSPARENT|COMPOSITED 后
    //   读回 0x280108 —— 仅 LAYERED 生效，TRANSPARENT 与 COMPOSITED 均未落地，点击不再穿透；
    //   去掉 COMPOSITED 后同窗口读回 0x2801A8/0x82801A8，穿透成功）。
    //  该位原本按经验用于减少拖动闪烁，实际效果为零且会让鼠标穿透永远失效，故不再设置；
    //  拖动闪烁已由"z-order 条件断言 + 拖动期抑制重设"解决（见 _suppressTopmostRefreshAv）。
    private const int WS_EX_LAYERED_AV    = 0x00080000;
    private const int WS_EX_TRANSPARENT_AV = 0x00000020;   // 点击穿透：Win32 消息投递前系统跳过命中测试，直接透到下一层窗口
    // 【★ 彻底置底】WS_EX_NOACTIVATE = 0x08000000：窗口点击/拖拽不激活（不获得焦点）。
    //  置底窗口一旦被激活，Windows 会强制提升其 z-order（SetWindowPos 压回后仍会再被提升），
    //  即使每 1ms 重设也"压不住"（DispatcherTimer 1ms 实际受系统时钟分辨率 ~15.6ms 限制）。
    //  置底时加该位 → 窗口永不激活 → 永不被提升 → 真正彻底置底。
    private const int WS_EX_NOACTIVATE_AV = 0x08000000;

    // ========== 置底竞争（Z 序争夺战）防护 ==========
    //  背景：多个"主动置底"的窗口同时存在时，每个窗口向下扫描都会看到"我下方还有别的普通窗口"
    //  （即另一个置底窗口），于是各自反复 SetWindowPos(HWND_BOTTOM)，双方交替下沉、永不收敛，
    //  表现为高频闪烁。Rainmeter 官方文档对此有明确记载：同层窗口互相主动抢占会 flicker，
    //  并为此提供了 LoadOrder 做确定性排序而非互相抢占。
    //  对策（与 HugoQuickStart 同一套方案）：
    //   ① 探测时跳过 WS_EX_NOACTIVATE 窗口——它们是与本窗同类的桌面面板/覆盖层，本窗位于其上方无害；
    //   ② 周期（机会式）置底带最小间隔，限制抢占频率；
    //   ③ 窗口期内反复抢占即认定存在竞争，永久让出周期抢占（日志告警），仅保留事件驱动的必要修正。
    /// <summary>两次"机会式置底"之间的最小间隔（毫秒），用于限制争夺战频率。</summary>
    private const int OpportunisticBottomMinIntervalMsAv = 1500;

    /// <summary>置底竞争判定：窗口期内机会式置底达到该次数，即认定存在多个置底窗口在互相抢占。</summary>
    private const int BottomContentionPushThresholdAv = 4;

    /// <summary>置底竞争的统计窗口。</summary>
    private static readonly TimeSpan BottomContentionWindowAv = TimeSpan.FromSeconds(10);

    // ========== 点击穿透（WS_EX_LAYERED | WS_EX_TRANSPARENT）==========
    //  【★ 不要调用 SetLayeredWindowAttributes】2.0.4.3 曾按 ClassIsland 的做法在置上分层位后声明
    //  分层属性（alpha=255, LWA_ALPHA），结果导致 Windows 8.1 上悬浮窗完全不显示（DWM 改用"分层窗口"
    //  合成路径，而 Win8.1 上 Avalonia 的呈现（非 WinUIComposition）不向该路径提供内容 → 窗口空白不可见；
    //  Win10/11 走 DComp 视觉树仍能显示，故此前未暴露）。
    //  实测（2026-09，Avalonia 12.1.1 DComp 窗口，跨进程真实点击）证明：仅 LAYERED|TRANSPARENT 即可穿透，
    //  无需分层属性；WPF 版（Win8.1 正常）也从不调用该 API。故这里只写样式位、不声明分层属性。
    // GW_HWNDNEXT=2：z-order 中本窗口下方的下一个窗口（用于把焦点让给下层窗口）
    private const uint GW_HWNDNEXT_AV = 2;
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    // Per-Monitor V2 DPI 兜底（长期有益，保留）
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")]
    private static extern bool SetWindowDpiAwarenessContext(IntPtr hWnd, IntPtr value);
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2_AV = new IntPtr(-4);

    // ========= 用户文档 二.5 方案A（系统原生 HTCAPTION 拖拽）触发接口 =========
    // 经典"ReleaseCapture + SendMessage(WM_NCLBUTTONDOWN, HTCAPTION)"：告诉 Win32 系统现在开始一次 HTCAPTION 标题栏拖拽。
    // 系统原生处理所有坐标、DPI、跨屏、合成时序——最稳定且代码极简。
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    private const uint WM_NCLBUTTONDOWN = 0x00A1;

    // ========== 悬浮窗层级重设频率（Mode=0 OnWindowZOrderChanged）Win32 子类化 ==========
    //  检测 WM_WINDOWPOSCHANGED 中 flags & SWP_NOZORDER==0 → 触发 ApplyWindowLayer。
    //  用 SetWindowLongPtr(GWLP_WNDPROC) 子类化 + 保存委托引用防止 GC 回收。
    private const int GWLP_WNDPROC_AV = -4;
    private const uint WM_WINDOWPOSCHANGED_AV = 0x0047;
    private delegate IntPtr TopmostWndProcAv(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    // ========== 防止截图（SetWindowDisplayAffinity）==========
    //   WDA_EXCLUDEFROMCAPTURE(0x11)：Win10 2004+ 截屏/录屏结果中该窗口完全不可见（透出下方内容，非黑块）。
    //   低于 2004 不支持 0x11（API 返回失败），回退 WDA_MONITOR(0x01)：捕获中该窗口渲染为黑色矩形
    //   （内容不泄露，但形状可见），仍优于完全可捕获。
    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint dwAffinity);
    private const uint WDA_NONE_AV = 0x00000000;
    private const uint WDA_MONITOR_AV = 0x00000001;
    private const uint WDA_EXCLUDEFROMCAPTURE_AV = 0x00000011;
    private static readonly IntPtr HTCAPTION = new IntPtr(2);  // HTTRANSPARENT=-1 / HTCLIENT=1 / HTCAPTION=2
#endif

    private readonly PluginSettings _settings;
    private readonly ILogger<FloatingScheduleService> _logger;

    private Window? _window;
    private Border? _containerBorder;
    // 高级外观：窗口透明级别最近一次应用的模式（-1=未应用；避免重复设置触发平台调用）
    private int _lastTransparencyModeAv = -1;
    // 背板 API 的幂等签名：输入未变就完全不碰 DWM / 窗口着色（重复调用会让系统重新合成 → 可见闪烁）
    private (IntPtr Hwnd, int Mode, bool Dark, bool MaterialPath, bool DesktopCapture, uint Tint, double Intensity, double Corner,
        bool ClickThrough, bool PreventCapture, int Layer)? _backdropSignatureAv;
    // 高级外观：FPS 角标文本引用（每次 Build 后刷新；UpdateProgress 500ms tick 写值）
    private Avalonia.Controls.TextBlock? _currentFpsTextAv;
    private double _fpsRenderAv, _fpsNoWaitAv;
    private long _fpsLastTickMsAv;
    private int _fpsFrameCountAv;
    private IDisposable? _fpsTickSubAv;
    private Control? _rootContent;
    // 【修复：进度条有时总是满的（对齐 WPF 同一根因）】
    //  Avalonia ProgressBar 虽然不使用 WPF 的命名部件，但其自带模板的 IsVisible/IsIndeterminate 切换 +
    //   FluentAvalonia 2/3 双兼容的主题重写也偶尔出现 "Indicator Width = ActualWidth 不随 Value 重算" 的问题。
    //  与 WPF 端统一：自绘 Grid 里放 背景 Border(Stretch) + 前景 Border(Left,Width 手动写)。
    private Border? _currentProgressIndicator;       // 当前上课行进度条 —— 前景 Border
    private Layoutable? _currentProgressHost;        // 当前上课行进度条 —— 承载容器（用 ActualWidth 做基准）
    private Border? _currentBreakProgressIndicator;  // 当前课间行进度条 —— 前景
    private Layoutable? _currentBreakProgressHost;   // 当前课间行进度条 —— 承载容器
    private List<(object? ClassInfo, Subject? Subject, object LayoutItem)> _currentClassRows = new();
    private int _currentOnClassIndex = -1;
    // 【显示明天课表】本次 RefreshSchedule 是否正在展示"明天课表"（四档模式判定结果）。
    //  用于 UpdateProgress 跳过"onClass != indexValid"一致性兜底触发：明天课表不参与当前课高亮定位，
    //  _currentOnClassIndex 恒为 -1，若不跳过会在 OnClass 状态下每 500ms 误判 needRefresh 导致整表反复重建。
    private bool _showingTomorrowAv;
    private object? _currentBreakLayoutItem;        // 若 Breaking 命中则写入，UpdateProgress 计算进度用
    // 【★ 连续课间分别走进度】课间项列表（TimeType==1，按 Start 升序），RefreshSchedule 构建时从 classPlan 收集。
    //  连续课间 B1→B2→B3（首尾相接）时，课对空隙 = 总长度（进度条会走总长度）。
    //  用本列表按"now ∈ 哪个课间项的 [Start, End)"定位 → 每个课间分别走进度。
    private readonly List<object> _breakItemsAv = new();

    // 【课表分隔线·档案组件】档案中用户手动插入的"分隔线"对象（TimeType==2，StartTime==EndTime 时间点语义），
    //  按 Start 升序；RefreshSchedule 构建时从 classPlan 收集。分隔线只画在档案定义的位置（不是每个课间都画）。
    private readonly List<object> _separatorItemsAv = new();

    // 【课表行分隔线】跨两列的 3px 分隔线控件集合（每个档案分隔线组件对应一条），
    //  深色主题白色 / 浅色主题黑色；订阅 ActualThemeVariantChanged 动态更新颜色，Stop 退订防泄漏。
    private readonly List<Border> _breakSeparatorLinesAv = new();
    private EventHandler? _breakSeparatorThemeHandlerAv;

    private CancellationTokenSource? _retryCts;
    private DispatcherTimer? _timer;                      // 500ms 进度刷新（原保持不变）
    private DispatcherTimer? _hoverFadeTimer;             // 50ms 高频轮询：指针淡化判定
    private bool _allowClose = false;

    // 指针淡化去抖 + last-applied：同 WPF 端策略，50ms × FadeStableThresholdTicks(3) ≈150ms 稳定门槛
    private const int FadeStableThresholdTicksAv = 3;
    private const double FadeTargetOpacityFadedAv = 0.05;
    private const double FadeTargetOpacityNormalAv = 1.0;
    private const int FadeTransitionMsAv = 250;          // 用户要求：0.25s 过渡动画
    private int _fadeAvStableCount;
    private bool _fadeAvLastObserved;
    private bool _lastFadedApplied = false;
    private CancellationTokenSource? _fadeAvCts;   // 取消正在进行的 Opacity 过渡动画（用户切换 faded 方向或关闭淡化时立即落地）
    private object? _lessonsService;
    private object? _profileService;
    private PropertyChangedEventHandler? _settingsChangedHandler;
    private EventHandler? _themeChangedHandler;

    // 拖拽状态（重置方案A → 只保留 SizeToContent 冻结状态 + Windows hwnd 引用；其余全删）
    private SizeToContent _preDragAvSizeMode;

    // ========== 统一指针拖拽（鼠标 / 触摸 / 数位板笔 共用一套） ==========
    //  参考 UWP/WinUI 的"统一 Pointer 事件模型"：不再为每种输入设备分别写逻辑，
    //  也不再走 Win32 HTCAPTION（只支持鼠标）或 Window.BeginMoveDrag（触摸会异步抛
    //  "BeginMoveDrag Failed" 崩溃）。改为：PointerPressed 里 e.Pointer.Capture(容器) 锁定指针，
    //  PointerMoved 里按"指针屏幕像素位移"直接写 Window.Position，PointerReleased / PointerCaptureLost 收尾。
    //  Avalonia 的鼠标/触摸/笔都会触发同一套 PointerXxx 路由事件，故一套代码即可同时支持三种设备。
    //
    //  坐标：Window.Position 与 PointToScreen 均为物理像素；用 PointToScreen(e.GetPosition(_window))
    //  取指针真实屏幕像素位置（该值与窗口自身位置无关，见 PointerMoved 推导），位移 = 当前屏幕位 - 按下屏幕位，
    //  叠加到按下时的窗口位置即得新位置。全程以"按下瞬间"为基准做绝对位移，避免增量累加漂移与 DPI 反馈回环。
    private bool _dragActiveAv;
    private IPointer? _dragPointerAv;
    private PixelPoint _dragStartScreenPxAv;    // 按下瞬间指针的屏幕物理像素位置
    private PixelPoint _dragStartWindowPxAv;    // 按下瞬间窗口位置（物理像素）
    // 【拖动 CPU 优化】触摸/笔的 PointerMoved 可达 120~240Hz，每事件写 Window.Position 会触发
    //  布局+合成，CPU 占用高。节流到 ~60fps（16ms）；节流丢弃的尾帧在 Released 时补应用一次，
    //  保证窗口最终停在指针松开位置。
    private long _lastDragMoveTsAv;             // 上次实际应用位置的 Stopwatch 时间戳（高精度）
    private double _dragThrottleMsAv = 1000.0 / 60.0 * 0.5;   // 位置提交节流阈值（显示帧间隔的一半；60Hz→8.3ms，高刷按刷新率）
    private PixelRect? _dragScreenBoundsAv;     // 间隔计算所依据的屏幕（换屏时重算刷新率）
    private PixelPoint _dragPendingPosAv;       // 被节流丢弃的"最新目标位置"（Released 时补应用）
    private bool _dragPendingValidAv;
    // 【修复：触摸拖动后桌面图标/悬浮窗严重闪烁】
    //   根因：拖动时每 ~16ms _window.Position 移动带 WS_EX_LAYERED 的窗口，同时
    //   _topmostRefreshTimerAv（50ms/1ms 定时）频繁 SetWindowPos(HWND_TOPMOST/BOTTOM) 重设 z-order，
    //   两者在 DWM 桌面合成上争抢 → explorer 反复重绘桌面 → 悬浮窗与桌面图标一起闪烁。
    //   修复：拖动期间抑制 z-order/exstyle 重设（_suppressTopmostRefreshAv=true 时 ApplyWindowLayer 直接跳过），
    //   结束拖拽（EndDragAv）再恢复重设一次。系统移动窗口自身会保持其所在层，拖动这短暂时间不重设 z-order 无副作用。
    private bool _suppressTopmostRefreshAv;

    // ========== 果冻效果（拖动横向拉伸 + 松手弹簧回弹） ==========
    //  数学复用 Shared/FloatingSchedule/FloatScheduleJelly（与独立子进程同一份实现）；
    //  这里只负责 Avalonia 侧的 RenderTransform 与回弹定时器，变换挂在 _containerBorder 上
    //  （该 Border 是窗口根内容，全文件仅课间行控件用过 TranslateTransform，根内容变换未被占用）。
    private readonly FloatScheduleJelly _jelly = new();
    //  【Avalonia 12 线程亲和】ScaleTransform 不能写成字段初始化器：DI 建本服务时可能不在 UI 线程上，
    //  而 Avalonia 12 起 AvaloniaObject 在构造瞬间绑定"当时线程的 Dispatcher"（11.x 无此亲和），
    //  之后在 UI 线程写 ScaleX 就会抛
    //  "The calling thread cannot access this object because a different thread owns it"
    //  （表现为调「高级外观 → 边框」等触发材质/果冻重建的设置时插件被宿主自动禁用）。
    //  改为首次用到时在 UI 线程懒创建（本类全部使用点都在 UI 线程）。
    private ScaleTransform? _jellyScaleAv;
    private ScaleTransform JellyScaleAv
    {
        get
        {
            if (_jellyScaleAv == null)
            {
                // 极端情况（非 UI 线程首访）：先切回 UI 线程再创建，避免把错误线程记成亲和线程
                if (!Dispatcher.UIThread.CheckAccess())
                    return Dispatcher.UIThread.Invoke(() => JellyScaleAv);
                _jellyScaleAv = new ScaleTransform(1, 1);
            }
            return _jellyScaleAv;
        }
    }
    private DispatcherTimer? _jellyTimer;    // 松手回弹的 144Hz 步进定时器（Render 优先级，赶在渲染前写入比例）
    private long _jellyLastTs;               // 上一次 OnDrag 的 Stopwatch 时间戳（0=本次拖动首个移动帧）
    // ===== 【果冻：窗口尺寸跟随形变】=====
    // 旧做法是"窗口尺寸固定 + 只缩放内容"：拉伸时内容被窗口裁边、过冲压缩时底部露出没有折射的空白。
    // 新做法是让整块玻璃（折射层/圆角/描边）一起变形：起拖时冻结内容尺寸作基准，每帧按量化比例改窗口尺寸。
    private Size _jellyBaseDipAv;                              // 基准窗口客户区尺寸（DIP，也是冻结后的内容尺寸）
    private PixelPoint _jellyAnchorPxAv;                       // 与"比例=1"对应的窗口左上角（中心锚定的基准）
    private double _jellyAppliedSxAv = 1, _jellyAppliedSyAv = 1; // 已落到窗口上的量化比例（避免每帧改尺寸重建采样缓冲）
    private PixelPoint _jellyAppliedPosAv;
    private bool _jellyAppliedPosValidAv;
    private bool _jellySizingAv;                               // 是否处于"窗口跟随形变"状态（含松手回弹）
    private double _jellyPreMinWidthAv, _jellyPreMaxWidthAv;   // 形变期间临时放宽的窗口宽度限制
    private HorizontalAlignment _jellyPreHAlignAv;
    private VerticalAlignment _jellyPreVAlignAv;

    // ========== 贴边自动隐藏（FloatingScheduleEdgeHide） ==========
    //  窗口贴近任一屏幕边缘 <1px → 沿该边滑出屏幕，只保留约 6px 可见条（需真正贴到边才隐藏）；
    //  光标进入可见条 → 200ms 平移滑回原位；光标离开且仍贴边 → 再滑回隐藏。
    //  仅改 Position，不动 z-order / 扩展样式，与 WS_EX_NOACTIVATE 置底模式和点击穿透共存。
    private const int EdgeHideThresholdAv = 1;      // 判定"贴边"的距离阈值（设备像素）
    private const int EdgeHideVisibleStripAv = 6;   // 隐藏后保留的可见条宽度（设备像素）
    private const int EdgeHideAnimMsAv = 200;       // 滑入/滑出动画时长
    private const int EdgeHideEvalDelayMsAv = 250;  // PositionChanged 防抖：拖拽过程中位置持续变化，停止 250ms 后才评估贴边
    private bool _edgeDockedAv;                     // 已贴边（记录原始位置，等待滑出/已滑出/已滑回 循环中）
    private bool _edgeHiddenAv;                     // 当前处于"滑出隐藏"状态
    private bool _edgeAnimatingAv;                  // 滑入/滑出动画进行中（期间 PositionChanged 不持久化、不重复评估）
    private string? _edgeSideAv;                    // 贴靠的边："left"/"right"/"top"/"bottom"
    private PixelPoint _edgeDockedPosAv;            // 贴边前的原始位置（滑回目标）
    private PixelPoint _edgeHiddenPosAv;            // 滑出隐藏后的目标位置
    private CancellationTokenSource? _edgeEvalCtsAv;    // 取消防抖中的延迟评估
    private CancellationTokenSource? _backdropCornerRebuildCtsAv;   // 圆角变化 → 重建窗口/子进程的防抖
    private double _windowBackdropCornerRadiusAv = -1;   // 当前进程内窗口创建时使用的背板裁剪半径
    // 【贴边滑移动画·帧率优化】原 async Task.Delay(16) 循环：Task.Delay 受系统时钟分辨率（~15.6ms）影响，
    //  实际帧距 ≈ 16+15.6 ≈ 32ms → 仅 ~30fps 且续体调度有抖动。改用 DispatcherPriority.Render 的
    //  DispatcherTimer（Avalonia 官方动画同款模式）：每个渲染帧 Tick 一次，与 DWM 合成节拍对齐 → 满帧率平滑滑动。
    private DispatcherTimer? _edgeSlideTimerAv;
    private PixelPoint _edgeAnimFromAv;
    private PixelPoint _edgeAnimTargetAv;
    private bool _edgeAnimWillHideAv;
    private long _edgeAnimStartTicksAv;
    // 【贴边隐藏延迟】判定贴边后，等待 FloatingScheduleEdgeHideDelay 秒再滑出隐藏（给用户移开光标的时间）。
    private CancellationTokenSource? _edgeSlideOutDelayCtsAv;   // 取消"延迟滑出隐藏"等待
    private bool _edgeSlideOutPendingAv;                        // 是否已安排一次延迟滑出（防 50ms 轮询重复调度）

    // ========== 课间行 ENTER / EXIT 动画（Avalonia 端，严格与 WPF 端对齐 250ms + TranslateY±24 + CubicEase）==========
    private const int BreakRowAnimationMsAv = 250;
    private const double BreakRowEnterTranslatePxAv = -24.0;
    private const double BreakRowExitTranslatePxAv = 24.0;
    private bool _wasBreakLastTickAv;
    private bool _breakRowExitAnimatingAv;
    private int _breakRowExitPendingStateCode = -1;
    private long _breakRowExitPendingBreakStart = -1;
    private long _breakRowExitPendingBreakEnd = -1;
    private CancellationTokenSource? _breakRowExitCtsAv;
    // 【新增】ENTER 动画专用 CTS：与 EXIT CTS 对称，防止"连续 RefreshSchedule 重建/EXIT 清理/5s 硬清理/DebugTime 清理"
    //        路径下，旧 FireEnter 动画还在异步等待执行（DispatcherPriority.Loaded Post）→ 拿到的控件是"前一次 RefreshSchedule
    //        构建的旧 UI，已被新 RefreshSchedule 替换出 Children，但 AnimateBreakRowEnterAv 起点 Opacity=0 + TT.Y=-24
    //        会先写旧控件本地值 → Avalonia 动画优先级会覆盖同控件后续 Write → 用户看到「课间先正常 0.5-1s 再向上位移 24px 淡入」。
    // 保证：RefreshSchedule #N 开始前，任何 RefreshSchedule #<N 排队的 ENTER CTS 被 Cancel → AnimateBreakRowEnterAv
    //      开头 ct.ThrowIfCancellationRequested 会抛 OperationCanceled → Finish 兜底写 Y=0/Opacity=1，控件不残留 Y=-24。
    private CancellationTokenSource? _breakRowEnterCtsAv;
    /// <summary>本次 RefreshSchedule 是否构建了课间行（原 List&lt;Control&gt; 视觉单元登记，动画删除后仅保留状态机语义）。</summary>
    private bool _builtBreakRowAv;

    // ========== 调试时间即时刷新（响应宿主 SettingsService.DebugTimeOffsetSeconds / TimeOffsetSeconds 变化）==========
    //  兜底：上次 RefreshSchedule 成功构建课表时的 Date。用于 500ms Tick 中检测"日期跳变"（跨天调试）但 PropertyChanged 丢失场景。
    //  初始值 = MinValue：首次启动不触发"dateChanged 强制 Refresh"（否则 sentinel=-1 已经会 Refresh，重复调浪费）。
    private DateTime _lastRefreshDate = DateTime.MinValue;
    // 宿主 SettingsService：反射 IAppHost.GetService<SettingsService>() 结果。Stop/关闭开关必须 Detach，防止插件被 SettingsService（宿主 singleton）强引用滞留内存。
    private object? _hostSettingsServiceAv;
    // 宿主 SettingsService.Settings（object 而非 INotifyPropertyChanged：隐藏规则只需要"能反射取属性"，
    //  是否实现 INPC 只影响调试时间的即时刷新，不应因此让隐藏规则整体失效）。
    private object? _hostSettingsObjAv;
    // INPC 源单独保存，供调试时间订阅 / 退订使用
    private System.ComponentModel.INotifyPropertyChanged? _hostSettingsNpcAv;
    private PropertyChangedEventHandler? _hostSettingsChangedHandlerAv;
    // 解析失败只告警一次，避免 500ms 轮询路径刷日志
    private bool _hostSettingsResolveWarnedAv;

    // ========== 悬浮窗隐藏（时间表悬浮窗"隐藏悬浮窗"功能）==========
    //  模式（FloatingScheduleHideMode）：FollowHost=0 跟随主界面隐藏规则；Basic=1 基础模式；
    //    Advanced=2 高级模式(复用宿主规则集)；Never=3 从不隐藏。检测走反射/宿主 DI，异常时保守"不隐藏"。
    private Avalonia.Controls.Window? _hostMainWndAv;      // 缓存宿主主窗口（解析失败→"跟随"时不遮蔽）
    private object? _hostRulesetServiceAv;                 // 缓存宿主 IRulesetService 实例
    // 【与主界面同步起播】宿主主界面内容根的"目标可见性"读取器（ClassIsland.MainWindow.GetIsContentVisibleRequested）。
    //  宿主隐藏主界面是 250ms 过场动画，GridRoot.IsVisible 要等动画结束才翻转；目标可见性在动画起播瞬间就翻转，
    //  用它判定可让悬浮窗与主界面同刻起播（否则最多滞后 250ms + 轮询间隔）。
    private Type? _hostContentVisibleGetterOwnerAv;        // 已解析该读取器的窗口类型（窗口类型变化时重新解析）
    private MethodInfo? _hostContentVisibleGetterAv;
    // FollowHost 默认档每 50ms 检测一次，宿主内容根（GridRoot）在窗口生命周期内不变，
    // 缓存可避免每秒约 20 次整棵宿主视觉树遍历；缓存项脱离该窗口视觉树时自动重解析。
    private Avalonia.Controls.Window? _hostContentRootWndAv;
    private Avalonia.Controls.Control? _hostContentRootAv;

    // ========== 隐藏/显示过渡动画（对齐 ClassIsland 主界面 MainWindow.VisibilityAnimation）==========
    //  对齐 ClassIsland 的部分：时长 250ms（进出场一致）；入场缓动 cubic-bezier(0.25, 1, 0.5, 1)（减速，先快后慢）、
    //    出场缓动 cubic-bezier(0.4, 0, 1, 1)（加速，先慢后快）；内容透明度同时 0↔1；
    //    动画结束后才真正 Hide()；打断（规则反复翻转）时从**当前进度**重新补间（隐式动画语义），天然平滑。
    //  运动方式（本插件差异）：**窗口整体向上滑到屏幕顶端之外**，而不是仅在窗口内平移内容——
    //    窗口会把内容裁剪在自身边界内，只平移内容只会"原地消失"，无法产生"滑到屏幕顶端再滑出"的效果。
    private static readonly TimeSpan HideShowDurationAv = TimeSpan.FromMilliseconds(250);
    private static readonly Easing HideShowEntranceEasingAv = Easing.Parse("0.25, 1, 0.5, 1");
    private static readonly Easing HideShowExitEasingAv = Easing.Parse("0.4, 0, 1, 1");
    private const double HideShowDistanceExtraAv = 1.0;   // 与 ClassIsland 一致：额外 +1 余量，确保完全滑出
    private bool _hideAnimActiveAv;              // 过渡动画进行中
    private bool _hideAnimTargetHiddenAv;        // 动画目标：true=隐藏（结束后 Hide）
    private bool _hiddenByAnimAv;                // 当前隐藏态由该动画造成（再次显示时需播入场动画）
    private double _hideAnimProgressAv;          // 当前进度：0=完全可见，1=完全滑出屏幕顶端
    private double _hideAnimFromAv;
    private double _hideAnimTargetAv;
    private long _hideAnimStartTicksAv;
    private int _hideAnimDurationMsAv;
    private Easing? _hideAnimEasingAv;
    private Vector _hideAnimDeltaAv;             // 完全滑出屏幕顶端所需的 Y 位移增量（负值）
    private PixelPoint? _hideAnimBasePosAv;      // 本次过渡的基准位置（用户放置位）
    private DispatcherTimer? _hideAnimTimerAv;
    // 【动画打断的检测频率】500ms Tick 远慢于 250ms 过渡动画，规则变动会漏掉、只能"播完再放下一个"。
    //  故动画进行中以 50ms 频率重评；独立进程模式下动画在子进程，插件侧改为"可见性刚变化后的窗口期"内高频重评。
    private const int HideAnimInterruptWindowMsAv = 1000;
    private bool _lastSentVisibleAv = true;          // 独立进程模式：最近一次下发的可见性（用于识别变化时刻）
    private long _lastVisibleChangeTicksAv;

    // ========== 悬浮窗层级重设频率 4 模式（Avalonia 端）==========
    //   0 OnWindowZOrderChanged → Win32 子类化 WM_WINDOWPOSCHANGED（非 Windows 退化 Mode 1）
    //   1 OnForegroundWindowChanged → 反射宿主 IWindowPlatformService.ForegroundWindowChanged
    //   2 Every50Ms / 3 Every1Ms → DispatcherTimer
    private DispatcherTimer? _topmostRefreshTimerAv;
    private object? _windowPlatformServiceAv;                // Mode 1：宿主 IWindowPlatformService/IWindowRuleService 实例，Detach 需 -= 事件/Unregister
    private Delegate? _foregroundWindowChangedHandlerAv;     // Mode 1：实际 EventHandler<FWCEA>，保存为 Delegate 以便反射 -=
    // ForegroundWindowChanged 订阅方式：0 = IWindowRuleService.ForegroundWindowChanged event；1 = IWindowPlatformService.Register/Unregister 方法
    private int _fgSubModeAv = 0;
    private System.Reflection.MethodInfo? _fgUnregisterMethodAv;   // 方式 1：UnregisterForegroundWindowChangedEvent 方法，Detach 时调用
    // Mode 0（Win32 子类化）：保存旧 WndProc、子类化 hwnd、以及 WndProc 委托引用（防止 GC 回收导致 CallbackOnCollectedDelegate）
    private IntPtr _topmostOldWndProcAv = IntPtr.Zero;
    private IntPtr _topmostHookedHwndAv = IntPtr.Zero;
    private TopmostWndProcAv? _topmostWndProcDelegateAv;
    // 【鼠标穿透样式被 Avalonia 覆盖】Avalonia Win32 后端在窗口显示/属性变化（Show 流程 forceChanges、
    //  ShowInTaskbar/Decorations/WindowState/Resizable）时会用内部值整体重写 GWL_EXSTYLE，外部 SetWindowLong
    //  加的 WS_EX_LAYERED/TRANSPARENT/TOOLWINDOW/NOACTIVATE 会被抹掉（实测 exStyle 0x82801A8 → 0x200108）。
    //  两道防线：
    //   1) WindowStylesCallback 注入（主）：反编译确认 Avalonia 每次重写前都会调用该回调并把返回值写回保存，
    //      样式位因此不会丢失；字段保存委托引用防 GC，hwnd 用于窗口重建后的幂等重挂；
    //   2) Activated 自愈（备）：若样式仍被抹掉，用户第一次点击会命中并激活窗口，此时立即重新应用并把焦点
    //      让给下层窗口（对齐 ClassIsland MainWindow.OnActivated；官方注释指出在属性变化回调里写样式会
    //      死循环/栈溢出，故不拦截属性变化）。此外置顶/置底定时器 Tick 的 ApplyExStylesAv 亦持续补写。
    private Delegate? _avWindowStylesCallbackAv;
    private IntPtr _avStylesHookedHwndAv = IntPtr.Zero;
    // Mode 0/1/2/3 当前激活模式（便于 Detach 时判定走哪路清理，避免误清理）
    private FloatingTopmostRefreshMode _currentTopmostModeAv = (FloatingTopmostRefreshMode)(-1);
    // 【修复 Issue 1】ApplyWindowLayer 重入计数器：防止 Mode 0 WndProc 钩子"自己 Apply→SetWindowPos→WM_WINDOWPOSCHANGED→Post Apply" 无限死循环
    //  >0 表示当前调用栈在 ApplyWindowLayer 内部；Mode 0 WndProc 检测到 >0 时抑制 Post。
    private int _inApplyWindowLayerAv = 0;
    // 【置底竞争防护】最近一次"机会式置底"时间戳（Environment.TickCount64），用于限制抢占频率。
    private long _lastOpportunisticPushTickAv;
    // 【置底竞争防护】已让出：不再由周期定时器抢占 Z 序，只保留事件驱动的必要修正。
    private bool _bottomContentionYieldedAv;
    // 【置底竞争防护】统计窗口期内的机会式置底时间戳，用于判定是否存在置底竞争。
    private readonly Queue<long> _opportunisticPushTicksAv = new();

    // ========== 随机窗口名（FloatingScheduleRandomTitle，参考 ClassIslandHide）==========
    //   开启：窗口标题改为随机字符串（防学校弹窗拦截工具按标题识别拦截）；
    //   增强随机模式：每 1s DispatcherTimer 重新随机一次标题。
    //   关闭：恢复默认标题。
    private const string FloatingDefaultTitleAv = "AdvancedTimeIsland FloatingSchedule";
    private DispatcherTimer? _randomTitleTimerAv;

    // ========== 5s 全量同步硬兜底（用户方案：每 5s 检查一次当前时间表状态并同步）==========
    //  策略（对齐 Experience 1279696 "双定时器分层"思想）：复用现有 500ms 轻量 Timer，
    //   - 500ms Tick：只更新进度条 ratio + 常规 state/breakTicks/date 变化检测（高频、轻量）
    //   - 每 10 Tick = 5s：额外跑一次"完整 SDK 状态一致性校验"（全量比对 CurrentState + LayoutItem + Date + 高亮行 Start/End）
    //     → 不一致就强制 RefreshSchedule（解决极罕见的"PropertyChanged 丢失 + Date 没变 + state/breakTicks 恰好相同但 UI 错位"的一致性黑洞）
    private const int HardSyncTickIntervalAv = 10;   // 500ms * 10 = 5 秒
    private int _hardSyncTickCounterAv = 0;
    // 【★ 防止截图周期重设兜底（参考 ClassIsland 主窗口 WindowFeatures.Private 的重设保证机制）】
    //  ClassIsland 在窗口 Activated 事件与设置变更时重设 SetWindowDisplayAffinity；悬浮窗 ShowActivated=false
    //  收不到 Activated 事件，故复用 500ms Tick 每 10 次 = 5s 无条件重设一次，防止系统事件
    //  （休眠唤醒/显示器切换/DWM 重启等）后 affinity 被静默清除导致截屏泄露。
    private const int PreventCaptureRecheckIntervalAv = 10;   // 500ms * 10 = 5 秒
    private int _preventCaptureRecheckTickAv = 0;
    // 【★ 时间跳变 → 进度条立即更新兜底】上次 UpdateProgress Tick 的 now（用于检测跳变 >2s → 立即强制刷新，
    //  覆盖"宿主 Settings.PropertyChanged 事件丢失导致 OnHostSettingsDebugTimeChanged 未触发、进度条只能等 5s 硬刷新"的场景）
    private DateTime _lastTickNowAv = DateTime.MinValue;
    // 宿主 OnHostSettingsDebugTimeChanged 最近一次刷新的 TickCount（UpdateProgress 跳变检测据此跳过，避免与宿主刷新重复重建闪 0）
    private long _lastHostTimeChangeRefreshTicksAv = long.MinValue;
    // 【★ 连续课间即时切换】SDK 课间 item 超时容忍（真实 now > SDK item.End + 此值 → 视为 SDK 滞后，改用真实时间空隙定位）
    private const double EndOverrunToleranceSecAv = 0.05;

    public FloatingScheduleService(PluginSettings settings, ILogger<FloatingScheduleService> logger,
        FloatScheduleHostProcessService? hostProcess = null)
    {
        _settings = settings;
        _logger = logger;
        _hostProcess = hostProcess;
    }

    // ===================== 独立进程模式 =====================
    //  两个层级的模式判定：
    //   IndependentRequested = 开关开 + Windows + 未失败：为 true 时进程内悬浮窗必须"立即禁用"
    //     （不创建、不显示、已存在的马上关闭），不论子进程是否已连接——这是用户需求，也避免
    //     两个悬浮窗并存与 500ms Tick 反复 ShowWindow 造成行为紊乱。
    //   IndependentActive = IndependentRequested + 子进程已连接：渲染汇（RefreshSchedule 的模型
    //     出口）从进程内控件切换到管道推送。
    private readonly FloatScheduleHostProcessService? _hostProcess;
    private bool IndependentRequested => _hostProcess?.ShouldUseIndependent() == true;
    private bool IndependentActive => IndependentRequested && _hostProcess!.IsChildConnected;

    // ===================== SDK API 兼容反射辅助方法 =====================
    private static TimeSpan ReflectGetStartTime(object item)
    {
        if (item == null) return TimeSpan.Zero;
        var t = item.GetType();
        var pi = ReflectionCache.GetProperty(t, "StartTime");
        if (pi != null && pi.PropertyType == typeof(TimeSpan))
        {
            var v = pi.GetValue(item);
            if (v != null) return (TimeSpan)v;
        }
        var pi2 = ReflectionCache.GetProperty(t, "StartSecond");
        if (pi2 != null && int.TryParse(pi2.GetValue(item)?.ToString(), out var sec))
            return TimeSpan.FromSeconds(sec);
        return TimeSpan.Zero;
    }

    private static TimeSpan ReflectGetEndTime(object item)
    {
        if (item == null) return TimeSpan.Zero;
        var t = item.GetType();
        var pi = ReflectionCache.GetProperty(t, "EndTime");
        if (pi != null && pi.PropertyType == typeof(TimeSpan))
        {
            var v = pi.GetValue(item);
            if (v != null) return (TimeSpan)v;
        }
        var pi2 = ReflectionCache.GetProperty(t, "EndSecond");
        if (pi2 != null && int.TryParse(pi2.GetValue(item)?.ToString(), out var sec))
            return TimeSpan.FromSeconds(sec);
        return TimeSpan.Zero;
    }

    // 【★ 连续课间即时切换】用真实时间 now 定位"当前课间空隙"（相邻课对之间，now ∈ [C_i.End, C_{i+1}.Start)）
    //  返回前一课索引 i（在其后插入课间行）；找不到返回 -1。out 返回空隙时间区间。
    private int FindBreakGapIndexByRealTimeAv(TimeSpan now, out TimeSpan gapStart, out TimeSpan gapEnd)
    {
        gapStart = default;
        gapEnd = default;
        for (int i = 0; i < _currentClassRows.Count - 1; i++)
        {
            var cEnd = ReflectGetEndTime(_currentClassRows[i].LayoutItem);
            var cNextStart = ReflectGetStartTime(_currentClassRows[i + 1].LayoutItem);
            // 左闭右开：now ∈ [C_i.End, C_{i+1}.Start) 视为处于这两节课之间的课间
            if (now >= cEnd && now < cNextStart)
            {
                gapStart = cEnd;
                gapEnd = cNextStart;
                return i;
            }
        }
        return -1;
    }

    // 【★ 连续课间分别走进度】用真实时间 now 在 _breakItemsAv 中定位"now ∈ [Start, End)"的课间项。
    //  连续课间 B1→B2→B3（首尾相接）各自独立区间 → 每个课间分别走进度（而非课对空隙总长度）。
    //  返回命中的课间项；找不到返回 null。out 返回该课间项的时间区间。
    private object? FindBreakItemByRealTimeAv(TimeSpan now, out TimeSpan bs, out TimeSpan be)
    {
        bs = default;
        be = default;
        foreach (var b in _breakItemsAv)
        {
            var st = ReflectGetStartTime(b);
            var ed = ReflectGetEndTime(b);
            // 左闭右开：边界点（now == 课间 End）归属下一段，保证 B1→B2 无缝切到 B2
            if (now >= st && now < ed)
            {
                bs = st;
                be = ed;
                return b;
            }
        }
        return null;
    }

    // 【★ 时间跳变/连续上课 高亮定位】用真实时间 now 在 _currentClassRows 中定位"now ∈ [Start, End)"的课行索引；找不到返回 -1
    //  左闭右开：边界点（now == 某课 End）归属下一段，保证 C1.End == C2.Start 的连续课无缝切到 C2。
    //  用途：RefreshSchedule 高亮行主选（含插件/调试时间偏移，反映"插件当前时间应上的课"），
    //        时间跳变（改调试偏移/插件 TimeOffsetSeconds）时 SDK 不反映插件时间 → 必须用真实时间定位，
    //        否则进度条会按 SDK 旧课继承旧进度；SDK 匹配仅作兜底（真实时间定位失败时）。
    private int FindClassIndexByRealTimeAv(TimeSpan now)
    {
        for (int i = 0; i < _currentClassRows.Count; i++)
        {
            var st = ReflectGetStartTime(_currentClassRows[i].LayoutItem);
            var ed = ReflectGetEndTime(_currentClassRows[i].LayoutItem);
            if (now >= st && now < ed) return i;
        }
        return -1;
    }

    // 【★ 悬浮窗时间跟随 ClassIsland（便于调试）】
    //  时间基准直接取宿主 ExactTimeService.GetCurrentLocalDateTime()：
    //    - 包含宿主调试偏移 DebugTimeOffsetSeconds（用户在 ClassIsland 调试页调时间 → 悬浮窗课表/进度条即时反映）
    //    - 包含宿主 TimeOffsetSeconds（时钟页全局偏移）
    //  插件已移除独立的 NTP 同步与插件时间偏移，DefaultTimeBase 与悬浮窗时间同源，
    //    不会再与 ClassIsland 调试时间产生偏差。
    private DateTime GetClassIslandNow()
    {
        try
        {
            var tbs = TimeBaseService.Instance;
            if (tbs != null) return tbs.GetClassIslandTime();
        }
        catch { /* ignore */ }
        return DateTime.Now;
    }

    private static int ReflectGetTimeType(object item)
    {
        if (item == null) return -1;
        var pi = ReflectionCache.GetProperty(item.GetType(), "TimeType");
        if (pi != null && pi.PropertyType == typeof(int))
            return (int)(pi.GetValue(item) ?? 0);
        return 0;
    }

    private static string ReflectGetBreakNameText(object item)
    {
        if (item == null) return "课间休息";
        try
        {
            var pi = ReflectionCache.GetProperty(item.GetType(), "BreakNameText");
            if (pi != null && pi.GetValue(item) is string s && !string.IsNullOrEmpty(s)) return s;
        }
        catch { /* ignore */ }
        try
        {
            var pi = ReflectionCache.GetProperty(item.GetType(), "BreakName");
            if (pi != null && pi.GetValue(item) is string s && !string.IsNullOrEmpty(s)) return s;
        }
        catch { /* ignore */ }
        return "课间休息";
    }

    private static Dictionary<Guid, Subject> ReflectBuildSubjectsMap(object? subjectsDict)
    {
        var result = new Dictionary<Guid, Subject>();
        if (subjectsDict == null) return result;
        if (subjectsDict is not IEnumerable enumerable) return result;
        foreach (var kv in enumerable)
        {
            if (kv == null) continue;
            var kvt = kv.GetType();
            var keyP = ReflectionCache.GetProperty(kvt, "Key");
            var valP = ReflectionCache.GetProperty(kvt, "Value");
            if (keyP == null || valP == null) continue;
            var rawKey = keyP.GetValue(kv);
            var val = valP.GetValue(kv) as Subject;
            if (val == null) continue;
            if (rawKey is Guid g) result[g] = val;
            else if (Guid.TryParse(rawKey?.ToString(), out var parsed)) result[parsed] = val;
        }
        return result;
    }

    private static ArrayList ReflectGetValidTimeLayoutItems(object? classPlan)
    {
        var list = new ArrayList();
        if (classPlan == null) return list;
        var pi = ReflectionCache.GetProperty(classPlan.GetType(), "ValidTimeLayoutItems");
        if (pi == null) return list;
        if (pi.GetValue(classPlan) is IEnumerable en)
        {
            foreach (var x in en) list.Add(x);
        }
        return list;
    }

    private static IList ReflectGetClasses(object? classPlan)
    {
        if (classPlan == null) return Array.Empty<object>();
        var pi = ReflectionCache.GetProperty(classPlan.GetType(), "Classes");
        if (pi == null) return Array.Empty<object>();
        var v = pi.GetValue(classPlan);
        if (v is IList list) return list;
        if (v is IEnumerable en)
        {
            var al = new ArrayList();
            foreach (var x in en) al.Add(x);
            return al;
        }
        return Array.Empty<object>();
    }

    private static Guid ReflectGetSubjectId(object? classInfo)
    {
        if (classInfo == null) return Guid.Empty;
        var pi = ReflectionCache.GetProperty(classInfo.GetType(), "SubjectId");
        if (pi == null) return Guid.Empty;
        var v = pi.GetValue(classInfo);
        if (v is Guid g) return g;
        if (Guid.TryParse(v?.ToString(), out var parsed)) return parsed;
        return Guid.Empty;
    }

    private static bool ReflectGetIsEnabled(object? classInfo)
    {
        if (classInfo == null) return false;
        var pi = ReflectionCache.GetProperty(classInfo.GetType(), "IsEnabled");
        if (pi != null && pi.PropertyType == typeof(bool))
            return (bool)(pi.GetValue(classInfo) ?? true);
        return true;
    }

    private static object? ReflectGetCurLayoutItemOfClass(object? classInfo)
    {
        if (classInfo == null) return null;
        return ReflectionCache.GetProperty(classInfo.GetType(), "CurrentTimeLayoutItem")?.GetValue(classInfo);
    }

    private static object? ReflectProp(object? target, string propName)
    {
        if (target == null) return null;
        return ReflectionCache.GetProperty(target.GetType(), propName)?.GetValue(target);
    }

    private static string FormatHhMm(TimeSpan ts) => $"{ts.Hours:D2}:{ts.Minutes:D2}";

    // 反射宿主服务类型查找（仿 FontSizeSyncService 模式）
    // internal：供设置窗口等复用（如 FA3 端经 IUriNavigationService 跳转宿主档案学科编辑页）
    internal static Type? FindHostServiceType(string typeName)
    {
        try
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var asm in assemblies)
            {
                if (asm.GetName().Name == "ClassIsland" || asm.GetName().Name?.StartsWith("ClassIsland") == true)
                {
                    var t = asm.GetType(typeName);
                    if (t != null) return t;
                }
            }
            foreach (var asm in assemblies)
            {
                var t = asm.GetType(typeName);
                if (t != null) return t;
            }
        }
        catch { }
        return null;
    }

    private static object? InvokeGeneric(object? instance, string methodName, params object[] args)
    {
        if (instance == null) return null;
        try
        {
            // 【修复：同名重载导致解析歧义】
            //  宿主 ILessonsService.GetClassPlanByDate 同时存在 GetClassPlanByDate(DateTime)
            //  与 GetClassPlanByDate(DateTime, out Guid?) 两个公开重载。
            //  旧实现直接 GetMethod(name, flags) 会抛 AmbiguousMatchException（被 catch 吞成 null），
            //  导致"取明天课表"永远返回 null → 明天有课也被显示为"明天没有课程"。
            //  改为：先按实参类型逐个匹配同名同参数个数的重载，再 Invoke。
            var type = instance.GetType();
            MethodInfo? mi = null;
            foreach (var m in type.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (m.Name != methodName || m.GetParameters().Length != args.Length) continue;
                var ps = m.GetParameters();
                bool matched = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    var pt = ps[i].ParameterType;
                    if (pt.IsByRef) pt = pt.GetElementType() ?? pt;
                    if (args[i] == null) continue;                // null 实参不参与类型判定
                    if (!pt.IsInstanceOfType(args[i])) { matched = false; break; }
                }
                if (matched) { mi = m; break; }
            }
            if (mi == null) return null;
            return mi.Invoke(instance, args);
        }
        catch { return null; }
    }

    // ===================== IHostedService =====================
    // 【启动必须不依赖 StartAsync 被调用】0=尚未启动，1=已启动；StartAsync 与 EnsureStartedFallbackAv 竞争，
    //  只有先到者真正执行 StartCoreAv。原因见 EnsureStartedFallbackAv 注释（Win8.1 上实测的"静默不显示"）。
    private int _startInvokedAv;

    /// <summary>宿主启动流程是否已调用过 StartAsync（含兜底启动），供启动兜底判定是否仍需救援。</summary>
    public bool IsStarted => Volatile.Read(ref _startInvokedAv) == 1;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (System.Threading.Interlocked.Exchange(ref _startInvokedAv, 1) == 1) return Task.CompletedTask;
        StartCoreAv(cancellationToken);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 启动兜底：ClassIsland 用 Generic Host 启动，<c>Host.StartAsync()</c> 按 IHostedService 注册顺序依次 await，
    /// <b>任一服务抛异常即中止后续启动</b>（首个异常被 Host 记为 "Hosting failed to start" 后重新抛出，宿主不 await 该调用）。
    /// 实测（2026-09，Windows 8.1 + ClassIsland 2.1.0.1）：其它插件（如 MediaIsland，其依赖的 Windows.Media.Control
    /// 在 Win8.1 上不存在，抛 COMException 0x80040111）启动失败后，注册在它之后的插件宿主服务全部不会启动——
    /// 本服务 StartAsync 永不执行 → 悬浮窗从不创建 → 表现为"悬浮时间表不显示"且日志中无任何本插件报错。
    /// 注册顺序由 ClassIsland 按插件加载顺序决定，用户安装/更新插件即可能改变，故不能依赖顺序。
    /// 由 Plugin.Initialize 延迟调用本方法补齐启动；幂等（宿主已正常启动则直接返回）。
    /// </summary>
    public void EnsureStartedFallbackAv()
    {
        if (System.Threading.Interlocked.Exchange(ref _startInvokedAv, 1) == 1) return;
        _logger.LogWarning("宿主未启动本服务（Host.StartAsync 可能被其它插件的 IHostedService 异常中断），改用兜底启动悬浮时间表");
        StartCoreAv(CancellationToken.None);
    }

    private void StartCoreAv(CancellationToken cancellationToken)
    {
        _retryCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // 【修复：重启时窗口位置被重置（根因一·插件侧）】插件启动时 FloatScheduleHostProcessService 会立刻
        //  尝试启动/接管子进程，而本服务的设置快照此前尚未生成 → 子进程首次 Init 收到的 Settings 为 null
        //  → 位置没被应用、窗口用默认位置显示并把该位置回报上来覆盖存档。
        //  这里在启动流程最开始就把快照写入缓存（SendSettings 内部缓存，未连接时由 Init 补发），
        //  保证子进程无论何时连上都能拿到含存档位置的设置。
        try
        {
            if (IndependentRequested) _hostProcess?.SendSettings(BuildWindowSettingsSnapshotAv());
        }
        catch (Exception ex) { _logger.LogDebug(ex, "启动时预缓存独立进程设置快照异常（忽略）"); }

        // Issue 3 修复：外层 async lambda 兜底观察所有异常（包括 JIT 级 TypeLoadException）
        _ = Task.Run(async () =>
        {
            try
            {
                await TryStartWithRetryAsync(_retryCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常取消，忽略
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "FloatingScheduleService: 启动流程抛出未预期异常，悬浮时间表不可用");
            }
        }, _retryCts.Token);

        // 监听设置变化
        _settingsChangedHandler = OnSettingsPropertyChanged;
        _settings.PropertyChanged += _settingsChangedHandler;

        // 监听主题变化（Issue 2 修复：使用命名 handler，StopAsync 中可取消订阅）
        _themeChangedHandler = (_, _) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { RefreshSchedule(); } catch { }
                // 宿主主题切换（跟随 ClassIsland/跟随系统）会改变悬浮窗有效主题 → 云母变体 MicaLight/MicaDark
                // 必须随设置快照下发，否则独立进程会继续使用旧变体（表现为材质亮暗与卡片配色错位）。
                try { if (IndependentRequested) PublishIndependentSettingsAv(); } catch { }
            });
        };
        Avalonia.Application.Current!.ActualThemeVariantChanged += _themeChangedHandler;

        // 【独立进程模式】子进程连接/位置回报/状态变化/用户退出请求（StopAsync 退订防泄漏）
        if (_hostProcess != null)
        {
            _hostProcess.Connected += OnIndependentChildConnectedAv;
            _hostProcess.PositionReported += OnIndependentPositionReportedAv;
            _hostProcess.SizeReported += OnIndependentSizeReportedAv;
            _hostProcess.StatusChanged += OnIndependentStatusChangedAv;
            _hostProcess.ExitRequestedByUser += OnIndependentExitRequestedAv;
            _hostProcess.CommandRequested += OnIndependentCommandRequestedAv;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _retryCts?.Cancel();
            Stop();
            // 允许宿主重启后再次启动（StartAsync/兜底启动的幂等闸门复位）
            System.Threading.Interlocked.Exchange(ref _startInvokedAv, 0);
            if (_settingsChangedHandler != null)
                _settings.PropertyChanged -= _settingsChangedHandler;
            if (_themeChangedHandler != null && Avalonia.Application.Current != null)
                Avalonia.Application.Current.ActualThemeVariantChanged -= _themeChangedHandler;
            _themeChangedHandler = null;
            if (_hostProcess != null)
            {
                _hostProcess.Connected -= OnIndependentChildConnectedAv;
                _hostProcess.PositionReported -= OnIndependentPositionReportedAv;
                _hostProcess.SizeReported -= OnIndependentSizeReportedAv;
                _hostProcess.StatusChanged -= OnIndependentStatusChangedAv;
                _hostProcess.ExitRequestedByUser -= OnIndependentExitRequestedAv;
                _hostProcess.CommandRequested -= OnIndependentCommandRequestedAv;
            }
        }
        catch { }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        try { Stop(); }
        catch { }
        GC.SuppressFinalize(this);
    }

    private async Task TryStartWithRetryAsync(CancellationToken ct)
    {
        // 兜底路径可能在宿主异常慢启动时提前进入：拉长等待窗口（100 × 150ms ≈ 15s），
        // 避免服务晚于 3.75s 就绪时被直接放弃（之后只能等下一次重启）。
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (ct.IsCancellationRequested) return;
            if (IAppHost.Host != null)
            {
                try
                {
                    var tLessons = FindHostServiceType("ClassIsland.Services.LessonsService")
                                 ?? FindHostServiceType("ClassIsland.Core.Services.LessonsService");
                    var tProfile = FindHostServiceType("ClassIsland.Services.ProfileService")
                                 ?? FindHostServiceType("ClassIsland.Core.Services.ProfileService");

                    if (tLessons != null && tProfile != null)
                    {
                        var lessonsSvc = IAppHost.Host.Services.GetService(tLessons);
                        var profileSvc = IAppHost.Host.Services.GetService(tProfile);
                        if (lessonsSvc != null && profileSvc != null)
                        {
                            _lessonsService = lessonsSvc;
                            _profileService = profileSvc;
                            _logger.LogInformation("FloatingScheduleService: LessonsService & ProfileService 获取成功");
                            StartInternal();
                            return;
                        }
                    }

                    // 尝试公开接口（兼容未来版本）
                    // Issue 1 修复：使用反射 FindHostServiceType 获取 Type，
                    // 避免直接 typeof() 导致 JIT 级 TypeLoadException（方法级别 JIT 无法被内部 try-catch 保护）
                    try
                    {
                        var sp = IAppHost.Host.Services;
                        var iLessonsType = FindHostServiceType("ClassIsland.Core.Abstractions.Services.ILessonsService");
                        var iProfileType = FindHostServiceType("ClassIsland.Core.Abstractions.Services.IProfileService");
                        if (iLessonsType != null && iProfileType != null)
                        {
                            var lessonsAny = sp.GetService(iLessonsType);
                            var profileAny = sp.GetService(iProfileType);
                            if (lessonsAny != null && profileAny != null)
                            {
                                _lessonsService = lessonsAny;
                                _profileService = profileAny;
                                _logger.LogInformation("FloatingScheduleService: ILessonsService & IProfileService 公开接口获取成功");
                                StartInternal();
                                return;
                            }
                        }
                    }
                    catch { /* ignore */ }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "FloatingScheduleService: 解析服务失败，继续重试");
                }
            }
            // 【启动速度】轮询间隔由 500ms 缩短到 150ms：宿主服务一旦就绪即可立刻继续，
            //   减少"服务已可用但仍在等待下一轮"的固定延迟。
            await Task.Delay(150, ct);
        }
        _logger.LogWarning("FloatingScheduleService: 100次重试仍未能获取宿主服务");
    }

    /// <summary>
    /// 等宿主主窗口创建完成（排除 SplashWindow），最多 5s。
    /// 【注意】启动主链路**不调用**它：等待宿主主界面会把悬浮窗推迟到宿主启动收尾之后才出现
    /// （用户反馈"时间表在宿主初始化后才启动"，而此前是宿主初始化完之前就已启动完成）。
    /// </summary>

    private void StartInternal()
    {
        // 所有 UI 相关操作必须切到 UI 线程（TryStartWithRetryAsync 运行在后台线程）。
        // 修复：当 EnableFloatingSchedule=true 插件初始化后悬浮窗不显示、直到重新 toggle 开关才出现的问题——
        // 原因为在非 UI 线程直接 new Window/Show，会导致操作静默失败（无可见窗口，未抛 catch 外）或窗口未真正激活显示。
        // 【启动时机】默认（Normal）优先级立即投递：服务一就绪就建窗，悬浮窗在宿主启动收尾之前就能出现。
        //  曾降到 Background 并等宿主主窗口创建完（WaitForHostMainWindowAsync），结果悬浮窗要等宿主
        //  初始化全部结束才出现，用户感知为"时间表在宿主初始化后才启动"，已回退。
        Dispatcher.UIThread.Post(() =>
        {
            if (_settings == null) return;
            if (_settings.EnableFloatingSchedule)
            {
                EnsureWindow();
                ShowWindow();       // 内部含 ApplyWindowLayer（后置 Topmost/Bottom z-order，必须 Show 后 hwnd 存在才生效）
                ResumeGlassSamplingAv();
                RefreshSchedule();  // 填 UI 内容：_containerBorder.Child 赋值；SizeToContent 决定窗口尺寸
                // 独立进程模式下本次刷新已把模型写入缓存（未连接时由 Init 补发），
                // 子进程随后连上时无需再全量 RefreshSchedule 一次。
                if (IndependentRequested && _hostProcess is { IsChildConnected: false })
                    _skipNextIndependentConnectedRefreshAv = true;
                ApplyWindowLayer(); // 再次兜底：RefreshSchedule 会重建 _containerBorder 子树，确保 Win32 z-order 正确
                StartOrStopTimer(); // _window.IsVisible==true 才会启动
                // 【修复：调试时间不立刻刷新 - 即时事件监听】
                //  窗口建立后立刻订阅宿主 SettingsService.Settings.PropertyChanged，
                //  当 DebugTimeOffsetSeconds / TimeOffsetSeconds 变化时立刻 UI 线程 Post Refresh（<=1 UI 帧，远快于 500ms Timer）。
                EnsureHostSettingsSubscriptionAv();
                // 【h4】悬浮窗层级重设频率 Attach：窗口 Show 后 hwnd 已建立，按 Settings.FloatingScheduleTopmostRefreshMode 启动 4 路触发之一
                AttachTopmostRefreshAv(_window!, _settings.FloatingScheduleTopmostRefreshMode);
                // 【随机窗口名】按设置启动 1s 增强随机定时器（EnsureWindow 已应用初始标题）
                StartOrStopRandomTitleTimerAv();
            }
        });
    }

    // ===================== 窗口管理 =====================
    private void Stop()
    {
        _allowClose = true;
        _skipNextIndependentConnectedRefreshAv = false;
        try { _timer?.Stop(); } catch { }
        _timer = null;
        try { _hoverFadeTimer?.Stop(); } catch { }
        _hoverFadeTimer = null;
        // 【随机窗口名】Stop 停止并释放 1s 随机标题定时器
        try { _randomTitleTimerAv?.Stop(); } catch { }
        _randomTitleTimerAv = null;
        _fadeAvCts?.Cancel();
        _fadeAvCts = null;
        // 【贴边隐藏】Stop 停止滑入/滑出动画计时器与防抖 CTS，防止回调访问已销毁窗口
        StopEdgeSlideTimerAv();
        _edgeAnimatingAv = false;
        // 【隐藏/显示过渡动画】停止计时器、复位窗口位置与内容状态（窗口即将销毁）
        CancelHideShowAv();
        StopRenderKeepAliveAv();   // 停止渲染帧保温（窗口即将销毁）
        try { _edgeEvalCtsAv?.Cancel(); } catch { }
        try { _backdropCornerRebuildCtsAv?.Cancel(); } catch { }
        // 【h4】悬浮窗层级重设频率 Detach：先解 Win32 子类（hwnd 仍有效）+ 停 Timer + 退订宿主事件，防止宿主 singleton 强引用泄漏
        DetachTopmostRefreshAv();
        // 【修复：调试时间不立刻刷新 - 退订宿主 Settings PropertyChanged 防止内存泄漏】
        //  SettingsService 是宿主 singleton，若插件实例作为 PropertyChanged.target 被它持有，插件/悬浮窗会在关闭开关后无法 GC。
        DetachHostSettingsSubscriptionAv();
        // （重置方案A → 系统原生拖拽在窗口销毁时由系统自动释放，不需要手动清理；此处只做收尾）
        try { _window?.Close(); } catch { }
        _window = null;
        // 窗口已销毁：释放 WindowStylesCallback 委托引用并清挂钩标记，下次建窗时重新挂载
        _avWindowStylesCallbackAv = null;
        _avStylesHookedHwndAv = IntPtr.Zero;
        // 穿透防抖缓存随窗口失效：重建后 ApplyClickThrough 必须重新应用（含非 Windows 的 IsHitTestVisible 兜底）
        _lastAppliedClickThrough = false;
        _fpsTickSubAv?.Dispose();
        _fpsTickSubAv = null;
        _currentFpsTextAv = null;
        _lastTransparencyModeAv = -1;
        _backdropSignatureAv = null;   // 窗口销毁 → 透明级别缓存失效，下次重建重新应用
        _windowBackdropCornerRadiusAv = -1;   // 窗口销毁 → 背板裁剪半径需在重建时重新应用
        _containerBorder = null;
        _currentProgressIndicator = null;
        _currentProgressHost = null;
        _currentBreakProgressIndicator = null;
        _currentBreakProgressHost = null;
        _currentBreakLayoutItem = null;
        // 【课表行休息分隔线】退订主题事件 + 清空线登记，防止 Application 单例强引用插件导致泄漏
        UnsubscribeBreakSeparatorThemeAv();
        _breakSeparatorLinesAv.Clear();
        // 【5s 硬兜底复位】Stop 时清零计数，下次 EnableFloatingSchedule=true 从零开始同步
        _hardSyncTickCounterAv = 0;
        // 【修复：课间向上位移 0.5-1s】Stop 时 Cancel+Dispose 仍在飞的 ENTER/EXIT 动画 CTS，避免异步动画回调访问旧 UI（Dispose 后可能已 null/detached）
        try { _breakRowEnterCtsAv?.Cancel(); } catch { /* ignore */ }
        try { _breakRowExitCtsAv?.Cancel(); } catch { /* ignore */ }
        try
        {
            var oldEnter = System.Threading.Interlocked.Exchange(ref _breakRowEnterCtsAv, null);
            oldEnter?.Dispose();
        } catch { /* ignore */ }
        try
        {
            var oldExit = System.Threading.Interlocked.Exchange(ref _breakRowExitCtsAv, null);
            oldExit?.Dispose();
        } catch { /* ignore */ }
    }

    // ===================== 宿主 SettingsService 调试时间变更订阅（Ava 端）=====================
    //  目的：当用户在 ClassIsland 设置-调试-调试时间偏移（DebugPage / ClockSettingsPage）修改
    //        DebugTimeOffsetSeconds / TimeOffsetSeconds 时，<=1 UI 帧内立刻 Post RefreshSchedule，
    //        而不是等 500ms Timer 下一 Tick 检测到 stateOrBreakChanged 才触发（用户感知为"时间表没立刻刷新"）。
    //  退订：必须在 Stop() / EnableFloatingSchedule=false 分支 Detach，防止宿主 singleton 强引用插件对象导致内存泄漏。

    /// <summary>
    /// 解析宿主 SettingsService 与其 Settings 对象（隐藏规则与调试时间订阅共用）。
    /// 【设计要点】悬浮窗的"基础模式 / 高级模式（规则集）"都依赖宿主的 Settings 对象，因此这里必须
    ///   可被**隐藏判定按需调用并自愈**：旧实现只在建立悬浮窗时顺带订阅一次，解析失败（宿主服务尚未就绪、
    ///   类型搬迁改名、Detach 之后）会让隐藏规则**静默失效**，而唯一症状是一条指向"调试时间"的告警，极易误导排查。
    /// 解析顺序：已知类型名 → 扫描宿主程序集里名称含 SettingsService 的具体类型。失败不写缓存，下次调用重试。
    /// </summary>
    private bool EnsureHostSettingsResolvedAv()
    {
        if (_hostSettingsObjAv != null) return true;
        try
        {
            if (IAppHost.Host == null) return false;
            var sp = IAppHost.Host.Services;

            var tSettingsSvc = FindHostServiceType("ClassIsland.Services.SettingsService")
                            ?? FindHostServiceType("ClassIsland.Core.Services.SettingsService");
            object? settingsSvc = tSettingsSvc != null ? sp.GetService(tSettingsSvc) : null;

            if (settingsSvc == null)
            {
                // 兜底：宿主把 SettingsService 搬到别的命名空间 / 改名时，按"名称含 SettingsService 的具体类型"逐个试解析
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name?.StartsWith("ClassIsland", StringComparison.Ordinal) != true) continue;
                    Type[] types;
                    try { types = asm.GetTypes(); } catch { continue; }
                    foreach (var t in types)
                    {
                        if (t.IsAbstract || t.IsInterface) continue;
                        if (t.Name.IndexOf("SettingsService", StringComparison.Ordinal) < 0) continue;
                        object? svc = null;
                        try { svc = sp.GetService(t); } catch { }
                        if (svc != null) { settingsSvc = svc; break; }
                    }
                    if (settingsSvc != null) break;
                }
            }

            if (settingsSvc == null)
            {
                if (!_hostSettingsResolveWarnedAv)
                {
                    _hostSettingsResolveWarnedAv = true;
                    _logger.LogWarning("FloatSchedule 未能解析宿主 SettingsService，隐藏悬浮窗（基础/高级模式）将不生效");
                }
                return false;
            }

            var settingsObj = settingsSvc.GetType()
                .GetProperty("Settings", BindingFlags.Instance | BindingFlags.Public)?.GetValue(settingsSvc);
            if (settingsObj == null)
            {
                if (!_hostSettingsResolveWarnedAv)
                {
                    _hostSettingsResolveWarnedAv = true;
                    _logger.LogWarning("FloatSchedule 宿主的 SettingsService.Settings 为空，隐藏悬浮窗（基础/高级模式）将不生效");
                }
                return false;
            }

            _hostSettingsServiceAv = settingsSvc;
            _hostSettingsObjAv = settingsObj;
            _hostSettingsResolveWarnedAv = false;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "EnsureHostSettingsResolvedAv 异常（下次调用重试）");
            _hostSettingsObjAv = null;
            return false;
        }
    }

    /// <summary>
    /// 订阅宿主 Settings.PropertyChanged（调试时间即时刷新）。
    /// 拿不到时仅 LogWarning，不会抛——下一 Tick 的 dateChanged 兜底 + sentinel=-1 强制 Refresh 仍可保证功能（延迟&lt;=500ms）。
    /// 【注意】这里不再因为"拿不到 / 非 INPC"就把已解析的 Settings 对象清空——隐藏规则依赖它，必须保留。
    /// </summary>
    private void EnsureHostSettingsSubscriptionAv()
    {
        // 已订阅：直接返回，避免重复 += 造成多次回调
        if (_hostSettingsChangedHandlerAv != null) return;
        if (!EnsureHostSettingsResolvedAv()) return;

        try
        {
            if (_hostSettingsObjAv is not System.ComponentModel.INotifyPropertyChanged npcSettings)
            {
                _logger.LogWarning("EnsureHostSettingsSubscriptionAv: SettingsService.Settings 未实现 INotifyPropertyChanged，调试时间将依赖 500ms Tick 兜底刷新");
                return;
            }

            // 成功：保存引用，构造 handler 并 +=
            _hostSettingsNpcAv = npcSettings;
            _hostSettingsChangedHandlerAv = OnHostSettingsDebugTimeChangedAv;
            npcSettings.PropertyChanged += _hostSettingsChangedHandlerAv;
            _logger.LogInformation("EnsureHostSettingsSubscriptionAv: 已订阅宿主 SettingsService.Settings.PropertyChanged（调试时间即时刷新已启用）");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "EnsureHostSettingsSubscriptionAv 订阅异常，调试时间将依赖 500ms Tick 兜底刷新");
            _hostSettingsChangedHandlerAv = null;
            _hostSettingsNpcAv = null;
        }
    }

    /// <summary>
    /// Detach 宿主 Settings PropertyChanged 订阅（Stop / 关闭 EnableFloatingSchedule 时调用）。
    /// 安全：重复调用或从未 Attach 都不会抛错。
    /// </summary>
    private void DetachHostSettingsSubscriptionAv()
    {
        try
        {
            if (_hostSettingsChangedHandlerAv != null && _hostSettingsNpcAv != null)
            {
                _hostSettingsNpcAv.PropertyChanged -= _hostSettingsChangedHandlerAv;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DetachHostSettingsSubscriptionAv -= PropertyChanged 异常（忽略）");
        }
        finally
        {
            // 只清"订阅"相关字段，保证下次 Ensure 会重新 Attach；
            // 【不要清 _hostSettingsObjAv / _hostSettingsServiceAv】隐藏悬浮窗（基础/高级模式）依赖它们，
            //   旧实现一并清零会让隐藏规则在 Detach 之后静默失效（且拿不到任何提示）。
            _hostSettingsChangedHandlerAv = null;
            _hostSettingsNpcAv = null;
        }
    }

    // ===================== 悬浮窗层级重设频率 4 模式 Attach/Detach（Avalonia 端）=====================
    //  生命周期：StartInternal 创建窗口 Show 后 Attach；Stop / EnableFloatingSchedule=false Detach；
    //            FloatingScheduleTopmostRefreshMode PropertyChanged → Detach 旧 + ReAttach 新 + Apply 一次。
    //  设计原则（对齐 Experience 1279696 分层定时器 + 对称释放）：
    //    - 定时器 1ms / 50ms 只做轻量 ApplyWindowLayer（仅 Win32 SetWindowPos 或 _window.Topmost 赋值），不触 UI 重建，保证不卡。
    //    - 所有 Attach 路径必须可被 Detach 对称清理：Timer.Stop + 置空；事件 -=；Win32 解子类。
    //    - 非 Windows 下 Mode=0 退化为 Mode=1（ForegroundWindowChanged）。

    /// <summary>
    /// Mode 0/1 共用：订阅宿主"前台窗口变化"事件（ForegroundWindowChanged）。
    ///  注意：宿主 IWindowPlatformService 的 ForegroundWindowChanged 是 Register/UnregisterForegroundWindowChangedEvent
    ///        **方法**（非 event）；真正的 event 在 IWindowRuleService.ForegroundWindowChanged
    ///        （ClassIsland.Core.Abstractions.Services.IWindowRuleService，宿主 MainWindow 也用它）。
    ///  同时尝试 1.x/2.x 命名空间；失败仅 LogDebug（Mode 2/3 定时器 + ApplyWindowLayer PropertyChanged 仍兜底）。
    /// </summary>
    private void AttachForegroundWindowChangedAv()
    {
        if (IAppHost.Host?.Services == null) { _logger.LogDebug("AttachForegroundWindowChangedAv: IAppHost.Host.Services 为空，跳过"); return; }
        try
        {
            var handlerMethod = new Action<object?, EventArgs?>(OnForegroundWindowChangedForTopmostAv);
            // 首选：IWindowRuleService.ForegroundWindowChanged event（ClassIsland.Core.Abstractions.Services.IWindowRuleService）
            var tRuleSvc = FindHostServiceType("ClassIsland.Core.Abstractions.Services.IWindowRuleService")
                        ?? FindHostServiceType("ClassIsland.Core.Services.IWindowRuleService")
                        ?? FindHostServiceType("ClassIsland.Services.WindowRuleService")
                        ?? FindHostServiceType("ClassIsland.Core.Services.WindowRuleService");
            if (tRuleSvc != null)
            {
                var svc = IAppHost.Host.Services.GetService(tRuleSvc);
                var evt = svc?.GetType().GetEvent("ForegroundWindowChanged", BindingFlags.Instance | BindingFlags.Public);
                if (evt?.EventHandlerType != null)
                {
                    var deleg = Delegate.CreateDelegate(evt.EventHandlerType, this, handlerMethod.Method, throwOnBindFailure: false);
                    if (deleg != null)
                    {
                        evt.AddEventHandler(svc, deleg);
                        _windowPlatformServiceAv = svc;
                        _foregroundWindowChangedHandlerAv = deleg;
                        _fgSubModeAv = 0;
                        _currentTopmostModeAv = FloatingTopmostRefreshMode.OnForegroundWindowChanged;
                        _logger.LogDebug("AttachForegroundWindowChangedAv: 已订阅 IWindowRuleService.ForegroundWindowChanged");
                        return;
                    }
                }
            }
            // 兜底：IWindowPlatformService.Register/UnregisterForegroundWindowChangedEvent 方法（1.x 兼容）
            var tWinPlatform = FindHostServiceType("ClassIsland.Services.IWindowPlatformService")
                            ?? FindHostServiceType("ClassIsland.Core.Services.IWindowPlatformService")
                            ?? FindHostServiceType("ClassIsland.Services.WindowPlatformService")
                            ?? FindHostServiceType("ClassIsland.Core.Services.WindowPlatformService");
            if (tWinPlatform != null)
            {
                var svcP = IAppHost.Host.Services.GetService(tWinPlatform);
                var mReg = svcP?.GetType().GetMethod("RegisterForegroundWindowChangedEvent", BindingFlags.Instance | BindingFlags.Public);
                var mUnreg = svcP?.GetType().GetMethod("UnregisterForegroundWindowChangedEvent", BindingFlags.Instance | BindingFlags.Public);
                if (svcP != null && mReg != null && mUnreg != null && mReg.GetParameters().Length == 1)
                {
                    var paramType = mReg.GetParameters()[0].ParameterType;   // EventHandler<ForegroundWindowChangedEventArgs>
                    var delegP = Delegate.CreateDelegate(paramType, this, handlerMethod.Method, throwOnBindFailure: false);
                    if (delegP != null)
                    {
                        mReg.Invoke(svcP, new object[] { delegP });
                        _windowPlatformServiceAv = svcP;
                        _foregroundWindowChangedHandlerAv = delegP;
                        _fgSubModeAv = 1;
                        _fgUnregisterMethodAv = mUnreg;
                        _currentTopmostModeAv = FloatingTopmostRefreshMode.OnForegroundWindowChanged;
                        _logger.LogDebug("AttachForegroundWindowChangedAv: 已注册 IWindowPlatformService.RegisterForegroundWindowChangedEvent");
                        return;
                    }
                }
            }
            _logger.LogDebug("AttachForegroundWindowChangedAv: ForegroundWindowChanged 订阅失败（event + Register 方法均不可用）");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AttachForegroundWindowChangedAv 异常（忽略）");
        }
    }

    /// <summary>
    /// Detach 悬浮窗层级重设所有触发源（4 模式清理三件套）。安全：重复调用/从未 Attach 都不会抛。
    /// </summary>
    private void DetachTopmostRefreshAv()
    {
        try
        {
            // ---- 定时器（Mode 2/3）Stop + 置空 ----
            try { _topmostRefreshTimerAv?.Stop(); } catch { /* ignore */ }
            _topmostRefreshTimerAv = null;

            // ---- Mode 1：宿主 ForegroundWindowChanged 退订（区分 event / Register 方法两种订阅方式）----
            if (_windowPlatformServiceAv != null && _foregroundWindowChangedHandlerAv != null)
            {
                try
                {
                    if (_fgSubModeAv == 1 && _fgUnregisterMethodAv != null)
                    {
                        // IWindowPlatformService.UnregisterForegroundWindowChangedEvent(handler)
                        _fgUnregisterMethodAv.Invoke(_windowPlatformServiceAv, new object[] { _foregroundWindowChangedHandlerAv });
                    }
                    else
                    {
                        // IWindowRuleService.ForegroundWindowChanged -= handler
                        var evt = _windowPlatformServiceAv.GetType().GetEvent("ForegroundWindowChanged",
                            BindingFlags.Instance | BindingFlags.Public);
                        evt?.RemoveEventHandler(_windowPlatformServiceAv, _foregroundWindowChangedHandlerAv);
                    }
                }
                catch (Exception ex) { _logger.LogDebug(ex, "DetachTopmostRefreshAv 退订 ForegroundWindowChanged 异常（忽略）"); }
            }
            _windowPlatformServiceAv = null;
            _foregroundWindowChangedHandlerAv = null;
            _fgSubModeAv = 0;
            _fgUnregisterMethodAv = null;

            // ---- Mode 0：Win32 解子类（恢复旧 WndProc）----
#if WINDOWS
            if (_topmostOldWndProcAv != IntPtr.Zero && _topmostHookedHwndAv != IntPtr.Zero)
            {
                try
                {
                    SetWindowLong(_topmostHookedHwndAv, GWLP_WNDPROC_AV, _topmostOldWndProcAv);
                }
                catch (Exception ex) { _logger.LogDebug(ex, "DetachTopmostRefreshAv Win32 解子类异常（忽略）"); }
            }
#endif
            _topmostOldWndProcAv = IntPtr.Zero;
            _topmostHookedHwndAv = IntPtr.Zero;
            _topmostWndProcDelegateAv = null;   // 释放委托引用，允许 GC

            _currentTopmostModeAv = (FloatingTopmostRefreshMode)(-1);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DetachTopmostRefreshAv 未知异常（忽略，功能兜底仍由 ApplyWindowLayer PropertyChanged 触发）");
        }
    }

    /// <summary>
    /// 按 mode 选择一路触发源并 Attach。w 必须已 Show（hwnd 存在以便 Win32 子类化）。
    /// </summary>
    private void AttachTopmostRefreshAv(Window w, FloatingTopmostRefreshMode mode)
    {
        if (w == null) return;
        // 确保 clean start（即使调用方忘记先 Detach，我们也先清一遍，防止双模式叠加造成重复 Apply 或泄漏）
        DetachTopmostRefreshAv();

        try
        {
            switch (mode)
            {
                case FloatingTopmostRefreshMode.OnWindowZOrderChanged:
#if WINDOWS
                    {
                        var hwnd = w.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                        if (hwnd != IntPtr.Zero)
                        {
                            // 子类化：拦截 WM_WINDOWPOSCHANGED（捕获"窗口自身 z-order 变化"）
                            _topmostWndProcDelegateAv = TopmostWndProcHookAv;
                            _topmostOldWndProcAv = SetWindowLong(hwnd, GWLP_WNDPROC_AV,
                                System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_topmostWndProcDelegateAv));
                            _topmostHookedHwndAv = hwnd;
                        }
                    }
#endif
                    // 同时订阅 ForegroundWindowChanged（兜底）：
                    //  窗口层级变化（被激活/被 Topmost 顶掉）主要由"前台窗口变化"引起，
                    //  WM_WINDOWPOSCHANGED 只在"自身 z-order 变化"时触发（子类化可能被宿主窗口系统覆盖）。
                    AttachForegroundWindowChangedAv();
                    _currentTopmostModeAv = FloatingTopmostRefreshMode.OnWindowZOrderChanged;
                    _logger.LogDebug("AttachTopmostRefreshAv: Mode=OnWindowZOrderChanged（Win32 子类化 + ForegroundWindowChanged 兜底）");
                    break;

                case FloatingTopmostRefreshMode.OnForegroundWindowChanged:
                    // 宿主 IWindowRuleService.ForegroundWindowChanged（修复：IWindowPlatformService 的 ForegroundWindowChanged 是方法非 event）
                    AttachForegroundWindowChangedAv();
                    break;

                case FloatingTopmostRefreshMode.Every50Ms:
                case FloatingTopmostRefreshMode.Every1Ms:
                case FloatingTopmostRefreshMode.Every2s:
                    {
                        // 周期化层级刷新：50ms / 1ms / 2s（Every2s 为最省资源的低频档）
                        var intervalMs = mode switch
                        {
                            FloatingTopmostRefreshMode.Every50Ms => 50,
                            FloatingTopmostRefreshMode.Every1Ms => 1,
                            _ => 2000
                        };
                        _topmostRefreshTimerAv = new DispatcherTimer(DispatcherPriority.Background)
                        {
                            Interval = TimeSpan.FromMilliseconds(intervalMs)
                        };
                        _topmostRefreshTimerAv.Tick += (_, _) => ApplyWindowLayer(opportunistic: true);
                        _topmostRefreshTimerAv.Start();
                        _currentTopmostModeAv = mode;
                        _logger.LogDebug("AttachTopmostRefreshAv: Mode=Every{0}Ms 已启动 DispatcherTimer", intervalMs);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AttachTopmostRefreshAv mode={0} 异常（功能降级：仅保留 FloatingScheduleWindowLayer PropertyChanged 即时 Apply）", mode);
            // 失败兜底：完全 Detach 所有已半截 Attach 的资源，避免泄漏或重复触发
            DetachTopmostRefreshAv();
        }
    }

    // ---- Mode 0 Win32 子类化 WndProc 回调 ----
#if WINDOWS
    private IntPtr TopmostWndProcHookAv(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        // 防御：任何异常都不吞 CallWindowProc，必须保证旧 WndProc 被调用，否则窗口会失去所有消息泵（卡死/无响应）
        try
        {
            if (msg == WM_WINDOWPOSCHANGED_AV && lParam != IntPtr.Zero)
            {
                // WINDOWPOS.flags 位于结构第 6 个字段：偏移 sizeof(HWND)*2 + sizeof(int)*4 = IntPtr.Size*2 + 16
                //   实际上 (HWND hwnd=IntPtr, HWND hwndInsertAfter=IntPtr, int x, int y, int cx, int cy, UINT flags)
                //   所以 flags 偏移 = IntPtr.Size * 2 + sizeof(int) * 4 = IntPtr.Size*2 + 16
                int flagsOffset = IntPtr.Size * 2 + 16;
                uint flags = (uint)System.Runtime.InteropServices.Marshal.ReadInt32(lParam, flagsOffset);
                // flags & SWP_NOZORDER == 0 表示这次 WINDOWPOS 消息包含 z-order 变化，需要重设 Topmost/Bottom
                // 【修复 Issue 1】若 _inApplyWindowLayerAv > 0：本 WM_WINDOWPOSCHANGED 是 ApplyWindowLayer→SetWindowPos 同步发出的（自己改 z-order），抑制 Post 防止死循环
                //                  == 0：本消息来自外部系统/其他窗口改 z-order，正常重设
                if ((flags & SWP_NOZORDER_AV) == 0
                    && System.Threading.Volatile.Read(ref _inApplyWindowLayerAv) == 0)
                {
                    Dispatcher.UIThread.Post(ApplyWindowLayer, DispatcherPriority.Background);
                }
            }
        }
        catch { /* 防御：任何异常忽略，保证流程进入 CallWindowProc */ }

        // 转发给旧 WndProc
        if (_topmostOldWndProcAv != IntPtr.Zero)
            return CallWindowProc(_topmostOldWndProcAv, hWnd, msg, wParam, lParam);
        // 兜底（理论上不会到，因为 _topmostOldWndProcAv=Zero 表示未子类化/已解子类）
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
#endif

    // ---- Mode 1 ForegroundWindowChanged 回调 ----
    private void OnForegroundWindowChangedForTopmostAv(object? sender, EventArgs? e)
    {
        Dispatcher.UIThread.Post(ApplyWindowLayer, DispatcherPriority.Background);
    }

    /// <summary>
    /// 宿主 Settings.Settings 属性变化回调：
    ///  当变化属性名属于"影响 ExactTimeService 返回值"的集合
    ///   → 立刻 UI 线程 Post：失效本地缓存 sentinel → RefreshSchedule → 同步 Apply 一次 ratio。
    /// </summary>
    private void OnHostSettingsDebugTimeChangedAv(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)) return;
        // 覆盖所有"会改变 GetClassIslandNow() 结果"的设置项：
        //   - DebugTimeOffsetSeconds：调试页加减偏移（不保存，用户调时间表立刻看效果的核心）
        //   - TimeOffsetSeconds：时钟页全局时间偏移
        //   - DebugTimeSpeed：调试页时间倍速（倍速变化会导致进度条百分比跳变，需要重建进度条 Width）
        //   - ExactTimeServer / IsExactTimeEnabled：启用/禁用 NTP 或切换 NTP 服务器，基准时间跳变
        bool isTimeRelated =
            e.PropertyName == "DebugTimeOffsetSeconds" ||
            e.PropertyName == "TimeOffsetSeconds" ||
            e.PropertyName == "DebugTimeSpeed" ||
            e.PropertyName == "ExactTimeServer" ||
            e.PropertyName == "IsExactTimeEnabled";
        if (!isTimeRelated) return;

        // Post 到 UI 线程，优先级 = Loaded：等待宿主 DebugPage 的 DebugTimeOffsetSeconds 赋值 + PropertyChanged 同步走完，
        // 这样 GetClassIslandNow() 能拿到最新偏移；同时比用户"再操作下一步"更早执行（下一帧可见）。
        Dispatcher.UIThread.Post(() =>
        {
            if (_window == null || _containerBorder == null) return;
            try
            {
                // 【修复 #1 (Code Review)：调试时间变更 Post 前取消正在进行的 EXIT 动画，防止 EXIT onCompleted 用旧 pending 快照脏覆盖新 Refresh 的正确快照】
                //  场景：课间→上课 EXIT 250ms 窗口中途，用户突然调 DebugTimeOffsetSeconds。
                //  若不取消 EXIT：EXIT onCompleted 会执行 `_lastRefreshStateCode = _breakRowExitPendingStateCode`（旧值），
                //  覆盖本方法刚写入的"新调试时间"正确 state 快照 → 紧接着 EXIT onCompleted 又 RefreshSchedule 校正回来，
                //  用户视角 = UI 闪烁两次 + 冗余整表重建 2 次。
                //  处理：Cancel EXIT CTS（使 AnimateBreakRowExitAv 的 WhenAny(token) 立刻取消 → 旧 onCompleted 永远不会被触发），
                //        并清所有 EXIT 动画标志 + 旧 visuals/indicator 引用。
                // 【修复：课间向上位移 0.5-1s】同时 Cancel ENTER CTS：在"时间跳变"场景，若前一 RefreshSchedule #N-1
                //   还在排队的 FireEnter（DispatcherPriority.Loaded 异步）没执行完，会拿旧 UI 的控件引用写 TT.Y=-24 / Opacity=0，
                //   而本方法紧接着 RefreshSchedule #N 会新建一套 children → 旧 children 从 visual tree 移除但动画的
                //   FillMode.Forward 仍会保留本地值覆盖 → 用户"先正常 → 0.5-1s 向上位移"。这里 Cancel ENTER CTS 彻底封死。
                try { _breakRowExitCtsAv?.Cancel(); } catch { /* ignore */ }
                try { _breakRowEnterCtsAv?.Cancel(); } catch { /* ignore */ }
                // （Dispose 旧 CTS：防止 Token 引用滞留旧动画对象）
                try
                {
                    if (_breakRowExitCtsAv != null)
                    {
                        var oldCts = _breakRowExitCtsAv;
                        _breakRowExitCtsAv = null;
                        oldCts.Dispose();
                    }
                }
                catch { /* ignore */ }
                try
                {
                    if (_breakRowEnterCtsAv != null)
                    {
                        var oldEnter = _breakRowEnterCtsAv;
                        _breakRowEnterCtsAv = null;
                        oldEnter.Dispose();
                    }
                }
                catch { /* ignore */ }
                _breakRowExitAnimatingAv = false;
                _wasBreakLastTickAv = false;
                _breakRowExitPendingStateCode = -1;
                _breakRowExitPendingBreakStart = -1;
                _breakRowExitPendingBreakEnd = -1;
                _builtBreakRowAv = false;
                _currentBreakProgressIndicator = null;
                _currentBreakProgressHost = null;

                // ① 失效缓存 sentinel：
                //   - _lastRefreshStateCode = -1：RefreshSchedule 内部 isColdStartAv=true，跳过任何课间 ENTER 动画（直接显示最终态，避免 250ms Opacity=0 起点造成"时间表瞬间消失"误判）。
                //   - _lastRefreshBreakStartTicks / _lastRefreshBreakEndTicks = -1：保证下一次 UpdateProgress 检测 stateOrBreakChanged 即使 PropertyChanged 丢了事件也会命中。
                //   - _lastRefreshDate = MinValue：sentinel Date 也失效，Date 兜底检测不会再误触发。
                _lastRefreshStateCode = -1;
                _lastRefreshBreakStartTicks = -1;
                _lastRefreshBreakEndTicks = -1;
                _lastRefreshDate = DateTime.MinValue;

                // ② 同步 RefreshSchedule：重建整表（Date 锚用 GetClassIslandNow().Date = 最新调试偏移后的今天）
                RefreshSchedule();
                // 记录宿主刷新时间戳：UpdateProgress 时间跳变检测据此跳过（1s 内不重复重建，避免闪 0）
                _lastHostTimeChangeRefreshTicksAv = Environment.TickCount64;

                // ③ 同步 Apply 一次"当前真实 ratio"（needRefresh 分支的镜像逻辑）：
                //   原因：RefreshSchedule 构建的新进度条 indicator Width = 构造默认 0；若不立刻写 ratio，
                //         用户视角"进度条一瞬间为空"，下一帧（500ms 后）UpdateProgress 才补上。
                try
                {
                    var svc = _lessonsService;
                    if (svc == null) return;
                    var sRaw = ReflectProp(svc, "CurrentState");
                    TimeState s = sRaw != null ? (TimeState)sRaw : TimeState.None;
                    bool onC = s == TimeState.OnClass;
                    bool brk = s == TimeState.Breaking;

                    // -- 课间进度条（真实时间定位当前课间空隙，SDK 滞后时也能正确推进/重置）--
                    if (brk)
                    {
                        var nn = GetClassIslandNow().TimeOfDay;
                        var biB = FindBreakItemByRealTimeAv(nn, out var gsB, out var geB);
                        if (biB != null && _currentBreakProgressIndicator != null)
                        {
                            double tb = (geB - gsB).TotalSeconds;
                            if (tb > 0)
                            {
                                double rb = Math.Clamp((nn - gsB).TotalSeconds / tb, 0.0, 1.0);
                                ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, rb);
                            }
                            else ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, 0.0);
                        }
                        else if (_currentBreakProgressIndicator != null)
                            ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, 0.0);
                    }
                    else if (_currentBreakProgressIndicator != null)
                        ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, 0.0);

                    // -- 当前课进度条（用 RefreshSchedule 刚定位的高亮行区间 + 真实时间，不依赖 SDK 滞后 item）--
                    if (onC)
                    {
                        if (_currentOnClassIndex >= 0 && _currentOnClassIndex < _currentClassRows.Count &&
                            _currentProgressIndicator != null)
                        {
                            var rowLi = _currentClassRows[_currentOnClassIndex].LayoutItem;
                            var st = ReflectGetStartTime(rowLi);
                            var ed = ReflectGetEndTime(rowLi);
                            double t = (ed - st).TotalSeconds;
                            if (t <= 0) { ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, 0.0); }
                            else
                            {
                                var nn = GetClassIslandNow().TimeOfDay;
                                double p = Math.Clamp((nn - st).TotalSeconds / t, 0.0, 1.0);
                                ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, p);
                            }
                        }
                        else ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, 0.0);
                    }
                    else ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, 0.0);
                }
                catch { /* 忽略：下一帧 UpdateProgress 会兜底继续写 ratio */ }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "OnHostSettingsDebugTimeChangedAv Post RefreshSchedule 异常（忽略）");
            }
        }, DispatcherPriority.Loaded);
    }

    private void EnsureWindow()
    {
        if (_window != null) return;
        // 【独立进程模式】开关开启（含子进程尚未连接的启动窗口期）即不创建进程内窗口
        if (IndependentRequested) return;
        // 云母/亚克力的系统模糊背板不经过应用的圆角 Border：必须让 Avalonia 在创建窗口渲染目标前
        // 知道裁剪半径，否则背板按直角窗口绘制，会在卡片圆角外侧露出一块方形底色。
        if (FloatScheduleMaterialApplier.SupportsSystemBackdrop(ResolveMaterialAv()))
            ApplyWin32BackdropCornerRadiusAv(_settings.FloatingScheduleCornerRadius);
        _windowBackdropCornerRadiusAv = _settings.FloatingScheduleCornerRadius;
        _backdropSignatureAv = null;   // 新窗口 → 背板幂等签名失效，首次应用必须真的调用系统 API
        _window = new Window
        {
            Title = "AdvancedTimeIsland FloatingSchedule",
            ExtendClientAreaToDecorationsHint = true,
            CanResize = false,
            ShowInTaskbar = false,
            ShowActivated = false,
            Background = Brushes.Transparent,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None },
            SizeToContent = SizeToContent.WidthAndHeight,
            Opacity = 1.0, // 整窗保持不透明；背景不透明度仅作用于卡片背景刷 Alpha（文字/进度条不被淡化）
            Position = new PixelPoint(_settings.FloatingSchedulePositionX, _settings.FloatingSchedulePositionY),
            MinWidth = 150,
            // ===== 修复：超长教师名把窗口撑成 600-800 px 横条（用户最新要求：教师列必须完整展示 15 汉字）=====
            // 规格层 MaxWidth = 820 px 兜底（820 ≈ 外框 26 + ColSpacing 14 + 课师Margin 16 + 课程列 180 + 教师 322.5 + 时间 141 + 浮点余量 20.5）
            // 分层（Experience 100019838）：外层只挡住窗口野蛮生长，单一事实宽度来源=内层教师列 pt×系数。
            //   - FontScale=32 极端 → teacher=29 pt × 21.5 = 623.5 px；820 - 26-14-16-623.5-141 = -0.5（课程列仍由外层 Window.MaxWidth 裁剪至 Star 列 ≥ 0，不反向撑出窗口）
            //   - FontScale=默认 18 → teacher=15×21.5=322.5 px；820 - 26-14-16-322.5-141 = 300.5 px 课程列（14+ 字中文，充足）
            MaxWidth = 820
        };
        // 高级外观：按材质联动窗口透明级别（云母需含 Mica、亚克力需含 AcrylicBlur 才能让系统采样到桌面）
        ApplyWindowTransparencyAv();
        // 跨版本 Avalonia 兼容：SystemDecorations 枚举在不同 SDK 内嵌的 Avalonia 中
        // 命名空间/类型名可能变化，用反射尝试设置 None 值隐藏系统标题栏
        try
        {
            var sysDecProp = typeof(Window).GetProperty("SystemDecorations",
                BindingFlags.Public | BindingFlags.Instance);
            if (sysDecProp != null && sysDecProp.PropertyType.IsEnum)
            {
                var noneVal = Enum.Parse(sysDecProp.PropertyType, "None", true);
                sysDecProp.SetValue(_window, noneVal);
            }
        }
        catch { }
        // 对齐 ClassIsland MainWindow.OnActivated：窗口被激活（样式被 Avalonia 抹掉后用户点中窗口）时
        // 自愈式重新应用鼠标穿透/分层/AltTab 隐藏等扩展样式。事件随窗口生命周期，Close 后自动失效。
        _window.Activated += FloatingWindow_OnActivatedAv;
        // 【修复：贴边隐藏后内容变矮/变窄 → 窗口整块跑出屏幕】
        //   悬浮窗 SizeToContent：内容变化会改变窗口尺寸，而贴边隐藏位是按旧尺寸算的（left/top 含"减尺寸"项），
        //   尺寸变小后窗口连可见条一起被推出屏幕 → 用户看到"时间表突然完全不见"。
        //   这里在每次布局完成后按新尺寸重算隐藏位（未贴边时零开销早退，且尺寸未变时不重复处理）。
        //   双钩（LayoutUpdated + Resized）：前者覆盖"内容重排但窗口尺寸尚未变"的中间态，
        //   后者是"窗口客户区尺寸真的变了"的权威信号，任一先到都会按最终尺寸重算一次。
        _window.LayoutUpdated += (_, _) => RefreshEdgeGeometryOnResizeAv();
        _window.Resized += (_, _) => RefreshEdgeGeometryOnResizeAv();
        _window.Opened += (_, _) =>
        {
#if WINDOWS
            // 必须最先挂 WindowStylesCallback：此后 Avalonia 任何窗口属性更新/Show 流程重写 GWL_EXSTYLE 时，
            // TOOLWINDOW/LAYERED/TRANSPARENT/NOACTIVATE 等位都会经回调自动补回，鼠标穿透不再失效。
            try { InstallWindowStylesCallbackAv(); } catch { }
            try { HideFromAltTabWin32(_window); } catch { }
            // 统一收敛扩展样式（Alt+Tab 隐藏/分层/点击穿透/置底不激活）
            //  + 重新应用防止截图（affinity 与 HWND 绑定，窗口重建后必须重设）
            ApplyExStylesAv();
            ApplyPreventCaptureAv();
#endif
            ApplyWindowLayer();
            // 【系统材质背板】DWM / 窗口着色 API 只接受真实 HWND：窗口 Show 出句柄后必须重放一次，
            //   否则首次创建窗口时（句柄尚未创建）云母/亚克力只能退回 Avalonia 自带透明级别。
            try { ApplyWindowTransparencyAv(); } catch { }
            // 【材质即时生效】WinUI 合成器在窗口首帧之后才创建：这里立刻重渲染一次，让 11.3 合成材质宿主
            // 在第一帧就挂上亚克力 / 云母（否则要等下一次数据推送，启动时会明显晚一拍）。
            try { if (_lastModelAv != null) PublishModelAv(_lastModelAv); } catch { }
            // 初次打开时强制应用点击穿透 + 指针淡化（Host 可能在打开前就保存了配置；
            //  非 Windows 平台下 Win 分支不执行，由此方法走 IsHitTestVisible 跨平台兜底）
            ApplyClickThrough();
            ApplyHoverFade(force: true);
            // 高级外观：订阅渲染 tick 统计 FPS（窗口存在期间常驻，写值由 UpdateProgress 按开关门控）
            try
            {
                _fpsLastTickMsAv = Environment.TickCount64;
                _fpsTickSubAv = RenderTimerHelper.SubscribeTick(_window!, _ => _fpsFrameCountAv++);
            }
            catch { }
            // 【贴边隐藏】初次打开若保存的位置已贴边，防抖 250ms（等 SizeToContent 完成布局）后评估滑出
            ScheduleEdgeEvalAv();
#if WINDOWS
            // 【现场排查】宿主 Release 日志最低级别为 Information（Debug 不落盘），故用 Information 记录一次：
            //  这行同时证明"窗口已创建"并给出最终落地的扩展样式（正常应含 0x80 TOOLWINDOW、0x80000 LAYERED；
            //  开启穿透时应另有 0x20 TRANSPARENT）。若日志里完全没有本行，说明宿主 Host.StartAsync 未走到本服务
            // （例如更早注册的其它插件 IHostedService 抛异常，导致后续服务不再启动），与本插件的窗口/样式无关。
            try
            {
                var hwndLog = _window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (hwndLog != IntPtr.Zero)
                    _logger.LogInformation("悬浮时间表窗口已创建，exStyle=0x{Ex:x}", (long)GetWindowLong(hwndLog, GWL_EXSTYLE));
            }
            catch { }
#endif
        };
        _window.Closing += (_, e) =>
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                _window.Hide();
                StopRenderKeepAliveAv();
            }
        };
        _window.PositionChanged += (_, e) =>
        {
            // 拖拽中直接短路：既不上报（持久化）也不触发贴边评估。
            //  否则拖动时每 ~16ms 写一次 Position 都会触发本回调——不仅做 JSON 写盘 IO，
            //  还会"取消+重建"一次贴边防抖 DispatcherTimer/CTS，是触摸拖动卡顿/延迟的主要开销来源。
            //  拖动结束 EndDragAv 会统一保存位置并重新评估贴边，这里跳过完全安全。
            if (_dragActiveAv) return;
            // 形变中（松手回弹）每帧位置都带中心补偿偏移：既不是用户位置，也不能拿去评估贴边
            if (_jellySizingAv) return;

            // 任何位置变化（最大化/最小化/系统拖拽/贴边滑回）都持久化到设置。
            // 【贴边隐藏】滑入/滑出动画过程中与隐藏态下不持久化，避免把"隐藏位"当成用户位置保存。
            // 【隐藏/显示过渡动画】动画期间窗口会滑到屏幕顶端之外，同样不得持久化。
            if (_window?.IsVisible == true && !_edgeAnimatingAv && !_edgeHiddenAv && !_hideAnimActiveAv)
            {
                _settings.FloatingSchedulePositionX = e.Point.X;
                _settings.FloatingSchedulePositionY = e.Point.Y;
            }
            // 【贴边隐藏】非拖拽中（防抖 250ms 后）评估是否贴边 → 滑出隐藏
            ScheduleEdgeEvalAv();
        };

        _containerBorder = new Border
        {
            CornerRadius = new CornerRadius(Math.Clamp(_settings.FloatingScheduleCornerRadius, 0, 10)),
            Padding = new Thickness(_settings.FloatingScheduleMarginLeft, _settings.FloatingScheduleMarginTop, _settings.FloatingScheduleMarginRight, _settings.FloatingScheduleMarginBottom),
            Margin = new Thickness(0),
            Background = ThemeHelper.GetCardBackgroundBrush(),
            BorderBrush = ThemeHelper.GetSeparatorBrush(),
            BorderThickness = new Thickness(1)
        };

        // 拖拽（统一指针事件模型：鼠标 / 触摸 / 数位板笔 共用一套手动拖拽，见 ContainerBorder_PointerPressed 注释）
        _containerBorder.PointerPressed += ContainerBorder_PointerPressed;
        _containerBorder.PointerReleased += ContainerBorder_PointerReleased;
        _containerBorder.PointerMoved += ContainerBorder_PointerMoved;
        _containerBorder.PointerCaptureLost += ContainerBorder_PointerCaptureLost;

        _window.Content = _containerBorder;

        // 【对齐 ClassIsland】CompositionMaterial.Avalonia 的原生后端不可用（库与 Avalonia 私有 ABI 不匹配）时，
        //   该库只会画 FallbackBrush（纯色）。这里收到通知后重渲染一次 → 自动回退到系统原生背板实现。
        FloatScheduleCompositionMaterialHost.OnRetry = () =>
        {
            try { if (_lastModelAv != null) PublishModelAv(_lastModelAv); } catch { }
        };
        FloatScheduleCompositionMaterialHost.OnUnavailable = () =>
        {
            try { _logger.LogWarning("悬浮窗材质：CompositionMaterial.Avalonia 未激活，已回退系统原生背板。原因：{Reason}", FloatScheduleCompositionMaterialHost.LastError); } catch { }
            try { if (_lastModelAv != null) PublishModelAv(_lastModelAv); } catch { }
        };
        // 11.3 合成材质宿主判定不可用（合成器/反射成员缺失）→ 同样重渲染一次，回退系统原生背板。
        FloatScheduleWinUi11MaterialHost.OnUnavailable = () =>
        {
            try { _logger.LogWarning("悬浮窗材质：Avalonia 11.3 合成材质不可用，已回退系统原生背板。原因：{Reason}", FloatScheduleWinUi11MaterialHost.LastError); } catch { }
            try { if (_lastModelAv != null) PublishModelAv(_lastModelAv); } catch { }
        };
        // 合成器首帧就绪 → 立刻重渲染，让亚克力 / 云母在启动时就挂上（不用等下一次数据推送）
        FloatScheduleWinUi11MaterialHost.OnRetry = () =>
        {
            try { if (_lastModelAv != null) PublishModelAv(_lastModelAv); } catch { }
        };

        // 【随机窗口名】窗口建立时按设置应用标题（RandomTitle 开=随机串，关=默认标题）
        ApplyRandomTitleAv();
    }

    private void ShowWindow()
    {
        // 【独立进程模式】开关开启即禁止显示进程内窗口（UpdateProgress 500ms Tick 会反复走到这里）
        if (IndependentRequested) return;
        if (_window == null) EnsureWindow();
        if (_window == null) return;
        if (!_window.IsVisible)
        {
            try { _window.Show(); } catch { }
        }
        PingRenderKeepAliveAv();   // 显示：画面刚变化，唤醒按需渲染保温
        ApplyWindowLayer();
    }

    private void HideWindow()
    {
        _glassSampleAllowedAv = false;   // 窗口不可见：停止液态玻璃采样（恢复显示并稳定后再放行）
        try { _window?.Hide(); } catch { }
        StopRenderKeepAliveAv();   // 窗口隐藏：无需再保温（重新显示时由 ShowWindow 重新挂上）
    }

    /// <summary>放行液态玻璃背景采样，并在窗口已可见时立刻补采一帧
    /// （隐藏 / 隐藏·显示过渡动画结束后调用；过渡期间窗口在屏幕外，抓到的帧不可用）。</summary>
    private void ResumeGlassSamplingAv()
    {
        _glassSampleAllowedAv = true;
        if (!IsCapturedBackdropMatAv(ResolveMaterialAv()) || _window?.IsVisible != true) return;
        // 【作废旧帧】隐藏期间卡片尺寸/位置可能都变过，恢复显示前那一帧折射内容不再可信
        //   （典型表现：内容放大、错位、带黑块）。先作废并立刻换回近似玻璃层，
        //   等第一帧新采样提交后由"内容有/无翻转"机制自动重套成满血液态玻璃。
        _glassAv.InvalidateContent();
        _glassContentPublishedAv = false;
        if (_lastModelAv != null) PublishModelAv(_lastModelAv);
        // 【立刻重置捕获排除】窗口隐藏-显示后，DWM 侧此前设置的捕获亲和性会失效——抓到的整块纯黑，
        //   要等"连续黑帧"兜底逻辑兜回来才会恢复（表现为恢复显示后要等一会儿折射才回来）。
        //   这里先主动归还，下一帧抓帧会重新设置亲和性，恢复显示后第一帧就能抓到干净画面。
        _glassAv.ReleaseCaptureExclusion();
        _ = RefreshGlassBackdropAvAsync();
    }

    /// <summary>显式 / 事件驱动的层级应用（不受置底竞争防护约束，必须落实）。</summary>
    private void ApplyWindowLayer() => ApplyWindowLayer(opportunistic: false);

    /// <summary>
    /// 应用窗口层级（置顶 / 置底）。
    /// </summary>
    /// <param name="opportunistic">
    /// true 表示由周期定时器发起的"机会式"刷新：置底时会受置底竞争防护约束
    /// （最小间隔 + 检测到竞争后让出），避免与其它置底窗口互相反复抢占 Z 序造成高频闪烁。
    /// false 表示显式/事件驱动调用（显示窗口、失焦、本窗 Z 序被改、设置变更等），必须无条件落实。
    /// </param>
    private void ApplyWindowLayer(bool opportunistic)
    {
        if (_window == null) return;
        // 【修复 Issue 1】重入计数器 +1（嵌套/异常安全：即使中途 return/throw 也 finally -1）
        //   Mode 0 WM_WINDOWPOSCHANGED 钩子检测本字段 >0 时抑制 Post，防止"自己 Apply→SetWindowPos→WM_WINDOWPOSCHANGED→Post Apply"无限循环
        System.Threading.Interlocked.Increment(ref _inApplyWindowLayerAv);
        try
        {
            // 【修复：触摸拖动后桌面闪烁】拖动期间抑制 z-order/exstyle 重设：
            //  否则 50ms/1ms 定时器会在窗口被 SetWindowPos 移动的同时再 SetWindowPos(HWND_TOPMOST/BOTTOM)，
            //  与拖动位移争抢 DWM 桌面合成 → 桌面图标/悬浮窗反复重绘闪烁。
            //  拖拽结束（EndDragAv）会先置 false 再调用本方法恢复 z-order，故拖动暂停重设安全无副作用。
            if (_suppressTopmostRefreshAv) return;
            var layer = _settings.FloatingScheduleWindowLayer;
#if WINDOWS
            try
            {
                var hwnd = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (hwnd != IntPtr.Zero)
                {
                    if (layer == FloatingScheduleWindowLayer.Topmost)
                    {
                        // 置顶：清除 WS_EX_NOACTIVATE（允许交互激活）——扩展样式统一收敛，
                        //  顺带保证 LAYERED/TRANSPARENT/TOOLWINDOW 等位未被 Avalonia 覆盖丢失；
                        //  ApplyExStylesAv 内部"值相同不写"，高频 Tick 下不会强制 DWM 重评估导致闪烁。
                        try { ApplyExStylesAv(); } catch { }
                        // 【修复闪烁·z-order 条件断言（闪烁主因）】GetWindow(GW_HWNDFIRST)==hwnd 说明本窗口已处于
                        //  z-order 链顶端 → 稳态下直接跳过 SetWindowPos，消除"每 50ms/1ms 重设 z-order → DWM 反复
                        //  重合成 → 窗口闪烁"。仅当被其它 topmost 窗口抢占（first != hwnd）时才重设一次，重设后下一
                        //  Tick 即恢复稳态，调用频率从 20~1000 次/秒降到"仅实际变化时"。GetWindow 失败返回 Zero → 保守重设。
                        bool needTopAv = true;
                        try { needTopAv = GetWindow(hwnd, GW_HWNDFIRST_AV) != hwnd; } catch { }
                        if (needTopAv)
                            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE |
                                SWP_NOSENDCHANGING_AV | SWP_NOOWNERZORDER_AV | SWP_NOREPOSITION_AV);
                    }
                    else
                    {
                        // 【★ 彻底置底】
                        //  1) 扩展样式统一收敛：置底时置 WS_EX_NOACTIVATE（点击/拖拽不激活 → 永不被 Windows
                        //     提升 z-order；激活提升是置底失效主因），同时校验其他样式位未被覆盖。
                        //  2) 完整 SWP 标志（对齐 ClassIsland Bottommost）：SWP_NOSENDCHANGING/SWP_NOOWNERZORDER/
                        //     SWP_NOREPOSITION 防止递归 WM_WINDOWPOSCHANGING 与 owner 窗口被连带重排。
                        try { ApplyExStylesAv(); } catch { }
                        // 【修复闪烁·真实 Z 序探测】已确认在底层 → 跳过 SetWindowPos（同上）。
                        //  不能用 GetWindow(GW_HWNDLAST)==hwnd：链底是桌面 Shell（Progman/WorkerW），
                        //  正确置底时本窗永远不等于链底 → 恒定误判"被抬起" → 每 50ms/1ms 重设一次 z-order
                        //  → DWM 反复重合成 → 高频闪烁。改为向下扫描本窗之下是否存在"其它进程的普通可见窗口"。
                        // 【修复闪烁·置底竞争】机会式（定时器）置底还要过竞争防护闸门：
                        //  存在另一个置底窗口时二者会互相判定"被抬起"并交替压底，必须限频/让出。
                        bool needBottomAv = IsRaisedAboveForeignWindowAv(hwnd);
                        if (needBottomAv && (!opportunistic || AllowOpportunisticBottomPushAv()))
                            SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0,
                                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE |
                                SWP_NOSENDCHANGING_AV | SWP_NOOWNERZORDER_AV | SWP_NOREPOSITION_AV);
                    }
                    return;
                }
            }
            catch { }
#endif
            // 非 Windows 或 hwnd 获取失败：只支持 Topmost 属性
            try { _window.Topmost = layer == FloatingScheduleWindowLayer.Topmost; } catch { }
        }
        finally
        {
            System.Threading.Interlocked.Decrement(ref _inApplyWindowLayerAv);
        }
    }

#if WINDOWS
    /// <summary>
    /// 机会式置底的竞争防护闸门：仅在低频兜底刷新（周期定时器）路径上使用。
    /// ① 最小间隔限制抢占频率；② 统计窗口期内抢占次数，超阈值即认定"多个置底窗口在互相抢占"，
    /// 永久让出周期抢占并写日志告警——此后只由事件驱动路径（显示窗口、失焦、本窗 Z 序被改、
    /// 前台切换、设置变更）落实置底，那些路径由真实转换触发，不会自激振荡。
    /// </summary>
    private bool AllowOpportunisticBottomPushAv()
    {
        if (_bottomContentionYieldedAv)
            return false;

        var now = Environment.TickCount64;
        if (now - _lastOpportunisticPushTickAv < OpportunisticBottomMinIntervalMsAv)
            return false;

        _lastOpportunisticPushTickAv = now;
        _opportunisticPushTicksAv.Enqueue(now);

        var windowMs = (long)BottomContentionWindowAv.TotalMilliseconds;
        while (_opportunisticPushTicksAv.Count > 0 && now - _opportunisticPushTicksAv.Peek() > windowMs)
            _opportunisticPushTicksAv.Dequeue();

        if (_opportunisticPushTicksAv.Count >= BottomContentionPushThresholdAv)
        {
            _bottomContentionYieldedAv = true;
            _opportunisticPushTicksAv.Clear();
            _logger.LogWarning(
                "检测到多个窗口同时在抢占桌面底层（置底竞争），已停止周期性置底，改由事件驱动维护以避免闪烁");
        }

        return true;
    }

    /// <summary>
    /// 【真实 Z 序探测·置底】沿 z-order 向下（GW_HWNDNEXT）扫描本窗之下的窗口，
    /// 返回"本窗是否已被抬离最底层"（仅 true 才需要 SetWindowPos(HWND_BOTTOM)）。
    ///  为什么探测真实 Z 序，而不是记一个"已置底"布尔标志：窗口被抬离底层的路径不一定伴随本窗焦点事件
    ///  （其它程序最小化/还原、Shell 重排 Z 序、Alt+Tab 等由系统直接改 z-order），布尔标志会永久失真，
    ///  导致窗口赖在前面再也压不回去。
    ///  为什么不能只判断"链底是不是自己"：正确置底时本窗之下必然还有桌面 Shell 窗口（Progman/WorkerW），
    ///  必须按类名排除，否则永远判定"被抬起" → 每 Tick 无谓 SetWindowPos → 回到高频闪烁。
    ///  方向必须向下：若误扫上方（GW_HWNDPREV），正常置底状态也会命中"上方有普通窗口"，永远判定被抬起。
    ///  必须排除"不可激活窗口"（WS_EX_NOACTIVATE）：它们是与本窗同类的桌面面板/覆盖层（其它置底悬浮窗
    ///  即属此类），本窗位于其上方无害；若不排除，多个置底窗口会互相判定"被抬起"而反复压底，
    ///  形成 Z 序争夺战 → 高频闪烁（Rainmeter 官方文档记载同层窗口互相主动抢占会 flicker）。
    /// </summary>
    private static bool IsRaisedAboveForeignWindowAv(IntPtr hwnd)
    {
        try
        {
            var below = GetWindow(hwnd, GW_HWNDNEXT_AV);   // GW_HWNDNEXT = z-order 中更靠下的窗口
            while (below != IntPtr.Zero)
            {
                if (IsWindowVisible(below) && !IsShellOrOwnProcessWindowAv(below))
                {
                    var exStyle = (int)(long)GetWindowLong(below, GWL_EXSTYLE);
                    // 跳过置顶窗口（永远在普通层之上）与不可激活窗口（同类的桌面面板/覆盖层）
                    if ((exStyle & WS_EX_TOPMOST_AV) == 0 && (exStyle & WS_EX_NOACTIVATE_AV) == 0)
                        return true;   // 本窗之下还有其它进程的普通可交互窗口 → 不在底层
                }
                below = GetWindow(below, GW_HWNDNEXT_AV);
            }
        }
        catch { /* 探测异常：保守返回 false（不重设），避免误触发 DWM 重排；层级仍有钩子/定时器兜底 */ }
        return false;
    }

    /// <summary>
    /// 桌面 Shell 窗口（Progman/WorkerW/Shell_TrayWnd/Shell_SecondaryTrayWnd）或本进程窗口：
    /// 它们位于正确置底窗口之下属正常状态，不构成"把本窗抬起来"，扫描时应跳过。
    /// </summary>
    private static bool IsShellOrOwnProcessWindowAv(IntPtr hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == OwnProcessIdAv) return true;
            var sb = new System.Text.StringBuilder(64);
            if (GetClassName(hwnd, sb, sb.Capacity) <= 0) return false;
            return sb.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
        }
        catch { return true; }   // 取不到信息 → 视为无关窗口：宁可漏判，也不误触发重排造成闪烁
    }

    private static void HideFromAltTabWin32(Window w)
    {
        var hwnd = w.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return;

        // 用户文档 要点2：Per-Monitor V2 DPI 兜底（与 WPF 端 OnWindowLoaded 对齐）
        try { SetWindowDpiAwarenessContext(hwnd, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2_AV); } catch { /* ignore */ }
        try { SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2_AV); } catch { /* ignore */ }

        // Alt+Tab 隐藏（WS_EX_TOOLWINDOW）等位已统一由
        // ComputeDesiredExStyleAv/ApplyExStylesAv 管理（样式被 Avalonia 抹掉时由 WindowStylesCallback
        // 注入 + 窗口 Activated 事件 + 层级定时器自愈补回），此处不再重复 SetWindowLong，
        // 仅保留 Per-Monitor V2 DPI 兜底。
    }
#endif

    // ===================== 拖拽（统一指针事件模型：鼠标 / 触摸 / 数位板笔 共用一套）=====================
    //  为什么放弃 Win32 HTCAPTION（方案A）与 Window.BeginMoveDrag：
    //   1) HTCAPTION（ReleaseCapture + SendMessage WM_NCLBUTTONDOWN/HTCAPTION）只走"鼠标"消息链路，
    //      触摸（WM_POINTER/WM_TOUCH）与数位板笔无法进入该模态拖拽循环 → 触摸屏拖不动；
    //   2) Window.BeginMoveDrag 在 Avalonia Win32 后端内部 Post 到 Dispatcher 异步执行"捕获鼠标"，
    //      触摸指针无法完成捕获 → 异步抛 InvalidOperationException("BeginMoveDrag Failed")，try/catch 捕不到
    //      → 冒泡成宿主 ClassIsland Critical 崩溃（2026/9/1 9:48:59 日志）。
    //  统一模型（参考 UWP/WinUI PointerPressed/Moved/Released + Capture）：
    //   Avalonia 的鼠标、触摸、笔都触发同一套 PointerXxx 路由事件，故一套手动拖拽即可同时支持三种设备：
    //   Down 时 Capture 指针并记录"按下瞬间指针屏幕像素位 + 窗口像素位"，Move 时按指针屏幕位移写 Window.Position，
    //   Up / CaptureLost 收尾。坐标全程用物理像素（PointToScreen 与 Window.Position 同单位），DPI/跨屏天然正确。

    /// <summary>
    /// 果冻效果是否生效：开关打开 且 当前有效材质为液态玻璃。
    /// 为什么限定液态玻璃：果冻靠"内容形变"做视觉反馈，其它材质（半透明/云母/亚克力/古卷/图片）
    /// 形变时会露出卡片边缘的空隙，只有实时抓帧的液态玻璃背景能自然跟随。
    /// </summary>
    private bool IsJellyEnabledAv() => _settings.FloatingScheduleJellyEnabled && ResolveMaterialAv() == 3;

    /// <summary>复位果冻形变并停掉回弹定时器（关闭开关 / 材质切走液态玻璃 时调用）。</summary>
    private void ResetJellyAv()
    {
        _jelly.Reset();
        _jellyTimer?.Stop();
        JellyScaleAv.ScaleX = 1;
        JellyScaleAv.ScaleY = 1;
        EndJellySizingAv();
    }

    /// <summary>
    /// 拖动开始：记录基准尺寸/位置，并冻结内容尺寸。
    /// 为什么必须冻结内容：窗口变大后若内容仍按新宽度重新布局，文字会重新换行，再叠加 RenderTransform 就是双重变形。
    /// </summary>
    private void BeginJellySizingAv()
    {
        if (_window == null || _containerBorder == null || !IsJellyEnabledAv()) return;
        // 上一次回弹未收敛时，EndJellySizingAv 会把模式还原成自动 → 这里重新切回 Manual，
        // 否则 SizeToContent 会忽略下面写的 Width/Height，窗口尺寸就跟不上形变了。
        if (_window.SizeToContent != SizeToContent.Manual) _window.SizeToContent = SizeToContent.Manual;
        double w = _containerBorder.Bounds.Width, h = _containerBorder.Bounds.Height;
        if (w < 4 || h < 4)
        {
            var cs = _window.ClientSize;
            w = cs.Width;
            h = cs.Height;
        }
        if (w < 4 || h < 4) return;
        _jellyBaseDipAv = new Size(w, h);
        _jellyAnchorPxAv = _window.Position;
        _jellyAppliedSxAv = 1;
        _jellyAppliedSyAv = 1;
        _jellyAppliedPosAv = _jellyAnchorPxAv;
        _jellyAppliedPosValidAv = true;
        _jellySizingAv = true;
        // 形变会让窗口尺寸越出 Min/MaxWidth → 临时放宽，否则窗口被钳制而内容照样缩放 → 裁边
        _jellyPreMinWidthAv = _window.MinWidth;
        _jellyPreMaxWidthAv = _window.MaxWidth;
        _window.MinWidth = 0;
        _window.MaxWidth = double.PositiveInfinity;
        // 内容居中：缩放原点（中心）与窗口中心重合，中心锚定公式才成立
        _jellyPreHAlignAv = _containerBorder.HorizontalAlignment;
        _jellyPreVAlignAv = _containerBorder.VerticalAlignment;
        _containerBorder.HorizontalAlignment = HorizontalAlignment.Center;
        _containerBorder.VerticalAlignment = VerticalAlignment.Center;
        _containerBorder.Width = w;
        _containerBorder.Height = h;
        JellyScaleAv.ScaleX = 1;
        JellyScaleAv.ScaleY = 1;
    }

    /// <summary>形变结束：窗口尺寸/位置/SizeToContent/内容尺寸全部回到基准，保证最终窗口矩形与形变前完全一致。</summary>
    private void EndJellySizingAv()
    {
        if (!_jellySizingAv) return;
        _jellySizingAv = false;
        JellyScaleAv.ScaleX = 1;
        JellyScaleAv.ScaleY = 1;
        if (_window == null) return;
        // 还原宽度限制必须早于写回尺寸（MaxWidth 会钳制 Width 赋值）
        _window.MinWidth = _jellyPreMinWidthAv;
        _window.MaxWidth = _jellyPreMaxWidthAv;
        if (_containerBorder != null)
        {
            _containerBorder.HorizontalAlignment = _jellyPreHAlignAv;
            _containerBorder.VerticalAlignment = _jellyPreVAlignAv;
            _containerBorder.Width = double.NaN;    // 解冻：交回 SizeToContent 自动测量
            _containerBorder.Height = double.NaN;
        }
        try
        {
            _window.Width = double.NaN;    // 窗口也要回到"由内容决定尺寸"，否则会永久卡在基准尺寸
            _window.Height = double.NaN;
            if (_window.SizeToContent != _preDragAvSizeMode) _window.SizeToContent = _preDragAvSizeMode;
            if (_window.Position != _jellyAnchorPxAv) _window.Position = _jellyAnchorPxAv;
            _jellyAppliedPosAv = _jellyAnchorPxAv;
            _jellyAppliedPosValidAv = true;
        }
        catch (Exception ex) { _logger.LogDebug(ex, "果冻形变还原窗口尺寸/位置失败，忽略。"); }
        RefreshEdgeGeometryOnResizeAv();   // 尺寸刚恢复：贴边隐藏位按真实尺寸重算一次
        ScheduleEdgeEvalAv();              // 回弹期间被跳过的贴边评估在这里补上
        PingRenderKeepAliveAv();
    }

    /// <summary>拖动帧提交点：把基准锚点更新到本帧目标位，再按当前形变落窗口尺寸/位置/缩放。</summary>
    private void ApplyJellyFrameAv(PixelPoint anchorPx)
    {
        _jellyAnchorPxAv = anchorPx;
        ApplyJellyScaleAv();
    }

    private void ApplyJellyScaleAv()
    {
        if (!_jellySizingAv || _window == null)
        {
            // 不在形变状态：只保证内容变换回到 1:1，不动窗口尺寸/位置
            if (Math.Abs(JellyScaleAv.ScaleX - 1) < 1e-5 && Math.Abs(JellyScaleAv.ScaleY - 1) < 1e-5) return;
            JellyScaleAv.ScaleX = 1;
            JellyScaleAv.ScaleY = 1;
            return;
        }
        // 【量化到 0.01 台阶】窗口尺寸一变，液态玻璃采样缓冲就要重建；逐帧改尺寸会每帧重建 → 掉帧/拖影。
        double sx = Math.Max(0.90, Math.Round(_jelly.ScaleX, 2));
        double sy = Math.Max(0.90, Math.Round(_jelly.ScaleY, 2));
        if (Math.Abs(sx - _jellyAppliedSxAv) > 1e-6 || Math.Abs(sy - _jellyAppliedSyAv) > 1e-6)
        {
            _jellyAppliedSxAv = sx;
            _jellyAppliedSyAv = sy;
            // 基准是 DIP，窗口 Width/Height 也是 DIP → 直接相乘，无需物理像素换算
            _window.Width = Math.Max(1, _jellyBaseDipAv.Width * sx);
            _window.Height = Math.Max(1, _jellyBaseDipAv.Height * sy);
        }
        // 内容缩放写"真实量化值"：内容最终尺寸 = 基准 × 量化比例 = 窗口尺寸 → 不裁边也不露白
        JellyScaleAv.ScaleX = sx;
        JellyScaleAv.ScaleY = sy;
        ApplyJellyAnchorPositionAv();
    }

    /// <summary>
    /// 中心锚定：窗口左上角按 (新尺寸-基准尺寸)/2 反向补偿，让卡片视觉中心固定在拖动落点上
    /// （否则窗口只在右下方"长大"，形变看起来像整块往右下漂移）。
    /// </summary>
    private void ApplyJellyAnchorPositionAv()
    {
        if (_window == null) return;
        double sc = _window.RenderScaling <= 0 ? 1.0 : _window.RenderScaling;
        int dx = (int)Math.Round((_jellyBaseDipAv.Width * _jellyAppliedSxAv - _jellyBaseDipAv.Width) * sc / 2.0);
        int dy = (int)Math.Round((_jellyBaseDipAv.Height * _jellyAppliedSyAv - _jellyBaseDipAv.Height) * sc / 2.0);
        var pos = new PixelPoint(_jellyAnchorPxAv.X - dx, _jellyAnchorPxAv.Y - dy);
        if (_jellyAppliedPosValidAv && pos == _jellyAppliedPosAv) return;   // 同值不写，避免无谓的平台 Move
        _jellyAppliedPosAv = pos;
        _jellyAppliedPosValidAv = true;
        try { _window.Position = pos; } catch { }
    }

    private void ContainerBorder_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_window == null) return;
        // 点击穿透模式下，完全禁止任何本地交互（也包含拖拽），保证用户点击一定会穿透到下方窗口。
        if (_settings.FloatingScheduleClickThrough) return;
        // 隐藏/显示过渡动画期间禁止拖拽：动画正在移动窗口，此时接管位置会造成位置异常。
        if (_hideAnimActiveAv) return;

        var point = e.GetCurrentPoint(_containerBorder);
        // 仅响应：鼠标左键按下 / 触摸 / 笔（数位板）。右键、中键不拖拽。
        bool isMouseLeft = e.Pointer.Type == PointerType.Mouse && point.Properties.IsLeftButtonPressed;
        bool isTouchOrPen = e.Pointer.Type == PointerType.Touch || e.Pointer.Type == PointerType.Pen;
        if (!isMouseLeft && !isTouchOrPen) return;

        // 已有拖拽进行中（另一指针正在拖）→ 忽略多指/多设备的第二触点，避免争抢位置。
        if (_dragActiveAv) return;

        try
        {
            // 【按下瞬间】先唤醒渲染帧保温：让紧随其后的 SizeToContent 切换、布局与重绘落在同一合成帧。
            PingRenderKeepAliveAv();
            // 冻结 SizeToContent.Auto：否则拖动过程中若 Auto 测量触发，会让透明悬浮窗每移动一次重测量 → 桌面合成器抖动
            // 上一次果冻回弹尚未收敛时窗口本来就被切成 Manual → 不能把 Manual 记成"用户原模式"（否则会永久失去自动尺寸）
            if (!_jellySizingAv) _preDragAvSizeMode = _window.SizeToContent;
            if (SizeToContent.Manual != _window.SizeToContent) _window.SizeToContent = SizeToContent.Manual;

            _dragActiveAv = true;
            _dragPointerAv = e.Pointer;
            _suppressTopmostRefreshAv = true;   // 【修复：拖动闪烁】拖动期间抑制 z-order/exstyle 重设（EndDragAv 恢复）
            // 【隐藏/显示过渡动画】用户开始拖动 → 取消动画并让内容立即完全可见（隐藏条件由 500ms Tick 重评）
            CancelHideShowAv();
            // 【拖动期间不运行贴边隐藏倒计时】拖动开始立即取消任何挂起的延迟滑出倒计时：
            //  否则延迟=0 时倒计时随时会归零、把窗口滑出隐藏，与正在进行的拖动打架。
            //  （拖动结束后 EndDragAv → ScheduleEdgeEvalAv 会按"松手位置"重新评估，非贴边则不隐藏）
            try { _edgeSlideOutDelayCtsAv?.Cancel(); } catch { }
            _edgeSlideOutPendingAv = false;
            _lastDragMoveTsAv = 0;      // 【拖动 CPU 节流】首个 Moved 事件立即应用
            _dragPendingValidAv = false;
            // 【果冻效果】拖动开始：先把变换挂到根 Border 上并复位（以中心为缩放原点，避免向一侧偏移），
            //   同时清空时间基准与残留弹簧，保证本次拖动从"无形变"起算。
            if (IsJellyEnabledAv() && _containerBorder != null)
            {
                _containerBorder.RenderTransformOrigin = RelativePoint.Center;
                _containerBorder.RenderTransform = JellyScaleAv;
                _jelly.Reset();
                _jellyLastTs = 0;
                _jellyTimer?.Stop();
                JellyScaleAv.ScaleX = 1;
                JellyScaleAv.ScaleY = 1;
                // 上一次回弹未收敛：先还原窗口尺寸/位置，否则会把形变后的尺寸记成新基准
                // 【修复"按下瞬间瞬移"】还原前把锚点对齐当前实际位置：
                //   EndJellySizingAv 会把窗口写回 _jellyAnchorPxAv，而那是上一次拖动留下的旧锚点 → 一按下就整块搬走。
                if (_jellySizingAv) _jellyAnchorPxAv = _window.Position;
                EndJellySizingAv();
                // 记录基准尺寸/位置并冻结内容尺寸：此后窗口尺寸跟随形变（整块玻璃一起弹性变形）
                BeginJellySizingAv();
            }
            // 【高刷适配】按窗口所在显示器的刷新率取位置提交阈值（60Hz 保持约 60fps，120/144/240Hz 相应提高）。
            _dragThrottleMsAv = FloatScheduleDisplayRefresh.GetDragThrottleMs(
                _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
            _dragScreenBoundsAv = null;   // 让首次 Moved 按实际屏幕记录（跨屏后重算）
            // 按下瞬间：指针真实屏幕像素位置 + 窗口像素位置（作为绝对位移基准）
            _dragStartScreenPxAv = _window.PointToScreen(e.GetPosition(_window));
            // 【硬化】位移基准取 Win32 真实窗口矩形（权威值）而非托管 Position 缓存：
            //   即使按下流程里还有别处写过 Position，位移起点也永远是"窗口此刻真实所在位置"，结构上不再可能瞬移。
            var dragHwndAv = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            _dragStartWindowPxAv = dragHwndAv != IntPtr.Zero && GetWindowRect(dragHwndAv, out var dragStartRectAv)
                ? new PixelPoint(dragStartRectAv.Left, dragStartRectAv.Top)
                : _window.Position;
            StartGlassVSyncAv();              // 位移帧同步：拖动开始时启动渲染帧节拍（位置与背景在同一渲染帧提交）
            _glassFrameSyncSessionAv++;       // 新一次拖动：作废上一次拖动遗留的异步"位置提交"任务

            try { e.Pointer.Capture(_containerBorder); }
            catch (Exception ex) { _logger.LogDebug(ex, "统一拖拽 Capture 失败，将依赖事件冒泡继续。"); }

            try { e.Handled = true; } catch { }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "统一拖拽启动失败，安全忽略。");
            EndDragAv();   // 回滚状态（含恢复 SizeToContent）
        }
        // 注意：不在这里恢复 SizeToContent —— 拖拽在 PointerPressed 返回后仍要继续，
        //   结束统一由 PointerReleased / PointerCaptureLost → EndDragAv 处理。
    }

    // 【统一拖拽】PointerMoved：指针真实屏幕像素位移叠加到按下时的窗口位置。
    //   PointToScreen(e.GetPosition(_window)) 恒等于"指针当前真实屏幕像素位"（与窗口自身位置无关），
    //   故位移 = 当前 - 按下，纯指针移动量；新窗口位 = 按下窗口位 + 位移。以按下瞬间为绝对基准，避免增量漂移/DPI 回环。
    //   【CPU 节流】触摸/笔事件 120~240Hz，每事件写 Position 触发布局+合成 → 节流到 ~60fps；
    //   被丢弃的尾帧记录到 _dragPendingPosAv，EndDrag（Released/CaptureLost）时补应用，位置不丢。
    //   【不出屏】目标位置 clamp 到所在屏幕工作区（窗口完整可见）；贴边隐藏激活时跳过 clamp
    //   （隐藏态窗口本来就要移出屏，由贴边状态机管理）。
    private void ContainerBorder_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragActiveAv || _window == null) return;
        if (_dragPointerAv != null && !ReferenceEquals(e.Pointer, _dragPointerAv)) return;

        try
        {
            PingRenderKeepAliveAv();   // 拖动：位置在变，保持渲染帧热
            var curScreenPx = _window.PointToScreen(e.GetPosition(_window));
            // 【果冻效果】必须放在下面所有提前 return（帧同步/节流丢弃本帧）之前：形变按指针速度累积，
            //   与窗口位置是否在本帧提交无关，漏采样会让速度估计失真。
            //   注意：这里只喂数学、不写 ScaleTransform —— 指针事件可达 240Hz，而位置只在提交帧落一次，
            //   逐事件改变换会让窗口原地"抽搐"（见 FloatScheduleJelly 顶部约定）。
            if (IsJellyEnabledAv())
            {
                long jellyNow = System.Diagnostics.Stopwatch.GetTimestamp();
                double dtMs = _jellyLastTs != 0
                    ? (jellyNow - _jellyLastTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency
                    : 0;
                _jelly.OnDrag(curScreenPx.X, curScreenPx.Y, dtMs);
                _jellyLastTs = jellyNow;
            }
            var target = new PixelPoint(
                _dragStartWindowPxAv.X + (curScreenPx.X - _dragStartScreenPxAv.X),
                _dragStartWindowPxAv.Y + (curScreenPx.Y - _dragStartScreenPxAv.Y));
            target = ClampDragTargetToScreenAv(target);

            // 【位移帧同步】开启时：本帧位置只记入 pending，由渲染帧钩子在下一个渲染帧（渲染之前）
            //   把"窗口位置 + 玻璃背景"一起提交（位移帧与渲染帧一一对应 → 不抖）。节拍即渲染帧，无需 16ms 节流。
            if (IsGlassVSyncActiveAv())
            {
                _dragPendingPosAv = target;
                _dragPendingValidAv = true;
                e.Handled = true;
                return;
            }

            // 【帧率修复 + 高刷适配】节流时基必须用 Stopwatch（Environment.TickCount64 的分辨率约 15.6ms，
            //   用它做 "<16ms" 判断会稳定地跳一拍变成 ~31ms ≈32fps）；间隔则取自当前显示器刷新率。
            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_lastDragMoveTsAv != 0 &&
                (nowTs - _lastDragMoveTsAv) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < _dragThrottleMsAv)
            {
                _dragPendingPosAv = target;
                _dragPendingValidAv = true;
                e.Handled = true;
                return;
            }
            _lastDragMoveTsAv = nowTs;
            _dragPendingValidAv = false;
            ApplyDragFrameAv(target);
            e.Handled = true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "统一拖拽更新窗口位置失败，结束本次拖拽。");
            EndDragAv();
        }
    }

    /// <summary>
    /// 【拖动不出屏（多屏版）】把拖拽目标位置 clamp 到"所有显示器可用区域的并集包围盒"，
    /// 而不是窗口当前所在那台显示器的工作区——旧写法会把窗口死死夹在当前屏边缘，永远拖不到另一台显示器。
    /// 可用区域按层级取：置顶窗口在任务栏之上，用显示器物理边界（含任务栏条带），可拖到屏幕物理边缘；
    /// 置底窗口在任务栏之下，仍用工作区，否则底部会被任务栏永久遮住。
    /// 贴边隐藏不受影响：窗口仍可停到某台显示器的外缘（距离=0）→ 拖完正常触发贴边滑出；
    /// 显示器之间的内部分界线由 <see cref="IsEdgeFacingAnotherScreenAv"/> 判定并跳过（不触发贴边隐藏）。
    /// 取不到屏幕/尺寸信息时原样返回（功能降级但不阻塞拖动）。
    /// </summary>
    private PixelPoint ClampDragTargetToScreenAv(PixelPoint target)
    {
        try
        {
            if (_window == null) return target;
            var screens = _window.Screens;
            var current = screens?.ScreenFromWindow(_window);
            if (screens == null || current == null) return target;
            RefreshDragFrameIntervalAv(current.Bounds);   // 跨屏拖动：切到不同刷新率的屏幕时随屏调整提交间隔
            if (!TryGetWindowDeviceSizeAv(out int w, out int h)) return target;
            // 【置顶可压任务栏】置顶窗口的 z 序在任务栏之上，可用整个显示器物理区域
            bool allowOverTaskbar = _settings.FloatingScheduleWindowLayer == FloatingScheduleWindowLayer.Topmost;
            int minX = int.MaxValue, minY = int.MaxValue, maxRight = int.MinValue, maxBottom = int.MinValue;
            foreach (var s in screens.All)
            {
                var wa = allowOverTaskbar ? s.Bounds : s.WorkingArea;
                minX = Math.Min(minX, wa.X);
                minY = Math.Min(minY, wa.Y);
                maxRight = Math.Max(maxRight, wa.X + wa.Width);
                maxBottom = Math.Max(maxBottom, wa.Y + wa.Height);
            }
            if (minX == int.MaxValue) return target;
            // Math.Clamp 要求 min<=max：窗口比并集还大时退化为贴左上角，避免抛 ArgumentException
            int maxX = Math.Max(minX, maxRight - w);
            int maxY = Math.Max(minY, maxBottom - h);
            return new PixelPoint(
                Math.Clamp(target.X, minX, maxX),
                Math.Clamp(target.Y, minY, maxY));
        }
        catch { return target; }
    }

    /// <summary>
    /// 该边是否"朝向另一台显示器"（显示器之间的内部分界线）。
    /// 是 → 不允许在此贴边隐藏：否则窗口会沿着分界线滑出，表现为卡在屏幕边缘/闪到另一块屏上。
    /// 用显示器物理边界（Bounds）判定（工作区会被任务栏内缩），容忍 1px 取整误差；
    /// 只有"另一台显示器在该方向上的投影与窗口有重叠"才算相邻（斜向摆放的另一台屏不影响本边）。
    /// </summary>
    private bool IsEdgeFacingAnotherScreenAv(string side, PixelRect wa, PixelPoint pos, int w, int h)
    {
        try
        {
            var all = _window?.Screens?.All;
            if (all == null || all.Count <= 1) return false;
            const int tol = 1;
            foreach (var s in all)
            {
                var b = s.Bounds;
                bool yOverlap = b.Y < pos.Y + h && b.Y + b.Height > pos.Y;
                bool xOverlap = b.X < pos.X + w && b.X + b.Width > pos.X;
                switch (side)
                {
                    case "left":
                        if (yOverlap && b.X + b.Width <= wa.X + tol) return true;
                        break;
                    case "right":
                        if (yOverlap && b.X >= wa.X + wa.Width - tol) return true;
                        break;
                    case "top":
                        if (xOverlap && b.Y + b.Height <= wa.Y + tol) return true;
                        break;
                    case "bottom":
                        if (xOverlap && b.Y >= wa.Y + wa.Height - tol) return true;
                        break;
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 按拖动当前所在屏幕重算位置提交间隔（只在换屏时真正检测刷新率，PointerMoved 里仅比较矩形，不调 Win32）。
    /// </summary>
    private void RefreshDragFrameIntervalAv(PixelRect bounds)
    {
        if (_dragScreenBoundsAv == bounds) return;
        _dragScreenBoundsAv = bounds;
        IntPtr hwnd = IntPtr.Zero;
        try { hwnd = _window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero; } catch { }
        _dragThrottleMsAv = FloatScheduleDisplayRefresh.GetDragThrottleMs(hwnd);
    }

    // 【统一拖拽】指针失去捕获（如系统弹窗抢走）→ 立即收尾，防止状态残留。
    private void ContainerBorder_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_dragActiveAv) return;
        if (_dragPointerAv != null && !ReferenceEquals(e.Pointer, _dragPointerAv)) return;
        EndDragAv();
    }

    // 【统一拖拽】收尾：释放标记 + 恢复 SizeToContent + 补 z-order + 保存位置 + 贴边评估。
    //   幂等：_dragActiveAv=false 时直接返回（Released 与 CaptureLost 可能先后触发）。
    private void EndDragAv()
    {
        if (!_dragActiveAv) return;
        _dragActiveAv = false;
        _suppressTopmostRefreshAv = false;   // 【修复：拖动闪烁】恢复 z-order 刷新（紧随其后的 ApplyWindowLayer 会重设一次）
        try { _dragPointerAv?.Capture(null); } catch { }
        _dragPointerAv = null;
        StopGlassVSyncAv();   // 位移帧同步：拖动结束即停渲染帧节拍，此后不会再有节拍回调插入
        PingRenderKeepAliveAv();   // 松手：让落位与收尾绘制走完再睡
        if (_glassCommitPendingAv) { _glassCommitPendingAv = false; _glassAv.Commit(); }   // 未提交的采样帧直接落地

        // 【果冻效果】松手收尾（放在 _window 判空之前：即便窗口已销毁也要把形变复位，避免下次显示带着拉伸）。
        //   启用且确有形变 → 交给 144Hz 定时器跑欠阻尼弹簧（收敛后由 EndJellySizingAv 还原窗口尺寸/位置）；
        //   未启用 / 本来就没形变 → 直接复位成 1:1 并还原窗口。
        if (!IsJellyEnabledAv())
        {
            ResetJellyAv();
        }
        else
        {
            // 形变中：先把基准锚点钉到最终落点（回弹期间窗口位置 = 锚点 + 中心补偿）
            if (_jellySizingAv && _dragPendingValidAv) { _jellyAnchorPxAv = _dragPendingPosAv; _dragPendingValidAv = false; }
            if (!_jelly.BeginRelease())
            {
                ApplyJellyScaleAv();
                EndJellySizingAv();   // 本来就几乎没形变：直接还原窗口尺寸/位置
            }
            else
            {
                // 定时器只创建一次（复用）；Render 优先级保证比例在渲染前写入，回弹不会慢一帧。
                _jellyTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(1000.0 / 144.0), DispatcherPriority.Render,
                    (_, _) =>
                    {
                        bool run = _jelly.Step(1.0 / 144.0);
                        ApplyJellyScaleAv();
                        if (!run)
                        {
                            _jellyTimer?.Stop();   // 收敛即停，避免空转占 CPU
                            EndJellySizingAv();    // 收敛：窗口尺寸/位置/SizeToContent 一并还原
                        }
                    });
                _jellyTimer.Start();
            }
        }

        if (_window == null) return;
        try
        {
            // 【拖动 CPU 节流】补应用被节流丢弃的尾帧位置，保证窗口最终停在指针松开处
            if (_dragPendingValidAv)
            {
                _window.Position = _dragPendingPosAv;
                _dragPendingValidAv = false;
            }
            // 形变未收敛时不得恢复 Manual 尺寸模式：交给 EndJellySizingAv 统一还原，避免回弹途中尺寸跳变
            if (!_jellySizingAv && _window.SizeToContent != _preDragAvSizeMode) _window.SizeToContent = _preDragAvSizeMode;
            try { ApplyWindowLayer(); } catch (Exception ex) { _logger.LogDebug(ex, "拖拽结束 ApplyWindowLayer 出错，忽略。"); }
            // 立即按最终位置重抓一帧（不占 UI 线程：抓帧在后台）；避免松手瞬间残留旧位置背景。
            if (IsCapturedBackdropMatAv(ResolveMaterialAv()) && _window.IsVisible) _ = RefreshGlassBackdropAvAsync();
            // 形变中窗口位置带中心补偿偏移 → 落库"基准锚点"（回弹收敛后窗口就停在该位置）
            var finalPos = _jellySizingAv ? _jellyAnchorPxAv : _window.Position;
            // 拖动结束：把"过渡动画基准位"同步成用户实际放置位，
            // 避免它停留在"上一次隐藏/显示过渡前"的旧位置（见 CancelHideShowAv 的根因说明）。
            _hideAnimBasePosAv = finalPos;
            _settings.FloatingSchedulePositionX = finalPos.X;
            _settings.FloatingSchedulePositionY = finalPos.Y;
            ScheduleEdgeEvalAv();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "拖拽结束恢复 SizeToContent/SavePosition 出错，忽略。");
        }
    }

    private void ContainerBorder_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_window == null) return;

        // 【统一拖拽】本次拖拽由该指针发起 → 结束并收尾（EndDragAv 内恢复 SizeToContent + 补 z-order + 存位置 + 贴边评估）。
        //   非拖拽发起指针的 Released（如点击穿透外的杂散释放）→ 无状态需处理，直接忽略。
        if (_dragActiveAv && (_dragPointerAv == null || ReferenceEquals(e.Pointer, _dragPointerAv)))
        {
            EndDragAv();
            try { e.Handled = true; } catch { }
        }
    }

    // ===================== 设置变更 =====================
    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)) return;
        // 【独立进程模式】悬浮窗行为/位置类设置变化 → 立即重推设置快照（子进程热应用，无需重启 ClassIsland）；
        //  子进程只在 Init 时应用位置，拖拽后位置由子进程回报，Settings 中的 Position 变化不回推位置。
        if (e.PropertyName!.StartsWith("FloatingSchedule", StringComparison.Ordinal) &&
            e.PropertyName != nameof(PluginSettings.FloatingScheduleIndependentProcess))
            PublishIndependentSettingsAv();
        switch (e.PropertyName)
        {
            case nameof(PluginSettings.EnableFloatingSchedule):
                if (_settings.EnableFloatingSchedule)
                {
                    // 【独立进程模式】主开关打开时若独立模式也开启 → 确保子进程在跑
                    if (_settings.FloatingScheduleIndependentProcess && OperatingSystem.IsWindows() && _hostProcess != null)
                    {
                        _hostProcess.SendSettings(BuildWindowSettingsSnapshotAv());
                        _ = _hostProcess.EnsureChildAsync();
                    }
                    Dispatcher.UIThread.Post(() =>
                    {
                        EnsureWindow();
                        ShowWindow();
                        ResumeGlassSamplingAv();
                        RefreshSchedule();
                        ApplyWindowLayer();
                        // 【修复：重启后窗口不显示（独立进程模式）】立刻下发一次可见性：
                        //  子进程此前收到过 Visible(false)（关开关时）→ 只靠 500ms Tick 的 ApplyShouldHideAv 补齐，
                        //  用户会看到"重启了但窗口不出现"。这里同步补发（隐藏规则仍按 EvaluateShouldHideAv 判定，不改变层级语义）。
                        ApplyShouldHideAv();
                        ApplyClickThrough();      // 窗口打开时强制应用点击穿透状态
                        ApplyHoverFade(force: true); // 并同步指针淡化状态
                        StartOrStopTimer();
                        // 【修复：调试时间不立刻刷新】开关打开时立刻订阅宿主 Settings.PropertyChanged
                        EnsureHostSettingsSubscriptionAv();
                        // 【h4】开关打开时 Attach 悬浮窗层级重设触发源（4 模式，按 Settings.FloatingScheduleTopmostRefreshMode）
                        AttachTopmostRefreshAv(_window!, _settings.FloatingScheduleTopmostRefreshMode);
                        // 【随机窗口名】开关打开时按设置应用标题 + 启动 1s 增强定时器
                        ApplyRandomTitleAv();
                        StartOrStopRandomTitleTimerAv();
                    });
                }
                else
                {
                    // 【独立进程模式】定时器即将停转，先显式通知子进程隐藏（未连接时缓存期望可见性，Init 后生效）
                    if (IndependentRequested) _hostProcess?.SendVisible(false);
                    Dispatcher.UIThread.Post(() =>
                    {
                        // 【h4】开关关闭先 Detach Topmost 刷新（解 Win32 子类 / 停 Timer / - = ForegroundWindowChanged）
                        DetachTopmostRefreshAv();
                        // 【修复：调试时间不立刻刷新 - 防内存泄漏】开关关闭时先 Detach 宿主 Settings 订阅（SettingsService 是宿主 singleton）
                        DetachHostSettingsSubscriptionAv();
                        HideWindow();
                        StartOrStopTimer();
                        // 【随机窗口名】悬浮窗关闭时停止 1s 随机标题定时器（避免无意义的标题写入）
                        try { _randomTitleTimerAv?.Stop(); } catch { }
                    });
                }
                break;
            case nameof(PluginSettings.FloatingScheduleWindowLayer):
                Dispatcher.UIThread.Post(() =>
                {
                    ApplyWindowLayer();
                    // 【置顶/置底切换】两条基准矩形相差一条任务栏厚度：重新锚定贴边位置，避免
                    //  置底→置顶后不再贴边、置顶→置底后窗口（含 6px 可见条）被任务栏永久遮住。
                    ReanchorEdgeOnLayerChangeAv();
                });
                break;
            case nameof(PluginSettings.FloatingScheduleTopmostRefreshMode):
                // 模式切换：先 Detach 旧模式全部触发源 → ReAttach 新模式（窗口存在时） → 再 Apply 一次立即生效
                Dispatcher.UIThread.Post(() =>
                {
                    DetachTopmostRefreshAv();
                    if (_window != null && _settings.EnableFloatingSchedule)
                    {
                        AttachTopmostRefreshAv(_window, _settings.FloatingScheduleTopmostRefreshMode);
                    }
                    ApplyWindowLayer();
                });
                break;
            case nameof(PluginSettings.FloatingScheduleHideMode):
                // 模式切换：立刻重评一次"是否应隐藏"并即时应用
                Dispatcher.UIThread.Post(ApplyShouldHideAv);
                break;
            case nameof(PluginSettings.FloatingScheduleOpacity):
                // 背景不透明度作用在卡片背景刷 Alpha，需要重建 UI 刷新颜色；
                // 同时"指针淡化"会叠加到容器 Opacity，这里也强制重算一次。
                Dispatcher.UIThread.Post(() =>
                {
                    RefreshSchedule();
                    ApplyHoverFade(force: true);
                });
                break;
            case nameof(PluginSettings.FloatingScheduleFontScale):
            case nameof(PluginSettings.FloatingScheduleEnableFullTeacherName):
            case nameof(PluginSettings.FloatingScheduleShowTeacher):
            case nameof(PluginSettings.FloatingScheduleTomorrowShowMode):
            case nameof(PluginSettings.FloatingScheduleTomorrowPlaceholderText):
            case nameof(PluginSettings.FloatingScheduleTodayPlaceholderText):
            // 【果冻效果】果冻开关或材质变化 → 先复位形变并停掉回弹定时器，再重建：
            //   材质切走液态玻璃后若还留着拉伸比例，卡片会长期停在形变态。
            case nameof(PluginSettings.FloatingScheduleMaterial):
            case nameof(PluginSettings.FloatingScheduleJellyEnabled):
                Dispatcher.UIThread.Post(() =>
                {
                    ResetJellyAv();
                    RefreshSchedule();
                });
                break;
            // ===== 高级外观：内容/边框/主题类变化 → 重建（RefreshSchedule 内含材质应用器 + 卡片几何）=====
            case nameof(PluginSettings.FloatingScheduleMaterialIntensity):
            case nameof(PluginSettings.FloatingScheduleCustomBackgroundPath):
            case nameof(PluginSettings.FloatingScheduleBorderEnabled):
            case nameof(PluginSettings.FloatingScheduleBorderPreset):
            case nameof(PluginSettings.FloatingScheduleBorderColorEnabled):
            case nameof(PluginSettings.FloatingScheduleBorderColor):
            case nameof(PluginSettings.FloatingScheduleFontEnabled):
            case nameof(PluginSettings.FloatingScheduleTextFontFamily):
            case nameof(PluginSettings.FloatingScheduleFontWeightEnabled):
            case nameof(PluginSettings.FloatingScheduleTextFontWeight):
            case nameof(PluginSettings.FloatingScheduleTextColorEnabled):
            case nameof(PluginSettings.FloatingScheduleTextColor):
            case nameof(PluginSettings.FloatingScheduleSubjectColorEnabled):
            case nameof(PluginSettings.FloatingScheduleSubjectColorMap):
            case nameof(PluginSettings.FloatingScheduleLayoutDirection):
            case nameof(PluginSettings.FloatingScheduleZebraStriped):
            case nameof(PluginSettings.FloatingScheduleRowSpacingFactor):
            case nameof(PluginSettings.FloatingScheduleColumnSpacingMode):
            case nameof(PluginSettings.FloatingScheduleColumnSpacing):
            case nameof(PluginSettings.FloatingScheduleMarginTop):
            case nameof(PluginSettings.FloatingScheduleMarginBottom):
            case nameof(PluginSettings.FloatingScheduleMarginLeft):
            case nameof(PluginSettings.FloatingScheduleMarginRight):
            case nameof(PluginSettings.FloatingScheduleThemeMode):
            case nameof(PluginSettings.FloatingScheduleTableColorEnabled):
            case nameof(PluginSettings.FloatingScheduleTableColor):
            case nameof(PluginSettings.FloatingScheduleAccentColorEnabled):
            case nameof(PluginSettings.FloatingScheduleAccentColor):
            case nameof(PluginSettings.FloatingScheduleSeparatorColorEnabled):
            case nameof(PluginSettings.FloatingScheduleSeparatorColor):
            case nameof(PluginSettings.FloatingScheduleSeparatorThickness):
            case nameof(PluginSettings.FloatingScheduleShowFps):
                Dispatcher.UIThread.Post(RefreshSchedule);
                break;
            case nameof(PluginSettings.FloatingScheduleCornerRadius):
                // 圆角还想联动云母/亚克力背板的裁剪半径；该半径由 Avalonia 在窗口渲染目标创建时固定
                // （Win32PlatformOptions.WinUICompositionBackdropCornerRadius），运行中改值必须重建窗口/子进程。
                Dispatcher.UIThread.Post(RefreshSchedule);
                ScheduleBackdropCornerRebuildAv();
                break;
            case nameof(PluginSettings.EnableExperimentalFeatures):
                // 实验性功能开关变化：若正在用实验材质且被关闭 → 回退半透明（RefreshSchedule 内 ResolveMaterialAv 已处理）
                Dispatcher.UIThread.Post(RefreshSchedule);
                break;
            case nameof(PluginSettings.FloatingScheduleClickThrough):
                Dispatcher.UIThread.Post(() => ApplyClickThrough());
                break;
            case nameof(PluginSettings.FloatingScheduleHoverFade):
            case nameof(PluginSettings.FloatingScheduleHoverFadeReverse):
                Dispatcher.UIThread.Post(() => ApplyHoverFade(force: true));
                break;
            case nameof(PluginSettings.FloatingScheduleEdgeHide):
                // 【贴边隐藏】开启：立即调度一次评估（当前若已贴边则滑出）；关闭：恢复贴边前位置并清空全部状态
                Dispatcher.UIThread.Post(() =>
                {
                    if (_settings.FloatingScheduleEdgeHide)
                        EvaluateEdgeDockAv();
                    else
                        DisableEdgeHideAv();
                });
                break;
            case nameof(PluginSettings.FloatingScheduleRandomTitle):
            case nameof(PluginSettings.FloatingScheduleRandomTitleEnhanced):
                // 【随机窗口名】任一开关变化：立即按当前组合重设标题 + 启停 1s 增强定时器
                Dispatcher.UIThread.Post(() =>
                {
                    ApplyRandomTitleAv();
                    StartOrStopRandomTitleTimerAv();
                });
                break;
            case nameof(PluginSettings.FloatingSchedulePreventCapture):
                // 【防止截图】开关变化：立即应用/清除窗口捕获亲和性
                Dispatcher.UIThread.Post(ApplyPreventCaptureAv);
                break;
            // ===================== 独立进程模式（4 新设置项，全部即时生效、无需重启 ClassIsland） =====================
            case nameof(PluginSettings.FloatingScheduleIndependentProcess):
                Dispatcher.UIThread.Post(() =>
                {
                    if (_settings.FloatingScheduleIndependentProcess && OperatingSystem.IsWindows())
                    {
                        // 开启：立即关闭原有进程内悬浮窗（用户要求：不等子进程连接，杜绝两个悬浮窗并存），
                        // 再缓存最新设置/模型并启动子进程；子进程连接后由 Connected 事件推送完成接管。
                        CloseInProcessWindowAv();
                        if (_hostProcess != null)
                        {
                            _hostProcess.SendSettings(BuildWindowSettingsSnapshotAv());
                            RefreshSchedule();   // 无进程内窗口 → 仅构建并缓存模型供 Init 补发
                            ApplyShouldHideAv(); // 缓存当前期望可见性
                            _ = _hostProcess.EnsureChildAsync();
                        }
                    }
                    else
                    {
                        // 关闭：停止子进程（shutdown + 兜底 Kill），恢复进程内渲染
                        try { _hostProcess?.NotifyModeDisabled(); } catch { }
                        RestoreInProcessWindowAv();
                    }
                });
                break;
            case nameof(PluginSettings.FloatingScheduleRandomProcessName):
                // 随机进程名变化：立即以新名副本重启子进程（<2s 恢复；不重启 ClassIsland）
                if (_hostProcess != null && _hostProcess.ShouldUseIndependent())
                    _ = _hostProcess.RestartChildAsync();
                break;
            case nameof(PluginSettings.FloatingScheduleSingleInstanceProtection):
                // 单实例保护仅在子进程启动时获取 Mutex：存值即可，自下次子进程启动生效，无需任何重启
                break;
            case nameof(PluginSettings.FloatingScheduleFollowHostLifetime):
                // 跟随启停变化必须**重启子进程**，不能只热更新：
                //   该设置决定子进程创建时是否被绑定到 Job Object
                //   （=开：绑定 → 宿主退出/崩溃由内核清理；=关：不绑定 → 宿主退出后子进程冻结存活）。
                //   Job 绑定在进程创建后无法解除，若只热更新，则"开→关"后宿主退出时子进程仍会被内核杀掉，
                //   "跟随启停关闭"（冻结存活 + 重启后自动重连）实际失效。
                //  重启前先热更新，保证重启后 Init 补发的快照为最新值。
                PublishIndependentSettingsAv();
                if (_hostProcess != null && _hostProcess.ShouldUseIndependent())
                    _ = _hostProcess.RestartChildAsync();
                break;
        }
    }

    // ===================== 独立进程模式：子进程事件处理 =====================

    /// <summary>启动阶段 StartInternal 已刷新过一次模型：子进程连上后跳过重复的全量刷新。</summary>
    private bool _skipNextIndependentConnectedRefreshAv;

    /// <summary>子进程已连接：推送最新设置/模型/可见性完成接管（进程内窗口在模式开启瞬间即已关闭，无需再隐藏）。</summary>
    private void OnIndependentChildConnectedAv()
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                // 启动时 RefreshSchedule 已把模型写入子进程缓存（Init 会补发）→ 连上后只需补推设置/可见性，
                // 避免同一次启动里再构建一遍完整模型（含大量控件）。
                var skipRefresh = _skipNextIndependentConnectedRefreshAv && _hostProcess?.HasCachedModel == true;
                _skipNextIndependentConnectedRefreshAv = false;
                PublishIndependentSettingsAv();
                if (!skipRefresh) RefreshSchedule();
                ApplyShouldHideAv();
            }
            catch (Exception ex) { _logger.LogDebug(ex, "OnIndependentChildConnectedAv 异常（忽略）"); }
        });
    }

    /// <summary>
    /// 独立模式状态变化：
    ///  - 转入 Failed（子进程反复启动失败/缺运行库）→ 自动回退：恢复进程内悬浮窗（避免用户看不到任何课表）；
    ///  - 从 Failed 恢复（用户点"重启"，ShouldUseIndependent 重新为 true）→ 立即再关闭进程内悬浮窗。
    /// </summary>
    private bool _lastIndependentFailedAv;
    private void OnIndependentStatusChangedAv()
    {
        var hp = _hostProcess;
        if (hp == null || !_settings.FloatingScheduleIndependentProcess) return;
        bool failed = hp.Status == Services.FloatScheduleHostProcessService.ChildStatus.Failed;
        if (failed && !_lastIndependentFailedAv)
        {
            if (_settings.EnableFloatingSchedule)
                Dispatcher.UIThread.Post(RestoreInProcessWindowAv);
        }
        else if (!failed && _lastIndependentFailedAv)
        {
            Dispatcher.UIThread.Post(CloseInProcessWindowAv);
        }
        _lastIndependentFailedAv = failed;
    }

    /// <summary>立即关闭并销毁进程内悬浮窗（独立模式开启 / 从 Failed 恢复时调用）。幂等。</summary>
    private void CloseInProcessWindowAv()
    {
        try
        {
            DetachTopmostRefreshAv();
            try { _randomTitleTimerAv?.Stop(); } catch { }
            HideWindow();
            if (_window != null)
            {
                _allowClose = true;
                try { _window.Close(); } catch { }
                _allowClose = false;
            }
            // 释放窗口引用：EnsureWindow 守卫保证独立模式期间不再重建；回退时再重建
            _window = null;
            // 11.3 合成材质视觉跟随窗口生命周期：窗口销毁时一并卸载（否则会残留到窗口句柄失效后的合成器）
            try { FloatScheduleWinUi11MaterialHost.Detach(); } catch { }
            // 桌面层缓存（4K 桌面 ~33MB）与捕获排除跟随窗口销毁释放，不留常驻。
            try { _glassAv.ResetDesktopCache(); } catch { }
            try { _glassAv.ReleaseCaptureExclusion(); } catch { }
            _fpsTickSubAv?.Dispose();
        _fpsTickSubAv = null;
        _currentFpsTextAv = null;
        _lastTransparencyModeAv = -1;
        _backdropSignatureAv = null;   // 窗口销毁 → 透明级别缓存失效，下次重建重新应用
        _windowBackdropCornerRadiusAv = -1;   // 窗口销毁 → 背板裁剪半径需在重建时重新应用
        _containerBorder = null;
            _rootContent = null;
            _lastAppliedClickThrough = false;
            _avWindowStylesCallbackAv = null;
            _avStylesHookedHwndAv = IntPtr.Zero;
            UnsubscribeBreakSeparatorThemeAv();
            _breakSeparatorLinesAv.Clear();
            _currentProgressIndicator = null;
            _currentProgressHost = null;
            _currentBreakProgressIndicator = null;
            _currentBreakProgressHost = null;
            // 进度定时器保持运行（UpdateProgress 继续产出模型/可见性推送与 5s 硬同步）
        }
        catch (Exception ex) { _logger.LogDebug(ex, "CloseInProcessWindowAv 异常（忽略）"); }
    }

    /// <summary>恢复进程内悬浮窗渲染（模式关闭 / 子进程 Failed 回退）。幂等：模式仍生效时直接返回。</summary>
    private void RestoreInProcessWindowAv()
    {
        try
        {
            if (IndependentRequested) return;
            if (!_settings.EnableFloatingSchedule)
            {
                // 主开关关闭：只需停定时器与隐藏（保持原 EnableFloatingSchedule=false 分支语义）
                DetachTopmostRefreshAv();
                HideWindow();
                StartOrStopTimer();
                return;
            }
            EnsureWindow();
            ShowWindow();
            ResumeGlassSamplingAv();
            RefreshSchedule();
            ApplyWindowLayer();
            ApplyClickThrough();
            ApplyHoverFade(force: true);
            StartOrStopTimer();
            EnsureHostSettingsSubscriptionAv();
            if (_window != null) AttachTopmostRefreshAv(_window, _settings.FloatingScheduleTopmostRefreshMode);
            ApplyRandomTitleAv();
            StartOrStopRandomTitleTimerAv();
        }
        catch (Exception ex) { _logger.LogDebug(ex, "RestoreInProcessWindowAv 异常（忽略）"); }
    }

    /// <summary>
    /// 用户在子进程托盘图标点了"退出"：退出的只是"独立进程"这个渲染程序，
    /// 悬浮课表本身继续显示 —— 因此**不再关闭悬浮窗总开关**，只关闭独立进程模式，
    /// 由插件回退到进程内渲染（悬浮窗仍在原位置显示，只是改由 ClassIsland 进程绘制）。
    /// </summary>
    private void OnIndependentExitRequestedAv()
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                // 仅关独立进程模式：其回退逻辑（RestoreInProcessWindowAv）会因主开关仍为开
                // 而立刻创建并显示进程内悬浮窗，用户可见结果 = "独立程序退出，悬浮窗回退到插件版"。
                if (_settings.FloatingScheduleIndependentProcess) _settings.FloatingScheduleIndependentProcess = false;
            }
            catch (Exception ex) { _logger.LogDebug(ex, "OnIndependentExitRequestedAv 异常（忽略）"); }
        });
    }

    /// <summary>子进程托盘菜单命令：全部在插件进程执行（设置持久化 / 页面导航 / 子进程管理都在这边）。
    /// 子进程只发动作名，不自行改设置，避免两侧状态分叉。</summary>
    private void OnIndependentCommandRequestedAv(string action)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                switch (action)
                {
                    case FloatScheduleTrayCommand.OpenSettings:
                        FluentAvaloniaCompatibilityHelper.NavigateToSettingsPage(null, "AdvancedTimeIslandFloatingSchedule");
                        break;
                    case FloatScheduleTrayCommand.OpenAdvancedSettings:
                        Views.Settings.FloatingScheduleAdvancedAppearanceWindow.ShowWindow(_settings, null);
                        break;
                    case FloatScheduleTrayCommand.SetLayerTopmost:
                        _settings.FloatingScheduleWindowLayer = FloatingScheduleWindowLayer.Topmost;
                        break;
                    case FloatScheduleTrayCommand.SetLayerBottom:
                        _settings.FloatingScheduleWindowLayer = FloatingScheduleWindowLayer.Bottom;
                        break;
                    case FloatScheduleTrayCommand.ResetWindow:
                        ResetWindowPositionToDefault();
                        break;
                    case FloatScheduleTrayCommand.Restart:
                        if (_hostProcess != null) _ = _hostProcess.RestartChildAsync();
                        break;
                }
            }
            catch (Exception ex) { _logger.LogDebug(ex, "OnIndependentCommandRequestedAv 异常（忽略）"); }
        });
    }

    /// <summary>子进程拖拽稳定后回报窗口位置（物理像素）→ 写回设置（值相等不写，杜绝回环；子进程只在非拖拽/非隐藏态上报）。</summary>
    private void OnIndependentPositionReportedAv(int x, int y)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_settings.FloatingSchedulePositionX != x) _settings.FloatingSchedulePositionX = x;
                if (_settings.FloatingSchedulePositionY != y) _settings.FloatingSchedulePositionY = y;
            }
            catch (Exception ex) { _logger.LogDebug(ex, "OnIndependentPositionReportedAv 写回位置异常（忽略）"); }
        });
    }

    /// <summary>
    /// 子进程回报卡片尺寸（DIP）→ 落盘，供下次启动"Init 已到、渲染模型还没到"的空窗期
    /// 用转圈占位符撑出与上次一致的窗口大小。
    /// </summary>
    private void OnIndependentSizeReportedAv(double width, double height)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (Math.Abs(_settings.FloatingScheduleWindowWidth - width) > 0.5) _settings.FloatingScheduleWindowWidth = width;
                if (Math.Abs(_settings.FloatingScheduleWindowHeight - height) > 0.5) _settings.FloatingScheduleWindowHeight = height;
            }
            catch (Exception ex) { _logger.LogDebug(ex, "OnIndependentSizeReportedAv 写回尺寸异常（忽略）"); }
        });
    }

    // ==================================== 随机窗口名（FloatingScheduleRandomTitle，参考 ClassIslandHide）====================================    //   开启：悬浮窗 Title 改为随机字符串；增强模式每 1s 重新随机。
    //   关闭：恢复默认标题并停止定时器。仅改 Title，不碰 z-order / exStyle。

    /// <summary>生成随机字符串（字符集与长度随机，参考 ClassIslandHide.GetRandomString）。</summary>
    private static string GetRandomTitleStringAv()
    {
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!@#$%^&*()_+-={}|:\"<>?[]\\;',./~`";
        var bytes = new byte[8];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        var len = 8 + (Math.Abs(BitConverter.ToInt32(bytes, 0)) % 24);
        Span<byte> rand = stackalloc byte[64];
        System.Security.Cryptography.RandomNumberGenerator.Fill(rand);
        var sb = new System.Text.StringBuilder(len);
        for (int i = 0; i < len; i++)
            sb.Append(chars[rand[i % rand.Length] % chars.Length]);
        return sb.ToString();
    }

    /// <summary>按当前设置应用窗口标题（随机/默认）；窗口不存在时安全跳过。</summary>
    private void ApplyRandomTitleAv()
    {
        if (_window == null) return;
        try
        {
            _window.Title = _settings.FloatingScheduleRandomTitle
                ? GetRandomTitleStringAv()
                : FloatingDefaultTitleAv;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ApplyRandomTitleAv: 设置悬浮窗标题失败（忽略）");
        }
    }

    /// <summary>启动/停止 1s 增强随机标题定时器（仅 RandomTitle+Enhanced 同时开启时运行）。</summary>
    private void StartOrStopRandomTitleTimerAv()
    {
        var shouldRun = _settings.FloatingScheduleRandomTitle && _settings.FloatingScheduleRandomTitleEnhanced;
        if (shouldRun)
        {
            if (_randomTitleTimerAv == null)
            {
                _randomTitleTimerAv = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromSeconds(1)
                };
                _randomTitleTimerAv.Tick += (_, _) => ApplyRandomTitleAv();
            }
            if (!_randomTitleTimerAv.IsEnabled) _randomTitleTimerAv.Start();
        }
        else
        {
            try { _randomTitleTimerAv?.Stop(); } catch { }
        }
    }

    // ==================================== 防止截图（FloatingSchedulePreventCapture）====================================
    //   Win32 SetWindowDisplayAffinity：开启 → WDA_EXCLUDEFROMCAPTURE（截屏/录屏结果中窗口不可见，透出下方内容）；
    //   低于 Win10 2004 回退 WDA_MONITOR（捕获中为黑色矩形）；关闭 → WDA_NONE。非 Windows 平台无对应 API，静默跳过（功能降级）。
    //   注意：affinity 与 HWND 绑定，窗口重建（EnsureWindow）后必须重新应用；因此应用点挂在 Opened 与设置变更两处。
    //   样式联动：早期版本认为 WDA_EXCLUDEFROMCAPTURE 对 WS_EX_LAYERED 窗口静默失效而移除分层位；但实测
    //   Avalonia DComp（WS_EX_NOREDIRECTIONBITMAP）窗口上 WS_EX_TRANSPARENT 必须搭配 WS_EX_LAYERED 点击穿透
    //   才生效。故 ComputeDesiredExStyleAv 规定：仅当鼠标穿透关闭时，防截图开启才移除 LAYERED；两者同时开启时
    //   保留 LAYERED 优先保证穿透可用（此组合下个别系统的防截图效果可能受影响，属可接受的功能取舍）。
    private void ApplyPreventCaptureAv()
    {
        if (_window == null) return;
#if WINDOWS
        // 方案2（经典采集）采样期间玻璃会持续持有"排除捕获"；用户防截图关闭时不要去抢它。
        bool want = _settings.FloatingSchedulePreventCapture;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (!want && _glassAv.IsCaptureExclusionActive) return;
                // 先归还液态玻璃采样期间的临时排除，再按用户设置写亲和性。
                _glassAv.ReleaseCaptureExclusion();
                var hwnd = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (hwnd != IntPtr.Zero)
                {
                    UpdateLayeredStyleAv();
                    if (want)
                    {
                        // 优先 WDA_EXCLUDEFROMCAPTURE（截屏结果中窗口不可见、透出下方内容）；
                        // 失败（Win10 低于 2004）回退 WDA_MONITOR——捕获中渲染为黑色矩形，内容仍不泄露。
                        if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE_AV))
                            SetWindowDisplayAffinity(hwnd, WDA_MONITOR_AV);
                        // 验证 affinity 是否已写入（便于排查分层残留/低版本回退）
                        GetWindowDisplayAffinity(hwnd, out var aff);
                        _logger.LogDebug("ApplyPreventCaptureAv: want={Want}, affinity=0x{Aff:x}", want, aff);
                    }
                    else
                    {
                        SetWindowDisplayAffinity(hwnd, WDA_NONE_AV);
                    }
                }
            }
            catch (Exception ex) { _logger.LogDebug(ex, "ApplyPreventCaptureAv: SetWindowDisplayAffinity 失败（忽略）"); }
        }
#endif
    }

    // ==================================== 扩展样式（GWL_EXSTYLE）统一管理 ====================================
    //  背景：悬浮窗的多项 Win32 能力都通过扩展样式位实现，原先分散在 HideFromAltTabWin32（TOOLWINDOW）、
    //  UpdateLayeredStyleAv（LAYERED）、ApplyClickThrough（TRANSPARENT）、ApplyWindowLayer
    //  （NOACTIVATE）四处各写各的。存在三个问题：
    //   1) Avalonia Win32 后端 UpdateWindowProperties 会在窗口显示/属性变化（Show 流程 forceChanges、
    //      ShowInTaskbar/Decorations/WindowState/Resizable）时用内部值整体重写 GWL_EXSTYLE，外部写入的位
    //      会被全部抹掉，鼠标穿透因此失效（实测复现：属性切换后 exStyle 0x280128 → 0x200108）。
    //   2) 在 Avalonia WinUIComposition 的 WS_EX_NOREDIRECTIONBITMAP 窗口上实测（2026-09，Win11）：
    //      WS_EX_TRANSPARENT 必须与 WS_EX_LAYERED 同时存在，系统才会把点击路由到下层窗口；
    //      只有 TRANSPARENT 而无 LAYERED 时点击仍命中悬浮窗。
    //   3) 【点击穿透长期失效的直接原因】原先常置的 WS_EX_COMPOSITED 与 TRANSPARENT 在同一次
    //      SetWindowLong 中会被系统一起丢弃，TRANSPARENT 从未真正落地（见常量区实测数据）。
    //  方案（对齐 ClassIsland 2.0 WindowPlatformService.SetWindowFeature + MainWindow.OnActivated，
    //  并保留经实测验证的 WindowStylesCallback 注入）：
    //   - ComputeDesiredExStyleAv 是全部扩展样式位的唯一期望状态源；不设 WS_EX_COMPOSITED；
    //   - 穿透置位 LAYERED|TRANSPARENT（并加 NOACTIVATE）；不调用 SetLayeredWindowAttributes
    //     （Win8.1 上会使窗口不可见，且实测穿透不需要，见常量区注释）；
    //   - OnAvaloniaWindowStylesAv 挂到 Avalonia 官方 WindowStylesCallback：Avalonia 每次重写样式前
    //     都会调用该回调注入期望位并被写回保存，样式位因此不再丢失（实测：挂 hook 后属性更新与
    //     Hide→Show 均保持穿透成功；未挂则 exStyle 由 0x82801A8 被抹成 0x200108，穿透失效）；
    //   - 同时保留 Activated 自愈（把焦点让给 z-order 下方窗口）与置顶/置底定时器 Tick 补写作为二重兜底；
    //   - 分层位规则：防止截图开启时按经验移除 LAYERED（WDA 兼容性顾虑），但鼠标穿透开启时 LAYERED 是
    //     穿透生效的硬性前提——两者同时开启时优先保证鼠标穿透可用（LAYERED 强制保留）。
    private int ComputeDesiredExStyleAv(int ex)
    {
        // Alt+Tab 隐藏（注意：不设 WS_EX_COMPOSITED——该位会被系统连同 TRANSPARENT 一起丢弃，见常量注释）
        ex |= WS_EX_TOOLWINDOW;

        bool through = _settings.FloatingScheduleClickThrough;
        // 系统材质背板（Win11 DWM 云母 / 桌面亚克力）不会被绘制在 WS_EX_LAYERED 窗口上：
        //   使用原生背板且未开点击穿透时移除分层位；穿透开启时 LAYERED 是硬性前提（见方法头注释），保留。
        bool nativeBackdrop = FloatScheduleMaterialApplier.SupportsSystemBackdrop(ResolveMaterialAv())
            && FloatScheduleNativeBackdrop.SupportsThisSystem
            && !(FloatScheduleMaterialApplier.PrefersNativeCompositionMaterial(ResolveMaterialAv())
                 && (FloatScheduleMaterialApplier.MaterialAttached || FloatScheduleMaterialApplier.StartupMaterialPending));
        bool wantLayered = through || (!_settings.FloatingSchedulePreventCapture && !nativeBackdrop);
        if (wantLayered) ex |= WS_EX_LAYERED_AV;
        else ex &= ~WS_EX_LAYERED_AV;

        // 点击穿透：Win32 命中测试系统级透明（必须与 LAYERED 同存，见方法头注释）
        if (through) ex |= WS_EX_TRANSPARENT_AV;
        else ex &= ~WS_EX_TRANSPARENT_AV;

        // WS_EX_NOACTIVATE 规则（对齐 ClassIsland：开启穿透时三件套一起置位）：
        //  - 穿透开启：永不激活（穿透窗口无需交互，且避免抢焦点/被系统提升 z-order）；
        //  - 穿透关闭：置底窗口永不激活（激活会被系统强制提升 z-order），置顶窗口允许正常激活交互。
        if (through || _settings.FloatingScheduleWindowLayer != FloatingScheduleWindowLayer.Topmost)
            ex |= WS_EX_NOACTIVATE_AV;
        else
            ex &= ~WS_EX_NOACTIVATE_AV;
        return ex;
    }

    /// <summary>读取 HWND 当前扩展样式并收敛到期望状态（值相同不写，避免高频触发 DWM 重评估闪烁）。</summary>
    private void ApplyExStylesAv()
    {
        if (_window == null) return;
#if WINDOWS
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var hwnd = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd == IntPtr.Zero) return;
            int current = (int)(long)GetWindowLong(hwnd, GWL_EXSTYLE);
            int target = ComputeDesiredExStyleAv(current);
            // 注意：不要在此声明 WS_EX_LAYERED 的分层属性（SetLayeredWindowAttributes）——
            //  会使 Win8.1 悬浮窗不可见，且实测穿透并不需要，详见常量区注释。
            if (target != current)
            {
                SetWindowLong(hwnd, GWL_EXSTYLE, (IntPtr)target);
                // 仅在实际变化时打印（稳态不打印）：便于排查 Win8.1 等环境下的窗口显示/穿透问题
                _logger.LogDebug("悬浮窗扩展样式更新：0x{Old:x} -> 0x{New:x}", current, target);
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "ApplyExStylesAv 失败（忽略）"); }
#endif
    }

    // 分层样式已并入 ComputeDesiredExStyleAv 统一管理；保留薄包装避免改动多个调用点。
    private void UpdateLayeredStyleAv() => ApplyExStylesAv();

    /// <summary>
    /// 反射订阅 Avalonia Win32 WindowImpl.WindowStylesCallback（Avalonia 11.x/12.x 均提供）。
    /// 反编译确认该回调在 WindowImpl.UpdateWindowProperties 内、SetExtendedStyle 写入前被调用，
    /// 且返回值会被写回并保存到 _savedWindowInfo.ExStyle——因此它是让插件样式位在 Avalonia 每次
    /// 重写 GWL_EXSTYLE（Show 流程 forceChanges / 属性变化）后依然存活的唯一可靠机制。
    /// TryGetPlatformHandle() 返回内部 WindowImplPlatformHandle 包装，其 _owner 私有字段持有 WindowImpl 本体。
    /// 找不到该 API 的环境静默降级：仅靠 ApplyExStylesAv/Activated 自愈（旧行为）。
    /// </summary>
    private void InstallWindowStylesCallbackAv()
    {
        if (_window == null) return;
#if WINDOWS
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var handle = _window.TryGetPlatformHandle();
            if (handle == null) return;
            var hwnd = handle.Handle;
            if (hwnd == IntPtr.Zero || _avStylesHookedHwndAv == hwnd) return;

            var ownerField = handle.GetType().GetField("_owner",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var owner = ownerField?.GetValue(handle);
            var callbackProp = owner?.GetType().GetProperty("WindowStylesCallback",
                BindingFlags.Public | BindingFlags.Instance);
            if (callbackProp == null)
            {
                _logger.LogDebug("InstallWindowStylesCallbackAv: 当前 Avalonia 版本无 WindowStylesCallback，降级为 SetWindowLong 路径。");
                return;
            }
            var method = typeof(FloatingScheduleService).GetMethod(nameof(OnAvaloniaWindowStylesAv),
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            _avWindowStylesCallbackAv = Delegate.CreateDelegate(callbackProp.PropertyType, this, method);
            callbackProp.SetValue(owner, _avWindowStylesCallbackAv);
            _avStylesHookedHwndAv = hwnd;
        }
        catch (Exception ex)
        {
            _avWindowStylesCallbackAv = null;
            _avStylesHookedHwndAv = IntPtr.Zero;
            _logger.LogDebug(ex, "InstallWindowStylesCallbackAv 失败，降级为 SetWindowLong 路径（忽略）。");
        }
#endif
    }

    // Avalonia CustomWindowStylesCallback 签名：ValueTuple<uint, uint> Invoke(uint style, uint exStyle)
    private (uint Style, uint ExStyle) OnAvaloniaWindowStylesAv(uint style, uint exStyle)
    {
        try
        {
            exStyle = (uint)ComputeDesiredExStyleAv((int)exStyle);
        }
        catch { /* 回调内异常绝不能冒泡到 Avalonia 窗口过程 */ }
        return (style, exStyle);
    }

    /// <summary>
    /// 窗口 Activated 自愈处理器（对齐 ClassIsland MainWindow.MainWindow_OnActivated）：
    /// Avalonia 重写 GWL_EXSTYLE 后，用户第一次点击会命中并激活本窗口——此刻立刻重新应用全部扩展样式，
    /// 穿透即恢复，后续点击正常透到下层。穿透开启时还需把焦点让给下方窗口（模拟"从未被激活"）。
    /// </summary>
    private void FloatingWindow_OnActivatedAv(object? sender, EventArgs e)
    {
#if WINDOWS
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (_settings.FloatingScheduleClickThrough)
                ApplyClickThrough(force: true);
            else
                ApplyExStylesAv();
        }
        catch (Exception ex) { _logger.LogDebug(ex, "FloatingWindow_OnActivatedAv 重新应用窗口样式失败（忽略）"); }
#endif
    }

    /// <summary>
    /// 把前台焦点让给 z-order 中本窗口下方第一个可见窗口（照搬 ClassIsland MoveFocusToWindowBehind）。
    /// 开启鼠标穿透时若窗口恰为前台窗口（如切换设置前正在交互），不转移焦点会导致键盘输入落空/任务栏闪烁。
    /// </summary>
    private static void MoveFocusToWindowBehindAv(IntPtr hwnd)
    {
        try
        {
            var next = GetWindow(hwnd, GW_HWNDNEXT_AV);
            while (next != IntPtr.Zero)
            {
                if (IsWindowVisible(next))
                {
                    SetForegroundWindow(next);
                    return;
                }
                next = GetWindow(next, GW_HWNDNEXT_AV);
            }
        }
        catch { /* ignore */ }
    }

    // ==================================== 点击穿透（Win32 WS_EX_LAYERED | WS_EX_TRANSPARENT）====================================
    //   - Windows：置 LAYERED|TRANSPARENT（穿透开启时再加 NOACTIVATE），前台时把焦点转移给下层窗口；
    //     样式被 Avalonia 抹掉时由 WindowStylesCallback 注入 + Activated 事件自愈重新应用
    //   - 非 Windows（Linux/macOS X11/Wayland）：Avalonia 跨平台兜底——把根容器 IsHitTestVisible=false
    //   - 关闭时统一经 ComputeDesiredExStyleAv 清位，防止 AltTab 隐藏/拖拽链路残留样式
    //   - 不调用 SetLayeredWindowAttributes（Win8.1 上会导致窗口不可见，且穿透并不需要，见常量区注释）
    private bool _lastAppliedClickThrough = false;
    private void ApplyClickThrough(bool force = false)
    {
        if (_window == null) return;
        bool through = _settings.FloatingScheduleClickThrough;
        if (!force && _lastAppliedClickThrough == through) return;
        _lastAppliedClickThrough = through;

#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var hwnd = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (hwnd == IntPtr.Zero) return;
                // 统一由 ComputeDesiredExStyleAv 收敛全部扩展样式位（TRANSPARENT 必须与 LAYERED 同存）
                ApplyExStylesAv();
                if (through)
                {
                    // 便于现场排查：记录实际落地的扩展样式（应含 WS_EX_LAYERED|WS_EX_TRANSPARENT）
                    _logger.LogDebug("悬浮窗点击穿透已应用，exStyle=0x{Ex:x}", (long)GetWindowLong(hwnd, GWL_EXSTYLE));
                    // 若本窗口当前是前台窗口，把焦点交给 z-order 下方第一个可见窗口（对齐 ClassIsland）
                    if (GetForegroundWindow() == hwnd)
                        MoveFocusToWindowBehindAv(hwnd);
                }
            }
            catch (Exception ex) { _logger.LogDebug(ex, "切换悬浮窗 WS_EX_TRANSPARENT 失败，安全忽略。"); }
            return;
        }
#endif
        // 非 Windows：跨平台兜底（过渡动画期间保持不可交互，不覆盖动画的抑制状态）
        try
        {
            if (_containerBorder != null)
                _containerBorder.IsHitTestVisible = !through && !_hideAnimActiveAv;
        }
        catch { /* ignore */ }
    }

    // ==================================== 贴边自动隐藏（FloatingScheduleEdgeHide）====================================
    //  触发评估：拖拽结束（PointerReleased）与 PositionChanged（250ms 防抖，等效"非拖拽中"）。
    //  行为：窗口与任一屏幕工作区边缘距离 <1px → 记录原始贴边位置，沿该边滑出（200ms 平移动画），
    //        只保留约 6px 可见条；50ms _hoverFadeTimer Tick 轮询光标：进入可见条 → 滑回原位；离开 → 再滑回隐藏。
    //  约束：只改 Window.Position，不碰 z-order / GWL_EXSTYLE（与 WS_EX_NOACTIVATE 置底、点击穿透共存）。
    private int _edgeHoverTicksAv;                  // 光标在/离开可见条的连续稳定 Tick 计数（去抖）
    private bool _edgeHoverLastInAv;                // 上一次 Tick 光标是否在可见条/窗口内

    /// <summary>
    /// 取窗口在屏幕上的设备像素尺寸（宽,高）。
    /// Window.Position / Screen.WorkingArea 都是设备像素，而 FrameSize/Bounds 是 DIP，
    /// 非 100% 缩放下直接混用会错位；用容器 PointToScreen（返回设备像素）换算得到真实设备像素尺寸。
    /// 悬浮窗无边框、content 填满窗口，故 container 的屏幕矩形 ≈ 窗口矩形。
    /// </summary>
    private bool TryGetWindowDeviceSizeAv(out int w, out int h)
    {
        w = h = 0;
        try
        {
            if (_window == null || _containerBorder == null) return false;
            var tl = _containerBorder.PointToScreen(new Point(0, 0));
            var br = _containerBorder.PointToScreen(
                new Point(_containerBorder.Bounds.Width, _containerBorder.Bounds.Height));
            w = br.X - tl.X;
            h = br.Y - tl.Y;
            return w > 0 && h > 0;
        }
        catch { return false; }
    }

    /// <summary>PositionChanged / PointerReleased 后防抖调度贴边评估（拖拽过程中位置持续变化，停止 250ms 后才评估）。</summary>
    private void ScheduleEdgeEvalAv()
    {
        if (!_settings.FloatingScheduleEdgeHide) return;
        if (_edgeAnimatingAv) return;   // 贴边滑入/滑出动画自身触发的 PositionChanged 不再评估
        // 注意：只 Cancel 旧 CTS 不 Dispose —— 旧动画 Task.Delay(ct) 可能仍在 await，
        //  Cancel 后立刻 Dispose 会让其抛 ObjectDisposedException 而非 OperationCanceledException。无链接注册的 CTS 交给 GC。
        try { _edgeEvalCtsAv?.Cancel(); } catch { /* ignore */ }
        _edgeEvalCtsAv = new CancellationTokenSource();
        _ = EdgeEvalDelayedAv(_edgeEvalCtsAv.Token);
    }

    private async Task EdgeEvalDelayedAv(CancellationToken ct)
    {
        try
        {
            await Task.Delay(EdgeHideEvalDelayMsAv, ct);
            if (!ct.IsCancellationRequested) EvaluateEdgeDockAv();
        }
        catch (OperationCanceledException) { /* 新一次拖拽/移动接管评估，正常取消 */ }
        catch (Exception ex) { _logger.LogDebug(ex, "贴边隐藏延迟评估异常，忽略。"); }
    }

    /// <summary>评估当前窗口是否贴边：贴边 → 记录原始位置并滑出隐藏；不贴边 → 解除贴边状态。</summary>
    private void EvaluateEdgeDockAv()
    {
        if (_window == null || !_window.IsVisible) return;
        if (!_settings.FloatingScheduleEdgeHide) return;
        if (_edgeAnimatingAv || _hideAnimActiveAv) return;   // 贴边滑移 / 隐藏显示过渡中不评估贴边（避免动画期间窗口被挪动）
        if (_jellySizingAv) return;   // 形变中的尺寸/位置不是最终值：EndJellySizingAv 会重新调度一次评估
        try
        {
            // 取窗口所在屏幕（对齐 ClassIsland MainWindow 用法：TopLevel.Screens 实例属性 + ScreenFromWindow）
            // 工作区用缓存兜底：窗口已离屏（贴边隐藏）时 ScreenFromWindow 为 null，不能因此放弃评估
            var waResolved = ResolveEdgeWorkAreaAv();
            if (waResolved is not { } wa) return;
            if (!TryGetWindowDeviceSizeAv(out int w, out int h)) return;
            var pos = _window.Position;
            // 已处于隐藏态且位置就是隐藏目标 → 无需处理
            if (_edgeHiddenAv && pos == _edgeHiddenPosAv) return;

            // 与四边的距离（可为负=已越过边缘）；取 <阈值 中最小的边。
            int dLeft = pos.X - wa.X;
            int dRight = (wa.X + wa.Width) - (pos.X + w);
            int dTop = pos.Y - wa.Y;
            int dBottom = (wa.Y + wa.Height) - (pos.Y + h);
            // 多屏：与另一台显示器相邻的内部分界线不算贴边（否则跨屏时会被误判贴边而滑出隐藏）。
            string? side = null;
            int best = EdgeHideThresholdAv;
            if (dLeft < best && !IsEdgeFacingAnotherScreenAv("left", wa, pos, w, h)) { best = dLeft; side = "left"; }
            if (dRight < best && !IsEdgeFacingAnotherScreenAv("right", wa, pos, w, h)) { best = dRight; side = "right"; }
            if (dTop < best && !IsEdgeFacingAnotherScreenAv("top", wa, pos, w, h)) { best = dTop; side = "top"; }
            if (dBottom < best && !IsEdgeFacingAnotherScreenAv("bottom", wa, pos, w, h)) { best = dBottom; side = "bottom"; }

            if (side == null)
            {
                // 不贴边 → 解除贴边状态（窗口已在用户放置位置，无需移动）
                if (_edgeDockedAv)
                {
                    _edgeDockedAv = false;
                    _edgeHiddenAv = false;
                    _edgeSideAv = null;
                    _edgeHoverTicksAv = 0;
                    _edgeHoverLastInAv = false;
                }
                // 【贴边隐藏延迟】不再贴边 → 取消挂起的延迟滑出
                try { _edgeSlideOutDelayCtsAv?.Cancel(); } catch { }
                _edgeSlideOutPendingAv = false;
                return;
            }

            // 贴边：当前位置若不是隐藏目标位（= 用户拖到的原始贴边位置）→ 记录为滑回目标。
            // 【隐藏态不得覆盖】隐藏时 pos 就是隐藏位而非用户位置：尺寸变化等会造成它与
            //   _edgeHiddenPosAv 暂时不一致，若无条件覆盖会把"用户位置"污染成屏幕外的隐藏位。
            if (!_edgeDockedAv || (!_edgeHiddenAv && pos != _edgeHiddenPosAv))
            {
                _edgeDockedPosAv = pos;
                _edgeSideAv = side;
                _edgeDockedAv = true;
                _edgeHoverTicksAv = 0;
                _edgeHoverLastInAv = true;   // 刚拖完视为光标在窗口附近，避免立即回滑
            }

            // 计算滑出后的隐藏位置：沿贴靠边移出，只保留 EdgeHideVisibleStripAv 像素可见条
            if (!TryComputeEdgeHiddenPosAv(side, _edgeDockedPosAv, w, h, wa, out var hiddenAv))
                return;
            _edgeHiddenPosAv = hiddenAv;
            _edgeLastSizeWAv = w;
            _edgeLastSizeHAv = h;
            // 【自愈】隐藏态下窗口必须正好停在"按当前尺寸算出的隐藏位"：尺寸变化后旧位置会让窗口
            //   整块移出屏幕（连 6px 可见条都没有），这里立即纠正，使状态无需等下一次滑出就恢复正确。
            if (_edgeHiddenAv && pos != hiddenAv)
            {
                try { _window.Position = hiddenAv; } catch { }
            }
            // 【贴边隐藏延迟】刚判定贴边不立即滑出，等待用户设置的延迟秒数（默认 3s）后再滑出；
            //  等待期间若光标进入可见条 / 用户拖走 / 关闭开关，延迟任务会被取消或重新校验后放弃。
            if (!_edgeHiddenAv && !_edgeSlideOutPendingAv)
                ScheduleEdgeSlideOutAv();
        }
        catch (Exception ex) { _logger.LogDebug(ex, "贴边隐藏评估异常，忽略。"); }
    }

    /// <summary>
    /// 计算"滑出隐藏位"：沿贴靠边移出，只保留 <see cref="EdgeHideVisibleStripAv"/> 像素可见条。
    /// 【必须按当前窗口尺寸算】left/top 的隐藏位含"减尺寸"项（边缘 - 宽/高 + 可见条），
    /// 尺寸变化后旧隐藏位不再成立 —— 尺寸变小时窗口连可见条一起被推出屏幕（见 RefreshEdgeGeometryOnResizeAv）。
    /// </summary>
    private static bool TryComputeEdgeHiddenPosAv(string side, PixelPoint docked, int w, int h, PixelRect wa, out PixelPoint pos)
    {
        int hx = docked.X, hy = docked.Y;
        switch (side)
        {
            case "left": hx = wa.X - w + EdgeHideVisibleStripAv; break;
            case "right": hx = wa.X + wa.Width - EdgeHideVisibleStripAv; break;
            case "top": hy = wa.Y - h + EdgeHideVisibleStripAv; break;
            case "bottom": hy = wa.Y + wa.Height - EdgeHideVisibleStripAv; break;
            default: pos = docked; return false;
        }
        pos = new PixelPoint(hx, hy);
        return true;
    }

    // 贴边状态下最近一次已知的窗口设备像素尺寸（用于尺寸变化检测）
    private int _edgeLastSizeWAv, _edgeLastSizeHAv;
    // 贴边时记录下来的屏幕工作区（隐藏位计算的权威来源，见 ResolveEdgeWorkAreaAv）
    private PixelRect? _edgeWorkAreaAv;

    /// <summary>
    /// 取"隐藏位计算所用的屏幕工作区"。
    /// 【关键修复：离屏后查不到屏幕导致自愈永久卡死】
    ///   贴边隐藏后窗口被移出屏幕，Avalonia 的 <c>Screens.ScreenFromWindow</c> 此时会返回 null
    ///   （窗口矩形与任何显示器都不相交）。而"内容变矮需要重算隐藏位"恰恰发生在这种离屏状态下，
    ///   若此刻才去查屏幕 → null → 算不出隐藏位 → 窗口永久停在屏幕外（连 6px 可见条都没有）。
    ///   故：能查到屏幕（窗口在屏上时）就用实时值并刷新缓存；查不到就用"贴边时记录的"工作区兜底。
    /// 【置顶可压任务栏】置顶窗口在任务栏之上，贴边基准改用显示器物理边界（Bounds），
    ///   否则底部只能贴到任务栏上沿、任务栏收起后还会留下一条无法贴靠的空带。
    /// </summary>
    private PixelRect? ResolveEdgeWorkAreaAv()
    {
        try
        {
            if (_window == null) return _edgeWorkAreaAv;
            var screen = _window.Screens?.ScreenFromWindow(_window);
            if (screen != null)
            {
                _edgeWorkAreaAv = _settings.FloatingScheduleWindowLayer == FloatingScheduleWindowLayer.Topmost
                    ? screen.Bounds
                    : screen.WorkingArea;
                return _edgeWorkAreaAv;
            }
        }
        catch { }
        return _edgeWorkAreaAv;
    }

    /// <summary>
    /// 【修复：内容变矮/变窄后贴边隐藏的窗口整块跑出屏幕】
    ///   贴边隐藏位是按"当时的窗口尺寸"算出来的，而悬浮窗是 SizeToContent：内容一变化（上课后课间行消失、
    ///   课表行数变化、从有课切到无课占位等）窗口宽高就会变。旧隐藏位对旧尺寸成立：
    ///     · 贴上边隐藏时 隐藏Y = 工作区上边 - 高度 + 6px → 高度变矮 → 窗口底边跑到屏幕上方 → 完全不可见；
    ///     · 贴左边隐藏时 隐藏X = 工作区左边 - 宽度 + 6px → 宽度变窄 → 窗口右边跑到屏幕左侧 → 完全不可见。
    ///   故布局（尺寸）变化时按新尺寸重算隐藏位；处于隐藏态则直接把窗口移到新隐藏位（可见条保持 6px）。
    /// </summary>
    private void RefreshEdgeGeometryOnResizeAv()
    {
        try
        {
            if (_window == null) return;
            if (!_edgeDockedAv || _dragActiveAv) return;   // 未贴边 / 拖拽中：与隐藏位无关
            // 形变中窗口尺寸是被缩放出来的中间态，不能当成用户尺寸记进隐藏位缓存
            if (_jellySizingAv) return;
            // 【隐藏/显示过渡动画】动画期间窗口位置由动画独占驱动：此处若按尺寸自愈写 Position 会与之争抢
            if (_hideAnimActiveAv) return;
            if (!TryGetWindowDeviceSizeAv(out int w, out int h)) return;
            if (w == _edgeLastSizeWAv && h == _edgeLastSizeHAv) return;   // 尺寸没变 → 零开销返回（避免布局回调循环）
            // 【关键修复】只有应用成功才提交尺寸缓存：否则一旦某次应用失败（如窗口已离屏、算不出隐藏位），
            //   缓存却已更新 → 此后永远判定"尺寸没变" → 再也不会重试，窗口永久停在屏幕外。
            if (!ApplyEdgeHiddenPosAv(w, h)) return;
            _edgeLastSizeWAv = w;
            _edgeLastSizeHAv = h;
        }
        catch { /* 布局回调中的异常不得外泄 */ }
    }

    /// <summary>按给定尺寸重算并应用隐藏位：隐藏态立即落位；滑出动画中则同步动画目标（旧目标只对旧尺寸成立）。
    /// 返回是否成功算出了隐藏位（false = 算不出，调用方不得提交尺寸缓存，以便后续重试）。</summary>
    private bool ApplyEdgeHiddenPosAv(int w, int h)
    {
        if (_window == null || _edgeSideAv is not { } side) return false;
        // 工作区用缓存兜底：窗口已离屏时 ScreenFromWindow 为 null（正是需要重算的场景）
        var waResolved = ResolveEdgeWorkAreaAv();
        if (waResolved is not { } work) return false;
        if (!TryComputeEdgeHiddenPosAv(side, _edgeDockedPosAv, w, h, work, out var hidden)) return false;
        _edgeHiddenPosAv = hidden;
        if (_edgeHiddenAv && !_edgeAnimatingAv)
        {
            try { _window.Position = hidden; PingRenderKeepAliveAv(); } catch { }
        }
        else if (_edgeAnimatingAv && _edgeAnimWillHideAv)
        {
            _edgeAnimTargetAv = hidden;
        }
        return true;
    }

    /// <summary>
    /// 【置顶/置底切换】按新层级的定位基准重新锚定窗口位置（仅在切换层级那一刻调用）。
    /// 置顶以显示器物理边界定位、置底以工作区定位，两条基准矩形在任务栏所在边相差一条任务栏厚度，于是：
    ///   · 置底 → 置顶：停靠位/隐藏位仍贴着工作区底边 → 距新基准（物理底边）差一条任务栏，
    ///     贴边评估会判定"已不贴边"而解除停靠，窗口从此不再自动隐藏；
    ///   · 置顶 → 置底：窗口（隐藏态下只剩 6px 可见条）落进任务栏条带 → 被任务栏永久遮住，光标也够不着可见条。
    /// 故切换后把停靠位重新贴到同一条边上，并保持"隐藏/显示"状态不变（写死位置、不播滑移动画）。
    /// 旧基准下的隐藏位与挂起的滑出计划必须一并作废，否则会按旧基准把窗口滑到错误位置。
    /// 未贴边时把窗口夹回新基准范围（置顶→置底后窗口可能压在任务栏条带上）。
    /// </summary>
    private void ReanchorEdgeOnLayerChangeAv()
    {
        if (_window == null || _dragActiveAv) return;   // 拖动中位置归拖动所有，松手后由 EndDragAv 重新评估
        try
        {
            if (_edgeDockedAv && _edgeSideAv is { } side
                && TryGetWindowDeviceSizeAv(out int w, out int h)
                && ResolveEdgeWorkAreaAv() is { } rect)
            {
                try { _edgeEvalCtsAv?.Cancel(); } catch { }
                try { _edgeSlideOutDelayCtsAv?.Cancel(); } catch { }
                _edgeSlideOutPendingAv = false;
                StopEdgeSlideTimerAv();   // 滑移中途中止：下面直接落到新位置，不再逐帧补间
                _edgeAnimatingAv = false;

                var docked = _edgeDockedPosAv;
                switch (side)
                {
                    case "left": docked = new PixelPoint(rect.X, docked.Y); break;
                    case "right": docked = new PixelPoint(rect.X + rect.Width - w, docked.Y); break;
                    case "top": docked = new PixelPoint(docked.X, rect.Y); break;
                    case "bottom": docked = new PixelPoint(docked.X, rect.Y + rect.Height - h); break;
                }
                if (!TryComputeEdgeHiddenPosAv(side, docked, w, h, rect, out var hidden)) return;
                _edgeDockedPosAv = docked;
                _edgeHiddenPosAv = hidden;
                _edgeLastSizeWAv = w;
                _edgeLastSizeHAv = h;
                _edgeHoverTicksAv = 0;
                _edgeHoverLastInAv = !_edgeHiddenAv;
                _settings.FloatingSchedulePositionX = docked.X;
                _settings.FloatingSchedulePositionY = docked.Y;
                if (_hideAnimActiveAv && _hideAnimBasePosAv is not null)
                {
                    // 隐藏/显示过渡按"基准位 + 位移量"逐帧落位：基准要换成新停靠位，位移量按新基准重算，
                    //  否则动画结束复位到旧基准，窗口又回到任务栏条带里。
                    _hideAnimBasePosAv = docked;
                    _hideAnimDeltaAv = new Vector(0, rect.Y - h - HideShowDistanceExtraAv - docked.Y);
                }
                else
                {
                    try { _window.Position = _edgeHiddenAv ? hidden : docked; } catch { }
                    PingRenderKeepAliveAv();
                    if (!_edgeHiddenAv) ScheduleEdgeSlideOutAv();   // 保持原有"贴边后再延迟滑出"的节奏
                }
                return;
            }

            // 未贴边：夹回新基准（置顶窗口压在任务栏条带上时，切到置底会被任务栏遮住下半截）
            var clamped = ClampDragTargetToScreenAv(_window.Position);
            if (clamped != _window.Position)
            {
                _window.Position = clamped;
                PingRenderKeepAliveAv();
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "层级切换后重锚贴边位置异常，忽略。"); }
    }

    /// <summary>发起一次滑入/滑出平移动画（200ms，CubicEaseOut 风格插值；不阻塞 UI 线程）。</summary>
    private void EdgeSlideToAv(PixelPoint target, bool willBeHidden)
    {
        if (_window == null) return;
        StopEdgeSlideTimerAv();
        _edgeAnimatingAv = true;
        var from = _window.Position;
        if (from == target)
        {
            // 已在目标位：直接落状态，不起动画
            _edgeAnimatingAv = false;
            _edgeHiddenAv = willBeHidden;
            return;
        }
        _edgeAnimFromAv = from;
        _edgeAnimTargetAv = target;
        _edgeAnimWillHideAv = willBeHidden;
        _edgeAnimStartTicksAv = Environment.TickCount64;
        if (_edgeSlideTimerAv == null)
        {
            // Render 优先级：每个渲染帧 Tick 一次（与 Avalonia 内置动画系统同款驱动模式），
            //  帧距 ≈ 显示器刷新周期（60Hz→16.7ms），不再受 Task.Delay 时钟粒度（~15.6ms 额外延迟）拖累。
            _edgeSlideTimerAv = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(1)   // Render 优先级下 1ms 间隔即"每帧一次"
            };
            _edgeSlideTimerAv.Tick += EdgeSlideTimer_Tick;
        }
        _edgeSlideTimerAv.Start();
    }

    private void EdgeSlideTimer_Tick(object? sender, EventArgs e)
    {
        if (_window == null) { StopEdgeSlideTimerAv(); _edgeAnimatingAv = false; return; }
        try
        {
            double t = (Environment.TickCount64 - _edgeAnimStartTicksAv) / (double)EdgeHideAnimMsAv;
            if (t >= 1.0)
            {
                StopEdgeSlideTimerAv();
                _window.Position = _edgeAnimTargetAv;
                _edgeHiddenAv = _edgeAnimWillHideAv;
                _edgeHoverTicksAv = 0;
                _edgeHoverLastInAv = !_edgeAnimWillHideAv;  // 滑出后按"光标不在条内"起算，滑回后按"在窗口内"起算
                _edgeAnimatingAv = false;
                return;
            }
            double eased = 1 - Math.Pow(1 - t, 3);   // CubicEaseOut
            var ep = new PixelPoint(
                (int)Math.Round(_edgeAnimFromAv.X + (_edgeAnimTargetAv.X - _edgeAnimFromAv.X) * eased),
                (int)Math.Round(_edgeAnimFromAv.Y + (_edgeAnimTargetAv.Y - _edgeAnimFromAv.Y) * eased));
            _window.Position = ep;
            PingRenderKeepAliveAv();   // 贴边滑移：位置在变
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "贴边滑入/滑出动画异常，直接落到目标位置。");
            try { StopEdgeSlideTimerAv(); _window.Position = _edgeAnimTargetAv; _edgeHiddenAv = _edgeAnimWillHideAv; } catch { }
            _edgeAnimatingAv = false;
        }
    }

    /// <summary>停止滑移动画计时器（若存在）。幂等。</summary>
    private void StopEdgeSlideTimerAv()
    {
        try
        {
            if (_edgeSlideTimerAv != null && _edgeSlideTimerAv.IsEnabled) _edgeSlideTimerAv.Stop();
        }
        catch { }
    }

    /// <summary>光标是否在当前窗口"屏幕内可见部分"（隐藏态=6px 可见条）内。仅 Windows 有全局光标查询。</summary>
    private bool IsPointerInEdgeStripAv()
    {
        if (_window == null || !_window.IsVisible) return false;
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (!GetCursorPos(out var pt)) return false;
                var screen = _window.Screens?.ScreenFromWindow(_window);
                if (screen == null) return false;
                // 置顶窗口在任务栏之上：可见区域按显示器物理边界算，否则贴到屏幕底边的可见条
                // 会落在工作区之外被判成"指针不在可见条内"，滑出后永远滑不回来。
                var wa = _settings.FloatingScheduleWindowLayer == FloatingScheduleWindowLayer.Topmost
                    ? screen.Bounds
                    : screen.WorkingArea;
                if (!TryGetWindowDeviceSizeAv(out int w, out int h)) return false;
                var pos = _window.Position;
                // 窗口矩形与工作区交集 = 用户实际可见部分（隐藏态下即约 6px 可见条）
                int x1 = Math.Max(pos.X, wa.X), y1 = Math.Max(pos.Y, wa.Y);
                int x2 = Math.Min(pos.X + w, wa.X + wa.Width), y2 = Math.Min(pos.Y + h, wa.Y + wa.Height);
                if (x2 <= x1 || y2 <= y1) return false;
                return pt.X >= x1 && pt.X < x2 && pt.Y >= y1 && pt.Y < y2;
            }
            catch { return false; }
        }
#endif
        // 非 Windows：无全局光标轮询兜底（与 IsPointerInWindowAv 同策略），贴边隐藏退化为"只隐藏不滑回"
        return false;
    }

    /// <summary>50ms 轮询（挂在 _hoverFadeTimer Tick 上）：光标进入可见条 → 滑回原位；离开且仍贴边 → 再滑回隐藏。</summary>
    private void UpdateEdgeHoverAv()
    {
        if (!_settings.FloatingScheduleEdgeHide) return;
        if (_window == null || !_window.IsVisible) return;
        if (!_edgeDockedAv || _edgeAnimatingAv || _hideAnimActiveAv) return;
        try
        {
            bool inStrip = IsPointerInEdgeStripAv();
            if (inStrip == _edgeHoverLastInAv) _edgeHoverTicksAv++;
            else { _edgeHoverLastInAv = inStrip; _edgeHoverTicksAv = 1; }
            if (_edgeHoverTicksAv < 2) return;   // ~100ms 去抖，防光标贴边抖动来回触发

            if (_edgeHiddenAv && inStrip)
            {
                // 滑回原位（隐藏态下光标进入可见条 → 展示）
                EdgeSlideToAv(_edgeDockedPosAv, willBeHidden: false);   // 滑回原位
                return;
            }
            // 【悬停不阻止隐藏】只要贴边且未隐藏且无挂起滑出 → 安排延迟滑出（ScheduleEdgeSlideOutAv 内部
            //  仅被"正在拖动"阻止；光标悬停窗口/可见条不再取消或阻止滑出）。
            if (!_edgeHiddenAv && !_edgeSlideOutPendingAv)
                ScheduleEdgeSlideOutAv();
        }
        catch (Exception ex) { _logger.LogDebug(ex, "贴边隐藏光标轮询异常，忽略。"); }
    }

    /// <summary>读取"贴边隐藏延迟时间"（秒，0~60，精确 0.1）并换算为毫秒；异常/未设时回退默认 3 秒。</summary>
    private int GetEdgeHideDelayMsAv()
    {
        try
        {
            var sec = Math.Clamp(_settings.FloatingScheduleEdgeHideDelay, 0.0, 60.0);
            return (int)Math.Round(sec * 1000.0);
        }
        catch { return 3000; }
    }

    /// <summary>
    /// 安排一次"延迟滑出隐藏"：等待 GetEdgeHideDelayMsAv() 毫秒后，若仍贴边、未隐藏、且当前没在拖动，
    /// 则执行滑出。重复调用会取消上一次未完成的等待（以最后一次为准）。
    /// 【拖动阻止隐藏】_dragActiveAv 时直接返回：用户正在拖窗口，不打断。
    /// 【悬停不阻止隐藏】不再因"光标在窗口内"而取消——鼠标悬停时间表照样会在延迟到期后滑出。
    /// </summary>
    private void ScheduleEdgeSlideOutAv()
    {
        if (!_settings.FloatingScheduleEdgeHide) return;
        if (_dragActiveAv) return;   // 拖动中 → 不安排隐藏
        try { _edgeSlideOutDelayCtsAv?.Cancel(); } catch { }
        _edgeSlideOutDelayCtsAv = new CancellationTokenSource();
        _edgeSlideOutPendingAv = true;
        _ = EdgeSlideOutDelayedAv(_edgeSlideOutDelayCtsAv.Token);
    }

    private async Task EdgeSlideOutDelayedAv(CancellationToken ct)
    {
        int delayMs = GetEdgeHideDelayMsAv();
        try
        {
            if (delayMs > 0)
                await Task.Delay(delayMs, ct);
            else if (ct.IsCancellationRequested)
                ct.ThrowIfCancellationRequested();   // 0 秒且已被取消（如拖动开始）→ 直接放弃，不再滑出
            // delayMs==0 且未取消 → 无等待，落到下方校验并立即执行滑出（0 秒 = 立即隐藏，与 WPF 到期时间戳语义对齐）
        }
        catch (OperationCanceledException) { return; }   // 被取消（拖动开始/滑回/新一次调度/关闭）——不再滑出
        catch (Exception ex) { _logger.LogDebug(ex, "贴边隐藏延迟等待异常，忽略。"); return; }

        _edgeSlideOutPendingAv = false;
        // 延迟到点后重新校验状态：仍贴边、未隐藏、未在动画中、未在拖动 → 才滑出
        if (!_settings.FloatingScheduleEdgeHide) return;
        if (_window == null || !_window.IsVisible) return;
        if (!_edgeDockedAv || _edgeHiddenAv || _edgeAnimatingAv || _hideAnimActiveAv) return;
        if (_dragActiveAv) return;   // 【拖动阻止隐藏】用户仍在拖动 → 放弃本次滑出（松手后由 EndDrag 重新调度）
        EdgeSlideToAv(_edgeHiddenPosAv, willBeHidden: true);
    }

    /// <summary>关闭贴边隐藏：取消动画与防抖、恢复贴边前位置并持久化、清空全部状态。</summary>
    private void DisableEdgeHideAv()
    {
        try { _edgeEvalCtsAv?.Cancel(); } catch { }
        StopEdgeSlideTimerAv();   // 【贴边动画·帧率优化】停掉 Render 计时器
        try { _edgeSlideOutDelayCtsAv?.Cancel(); } catch { }   // 【贴边隐藏延迟】取消未完成的延迟滑出
        _edgeSlideOutPendingAv = false;
        try
        {
            if (_edgeDockedAv && _window != null && _window.IsVisible)
            {
                // 恢复窗口到贴边前位置（动画中/隐藏态时位置不是用户位置）
                if (_edgeHiddenAv || _edgeAnimatingAv)
                    _window.Position = _edgeDockedPosAv;
                _settings.FloatingSchedulePositionX = _edgeDockedPosAv.X;
                _settings.FloatingSchedulePositionY = _edgeDockedPosAv.Y;
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "关闭贴边隐藏恢复位置异常，忽略。"); }
        _edgeDockedAv = false;
        _edgeHiddenAv = false;
        _edgeAnimatingAv = false;
        _edgeSideAv = null;
        _edgeHoverTicksAv = 0;
        _edgeHoverLastInAv = false;
        // 尺寸缓存归零：下次重新贴边时强制按当时尺寸重算隐藏位（避免沿用上一次贴边的尺寸基线）
        _edgeLastSizeWAv = 0;
        _edgeLastSizeHAv = 0;
        _edgeWorkAreaAv = null;   // 工作区缓存同理：下次重新贴边时按当时的屏幕实时采集
    }

    // ============ 悬浮窗隐藏（时间表悬浮窗"隐藏悬浮窗"功能，Avalonia 端）============
    //  全部判定走反射/宿主 DI；任何异常或拿不到宿主资源时保守"不隐藏"，避免误遮蔽悬浮窗内容。
    private bool IsHostHideSettingOnAv(string propName)
    {
        try
        {
            // 按需解析（宿主服务可能晚于悬浮窗建立才就绪；Detach 之后也需要重新取到）
            if (_hostSettingsObjAv == null && !EnsureHostSettingsResolvedAv()) return false;
            return ReflectProp(_hostSettingsObjAv, propName) is bool b && b;
        }
        catch { return false; }
    }

    /// <summary>
    /// 解析并缓存宿主主窗口对象（用于读取"主界面是否可见"）。
    /// 解析顺序：① ClassIsland.Core.AppBase.Current.MainWindow（宿主持有的权威引用，2.1.x 起显式赋值）
    ///          → ② Avalonia 生命周期 MainWindow → ③ 已打开窗口里类型名含 "MainWindow" 的那个
    ///          → ④ 生命周期 MainWindow（保留旧行为）→ ⑤ 生命周期上的 MainWindow 属性（反射兜底）。
    /// 【FA3 修复】Avalonia 12 下宿主的启动是异步的，ClassicDesktopStyleApplicationLifetime.MainWindow
    ///   可能为 null（宿主 Show 主窗晚于 Start），旧实现直接判空 → "跟随主界面隐藏规则"整体失效；
    ///   且 FA3 宿主会先创建启动画面窗口 SplashWindow，MainWindow 也可能指向它（关闭后会让悬浮窗被永久误判为"应隐藏"），
    ///   故 ② 只采用"类型名像主窗口"的窗口。
    /// </summary>
    private Avalonia.Controls.Window? ResolveHostMainWindowAv()
    {
        try
        {
            // ① ClassIsland.Core.AppBase.Current.MainWindow（宿主自己维护的主窗口引用）
            try
            {
                var tAppBase = FindHostServiceType("ClassIsland.Core.AppBase");
                var app = tAppBase?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                var mw = app?.GetType().GetProperty("MainWindow", BindingFlags.Instance | BindingFlags.Public)
                                 ?.GetValue(app) as Avalonia.Controls.Window;
                if (mw != null) return mw;
            }
            catch { }

            var lifetime = Application.Current?.ApplicationLifetime;
            if (lifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                // ② 生命周期主窗口（仅当类型名像主窗口，避免误取启动画面 SplashWindow）
                if (IsLikelyHostMainWindowAv(desktop.MainWindow)) return desktop.MainWindow!;

                // ③ 兜底：在已打开窗口里找宿主的 MainWindow（排除本插件自己的悬浮窗等）
                try
                {
                    foreach (var w in desktop.Windows)
                    {
                        if (IsLikelyHostMainWindowAv(w)) return w!;
                    }
                }
                catch { }

                // ④ 保留旧行为：找不到名字匹配的窗口时仍用生命周期主窗口
                if (desktop.MainWindow != null) return desktop.MainWindow;
            }
            if (lifetime is Avalonia.Controls.ApplicationLifetimes.ISingleViewApplicationLifetime single)
                return single.MainView as Avalonia.Controls.Window;

            // ⑤ 理论兜底：生命周期上的 MainWindow 属性
            var p = lifetime?.GetType().GetProperty("MainWindow", BindingFlags.Instance | BindingFlags.Public);
            return p?.GetValue(lifetime) as Avalonia.Controls.Window;
        }
        catch { return null; }
    }

    /// <summary>窗口类型名是否像宿主主窗口（ClassIsland.MainWindow）。用于排除启动画面等短命/干扰窗口。</summary>
    private static bool IsLikelyHostMainWindowAv(Avalonia.Controls.Window? w)
        => w != null && w.GetType().Name.IndexOf("MainWindow", StringComparison.Ordinal) >= 0;

    /// <summary>
    /// 解析宿主主窗口的"内容根"（ClassIsland 主界面 x:Name="GridRoot" 的 Grid）。
    /// 【FA3 修复】ClassIsland 2.1.x 起隐藏主界面不再 Hide() 窗口，而是把内容根 GridRoot 的 IsVisible 置 false
    ///   （见 MainWindow.VisibilityAnimation.SetContentVisibilityImmediately，退场动画结束后才置 false），窗口本身始终可见。
    ///   因此判断"主界面是否被隐藏"必须看内容根，只看 Window.IsVisible 会恒为 true。
    ///   视觉树为前序遍历，最外层的 GridRoot 先被访问到，命中即主界面内容根。
    /// </summary>
    private static Avalonia.Controls.Control? ResolveHostMainContentRootAv(Avalonia.Controls.Window w)
    {
        try
        {
            return w.GetVisualDescendants()
                .OfType<Avalonia.Controls.Control>()
                .FirstOrDefault(c => c.Name == "GridRoot");
        }
        catch { return null; }
    }

    /// <summary>
    /// 带缓存的宿主内容根解析：窗口不变且缓存控件仍挂在该窗口视觉树上时直接复用，
    /// 避免 FollowHost 默认档每次可见性检测都遍历整棵宿主视觉树。
    /// </summary>
    private Avalonia.Controls.Control? GetHostMainContentRootCachedAv(Avalonia.Controls.Window w)
    {
        // 内容根 GridRoot 与宿主主窗口同生命周期；按窗口身份缓存即可（主窗口重建时身份变化会自动重解析）。
        // 不使用 GetVisualRoot() 扩展：其在不同 Avalonia 大版本上的可用性不一致。
        if (_hostContentRootAv != null && _hostContentRootWndAv == w)
        {
            return _hostContentRootAv;
        }

        var root = ResolveHostMainContentRootAv(w);
        _hostContentRootWndAv = w;
        _hostContentRootAv = root;
        return root;
    }

    /// <summary>
    /// 读取宿主主界面内容根的"目标可见性"（ClassIsland.MainWindow.GetIsContentVisibleRequested 附加属性）。
    /// 该值由宿主样式绑定驱动，在隐藏/显示动画**起播瞬间**就翻转；而 GridRoot.IsVisible 要等动画结束才翻转。
    /// 返回 null = 该宿主版本无此信号（退回看实际可见性，行为与旧版一致）。
    /// </summary>
    private bool? HostMainContentVisibleRequestedAv(Avalonia.Controls.Window w, Avalonia.Controls.Control root)
    {
        try
        {
            if (_hostContentVisibleGetterOwnerAv != w.GetType())
            {
                _hostContentVisibleGetterOwnerAv = w.GetType();
                _hostContentVisibleGetterAv = null;
                foreach (var m in w.GetType().GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name != "GetIsContentVisibleRequested" || m.ReturnType != typeof(bool)) continue;
                    var ps = m.GetParameters();
                    if (ps.Length != 1 || !ps[0].ParameterType.IsInstanceOfType(root)) continue;
                    _hostContentVisibleGetterAv = m;
                    break;
                }
            }
            if (_hostContentVisibleGetterAv == null) return null;
            return _hostContentVisibleGetterAv.Invoke(null, new object[] { root }) is bool b ? b : (bool?)null;
        }
        catch { return null; }
    }

    private bool HostMainWindowIsVisibleAv()
    {
        try
        {
            var w = _hostMainWndAv;
            if (w == null)
            {
                w = ResolveHostMainWindowAv();
                if (w == null) return true;   // 拿不到主窗口 → 视为可见，不隐藏
                // 只在"类型名像宿主主窗口"时缓存：启动画面等短命窗口不缓存，下次调用重新解析
                if (IsLikelyHostMainWindowAv(w)) _hostMainWndAv = w;
            }
            if (!w.IsVisible) return false;
            // 【FA3】窗口可见 ≠ 主界面可见：2.1.x 隐藏主界面只把内容根 GridRoot.IsVisible 置 false，窗口本身不隐藏
            var contentRoot = GetHostMainContentRootCachedAv(w);
            if (contentRoot != null)
            {
                // 【与主界面同步起播】先看"目标可见性"（动画起播即翻转），避免等主界面动画播完（滞后 250ms+）才跟隐藏
                if (HostMainContentVisibleRequestedAv(w, contentRoot) == false) return false;
                if (!contentRoot.IsVisible) return false;
            }
            return true;
        }
        catch { return true; }
    }

#if WINDOWS
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT_HIDE_AV lpRect);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT_HIDE_AV { public int Left, Top, Right, Bottom; }

    /// <summary>前台窗口是否为桌面（Progman/WorkerW）。是 → 不算最大化/全屏（与 ClassIsland 语义一致）。</summary>
    private static bool IsDesktopForegroundAv()
    {
        try
        {
            var h = GetForegroundWindow();
            var sb = new System.Text.StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            var name = sb.ToString();
            return name is "WorkerW" or "Progman";
        }
        catch { return false; }
    }
#endif

    /// <summary>前台窗口是否为"最大化"（其窗口矩形覆盖所在屏幕工作区）。多屏/分屏均正确。</summary>
    private bool IsForegroundWindowMaximizedAv()
    {
#if WINDOWS
        try
        {
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            if (IsDesktopForegroundAv()) return false;
            if (!GetWindowRect(h, out var rc)) return false;
            var screen = _window?.Screens?.ScreenFromWindow(_window);
            if (screen == null) return false;
            var wnd = new PixelRect(rc.Left, rc.Top, Math.Max(0, rc.Right - rc.Left), Math.Max(0, rc.Bottom - rc.Top));
            return screen.WorkingArea.Contains(wnd);
        }
        catch { return false; }
#else
        return false;
#endif
    }

    /// <summary>前台窗口是否为"全屏"（其窗口矩形覆盖所在屏幕完整边界）。</summary>
    private bool IsForegroundWindowFullscreenAv()
    {
#if WINDOWS
        try
        {
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            if (IsDesktopForegroundAv()) return false;
            if (!GetWindowRect(h, out var rc)) return false;
            var screen = _window?.Screens?.ScreenFromWindow(_window);
            if (screen == null) return false;
            var wnd = new PixelRect(rc.Left, rc.Top, Math.Max(0, rc.Right - rc.Left), Math.Max(0, rc.Bottom - rc.Top));
            return screen.Bounds.Contains(wnd);
        }
        catch { return false; }
#else
        return false;
#endif
    }

    /// <summary>解析并缓存宿主 IRulesetService 实例。</summary>
    private object? ResolveHostRulesetServiceAv()
    {
        try
        {
            if (IAppHost.Host == null) return null;
            var t = FindHostServiceType("ClassIsland.Core.Abstractions.Services.IRulesetService");
            if (t == null) return null;
            return IAppHost.Host.Services.GetService(t);
        }
        catch { return null; }
    }

    /// <summary>高级模式：复用宿主隐藏规则集 HideRules 经 IRulesetService.IsRulesetSatisfied 判定。</summary>
    private bool IsHideRulesSatisfiedAv()
    {
        try
        {
            _hostRulesetServiceAv ??= ResolveHostRulesetServiceAv();
            if (_hostRulesetServiceAv == null) return false;
            // 按需解析宿主 Settings（隐藏规则集就挂在它上面；旧实现依赖"建立悬浮窗时的订阅"顺带赋值，缺失即静默失效）
            if (_hostSettingsObjAv == null && !EnsureHostSettingsResolvedAv()) return false;
            var rules = ReflectProp(_hostSettingsObjAv, "HideRules");
            if (rules == null) return false;
            // 按参数类型挑选重载：避免同名重载导致 AmbiguousMatchException，也容忍签名演进（不写死参数个数以外的东西）
            System.Reflection.MethodInfo? m = null;
            foreach (var cand in _hostRulesetServiceAv.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (cand.Name != "IsRulesetSatisfied") continue;
                var ps = cand.GetParameters();
                if (ps.Length != 1) continue;
                if (!ps[0].ParameterType.IsInstanceOfType(rules)) continue;
                m = cand;
                break;
            }
            if (m == null) return false;
            return m.Invoke(_hostRulesetServiceAv, new[] { rules }) is bool b && b;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "高级模式隐藏规则判定异常（保守视为不隐藏）");
            return false;
        }
    }

    /// <summary>按当前隐藏模式计算"是否应隐藏悬浮窗"。期望隐藏 → true；任何异常 → false（不隐藏）。</summary>
    private bool EvaluateShouldHideAv()
    {
        try
        {
            switch (_settings.FloatingScheduleHideMode)
            {
                case FloatingScheduleHideMode.FollowHost:
                    return !HostMainWindowIsVisibleAv();
                case FloatingScheduleHideMode.Basic:
                {
                    if (IsHostHideSettingOnAv("HideOnClass"))
                    {
                        var s = ReflectProp(_lessonsService, "CurrentState");
                        if (s is TimeState ts && ts == TimeState.OnClass) return true;
                    }
                    if (IsHostHideSettingOnAv("HideOnMaxWindow") && IsForegroundWindowMaximizedAv()) return true;
                    if (IsHostHideSettingOnAv("HideOnFullscreen") && IsForegroundWindowFullscreenAv()) return true;
                    return false;
                }
                case FloatingScheduleHideMode.Advanced:
                    return IsHideRulesSatisfiedAv();
                case FloatingScheduleHideMode.Never:
                default:
                    return false;
            }
        }
        catch { return false; }
    }

    /// <summary>检查并应用隐藏/显示，仅在"期望状态"与"当前实际状态"不同且非拖拽中时执行 Hide/Show。</summary>
    private void ApplyShouldHideAv()
    {
        // 【独立进程模式】HideMode 规则判定全部留在插件进程（FollowHost 查宿主主窗可见性、基础/高级模式复用宿主设置与规则集），
        // 子进程只跟随 visible 消息显示/隐藏。模式开启但未连接时也要走这里：SendVisible 会缓存期望可见性供 Init 后补发。
        if (IndependentRequested)
        {
            bool wantHideInd = !_settings.EnableFloatingSchedule || EvaluateShouldHideAv();
            bool wantVisible = !wantHideInd;
            // 记录"下发时刻"：动画在子进程，插件侧靠该时刻起的高频窗口期捕捉中途反转
            if (wantVisible != _lastSentVisibleAv)
            {
                _lastSentVisibleAv = wantVisible;
                _lastVisibleChangeTicksAv = Environment.TickCount64;
            }
            _hostProcess?.SendVisible(wantVisible);
            return;
        }
        if (_window == null || !_settings.EnableFloatingSchedule) return;
        if (_dragActiveAv || _edgeAnimatingAv) return;      // 拖动/贴边滑移中不打断
        bool wantHide = EvaluateShouldHideAv();
        // 【自愈】窗口已可见且不在过渡中，却仍关着液态玻璃采样闸门（异常路径漏了开闸）→ 重新放行，
        //   否则背景会永久冻结在恢复显示那一刻的画面上。
        if (!wantHide && !_hideAnimActiveAv && _window.IsVisible && !_glassSampleAllowedAv) ResumeGlassSamplingAv();
        if (_hideAnimActiveAv)
        {
            // 过渡动画进行中：目标翻转时从"当前进度"重新补间（隐式动画语义）——
            //  规则反复切换只会平滑改向，不会"先播完再放下一个"，也不会漂移或抽动。
            if (_hideAnimTargetHiddenAv != wantHide) StartHideShowAv(wantHide);
            return;
        }
        bool currentlyHidden = !_window.IsVisible;
        if (wantHide == currentlyHidden) return;
        if (wantHide)
        {
            // 【退场】播与 ClassIsland 对齐的过渡动画（内容位移 + 淡化），动画结束后才真正 Hide()
            if (!StartHideShowAv(true))
            {
                // 取不到内容/几何时的回退：先恢复到贴边前位置再隐藏，避免恢复时闪现
                try { if (_edgeHiddenAv) _window.Position = _edgeDockedPosAv; } catch { /* ignore */ }
                HideWindow();
            }
        }
        else
        {
            // 【入场】先恢复到用户位置并以"完全移出 + 透明"状态显示，再滑入 + 淡入
            if (!StartHideShowAv(false))
            {
                ShowWindow();
                ResumeGlassSamplingAv();   // 无过渡动画：直接放行采样
            }
            RefreshSchedule();
        }
    }

    /// <summary>
    /// 计算"完全滑出屏幕顶端"所需的窗口 Y 位移增量：
    /// 目标 Y = 工作区上边缘 − 内容高度 − 1（即内容底边刚好越过屏幕顶端）。
    /// 之所以移动**窗口**而不是只移动内容：窗口会把内容裁剪在自身边界内，
    /// 只平移内容只会"原地消失"，无法产生"滑到屏幕顶端再滑出"的效果。
    /// </summary>
    private bool TryResolveHideShowDeltaAv(out Vector delta)
    {
        delta = default;
        if (_window == null) return false;
        var waResolved = ResolveEdgeWorkAreaAv();
        if (waResolved is not { } wa) return false;
        if (!TryGetWindowDeviceSizeAv(out int w, out int h)) return false;

        double targetY = wa.Y - h - HideShowDistanceExtraAv;
        delta = new Vector(0, targetY - _window.Position.Y);
        return true;
    }

    /// <summary>按进度 p（0=完全可见，1=完全滑出屏幕顶端）应用窗口位移与内容透明度。</summary>
    private void ApplyHideShowProgressAv(double p)
    {
        try
        {
            if (_window != null && _hideAnimBasePosAv is { } basePos)
            {
                var hp = new PixelPoint(basePos.X, (int)Math.Round(basePos.Y + _hideAnimDeltaAv.Y * p));
                _window.Position = hp;
            }
        }
        catch { }
        try { if (_containerBorder != null) _containerBorder.Opacity = 1 - p; } catch { }
    }

    /// <summary>
    /// 过渡动画期间禁止窗口交互（拖动/点击）：动画中窗口会滑到屏幕顶端之外，
    /// 此时若允许拖拽会与动画争夺位置，并可能把屏幕外的坐标当成用户位置写进存档（位置异常）。
    /// </summary>
    private void SuppressInteractionAv()
    {
        try { if (_containerBorder != null) _containerBorder.IsHitTestVisible = false; } catch { }
    }

    /// <summary>过渡动画结束后按"点击穿透"设置恢复交互（穿透开启时仍不可交互）。</summary>
    private void RestoreInteractionAv()
    {
        try
        {
            if (_containerBorder != null)
                _containerBorder.IsHitTestVisible = !_settings.FloatingScheduleClickThrough;
        }
        catch { }
    }

    /// <summary>
    /// 开始 / 改向"隐藏或显示"过渡动画（250ms + ClassIsland 的两条贝塞尔缓动，透明度同时 0↔1）。
    /// hidden=true → 退场：窗口整体向上滑到屏幕顶端之外，动画结束后 Hide()；
    /// hidden=false → 入场：窗口先以"完全滑出 + 透明"状态显示，再滑回用户放置位并淡入（避免闪出一帧完整内容）。
    /// 动画进行中再次调用表示"改向"：从当前进度向新目标补间，不跳变（等价于 ClassIsland 的隐式动画）。
    /// 返回 false 表示取不到几何，调用方回退为即时 Hide/Show。
    /// </summary>
    private bool StartHideShowAv(bool hidden)
    {
        if (_window == null || _containerBorder == null) return false;
        try
        {
            // 【液态玻璃采样闸门】过渡期间窗口会滑到屏幕顶端之外，抓到的帧越界部分为纯黑（且过不了全黑判定），
            //   提交上去就是"规则隐藏再恢复后采样异常"。这里先关闸，恢复显示滑入完成后再放行（见 FinishHideShowAv）。
            _glassSampleAllowedAv = false;
            if (!_hideAnimActiveAv)
            {
                // 新的一次过渡：先确定基准位置（用户放置位）与"完全滑出屏幕顶端"的位移量
                if (!hidden && !_window.IsVisible)
                {
                    // 入场且窗口当前不可见：先恢复到用户位置（贴边隐藏态下当前位是隐藏位）
                    try
                    {
                        if (_edgeHiddenAv)
                        {
                            _window.Position = _edgeDockedPosAv;
                            _edgeHiddenAv = false;
                        }
                    }
                    catch { }
                    try { _edgeSlideOutDelayCtsAv?.Cancel(); } catch { }
                    _edgeSlideOutPendingAv = false;
                }
                _hideAnimBasePosAv = _window.Position;
                if (!TryResolveHideShowDeltaAv(out var delta)) { RestoreInteractionAv(); return false; }
                _hideAnimDeltaAv = delta;
                SuppressInteractionAv();   // 动画期间禁止交互，避免与动画争夺位置

                if (!hidden)
                {
                    // 入场：先落到"完全滑出 + 透明"状态再显示，避免先闪出一帧完整内容
                    _hideAnimProgressAv = 1;
                    ApplyHideShowProgressAv(1);
                    ShowWindow();
                }
                else
                {
                    _hideAnimProgressAv = 0;
                }
            }
            else if (TryResolveHideShowDeltaAv(out var deltaNow))
            {
                // 改向：基准与位移量沿用本次过渡，只更新目标（几何可能已变化，同步刷新位移量）
                _hideAnimDeltaAv = deltaNow;
            }

            _hideAnimFromAv = _hideAnimProgressAv;
            _hideAnimTargetHiddenAv = hidden;
            _hideAnimTargetAv = hidden ? 1 : 0;
            _hideAnimDurationMsAv = (int)HideShowDurationAv.TotalMilliseconds;
            _hideAnimEasingAv = hidden ? HideShowExitEasingAv : HideShowEntranceEasingAv;
            _hideAnimStartTicksAv = Environment.TickCount64;
            _hideAnimActiveAv = true;
            if (_hideAnimTimerAv == null)
            {
                _hideAnimTimerAv = new DispatcherTimer(DispatcherPriority.Render)
                {
                    Interval = TimeSpan.FromMilliseconds(1)   // Render 优先级下 1ms 间隔即"每帧一次"
                };
                _hideAnimTimerAv.Tick += HideShowTimer_TickAv;
            }
            _hideAnimTimerAv.Start();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "隐藏/显示过渡动画启动异常，回退即时切换。");
            _hideAnimActiveAv = false;
            RestoreInteractionAv();
            return false;
        }
    }

    private void HideShowTimer_TickAv(object? sender, EventArgs e)
    {
        if (_window == null) { StopHideShowTimerAv(); _hideAnimActiveAv = false; return; }
        try
        {
            double u = (Environment.TickCount64 - _hideAnimStartTicksAv) / (double)_hideAnimDurationMsAv;
            if (u >= 1.0)
            {
                FinishHideShowAv();
                return;
            }
            double eased = _hideAnimEasingAv?.Ease(u) ?? u;
            _hideAnimProgressAv = _hideAnimFromAv + (_hideAnimTargetAv - _hideAnimFromAv) * eased;
            ApplyHideShowProgressAv(_hideAnimProgressAv);
            PingRenderKeepAliveAv();   // 过渡动画：内容透明度/位置在变
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "隐藏/显示过渡动画异常，直接落位。");
            try { FinishHideShowAv(); } catch { }
        }
    }

    /// <summary>
    /// 过渡动画完成：落到目标进度。目标是隐藏 → 标记隐藏态、Hide()，并把窗口位置复位到用户放置位、
    /// 内容复位为"完全可见"（此时窗口不可见，不会闪出；下次入场再从"完全滑出"状态滑回）。
    /// 目标是显示 → 清除隐藏态。
    /// 全程保持"动画进行中"标志，避免复位过程中的位置变化被写进存档。
    /// </summary>
    private void FinishHideShowAv()
    {
        StopHideShowTimerAv();
        if (!_hideAnimActiveAv) return;
        _hideAnimProgressAv = _hideAnimTargetAv;
        ApplyHideShowProgressAv(_hideAnimProgressAv);
        if (_hideAnimTargetHiddenAv)
        {
            _hiddenByAnimAv = true;
            // 贴边滑出态下窗口停在"贴边位"，隐藏期间尺寸自愈会依据旧标记把它挪回屏外 → 下次显示落在屏外。
            //  这里复位"已滑出"标记（保留贴边记录），显示后由贴边状态机按原延迟重新滑出。
            if (_edgeDockedAv)
            {
                _edgeHiddenAv = false;
                _edgeHoverTicksAv = 0;
                _edgeHoverLastInAv = false;
                try { _edgeSlideOutDelayCtsAv?.Cancel(); } catch { }
                _edgeSlideOutPendingAv = false;
            }
            try { HideWindow(); } catch { }
            // 隐藏后再复位：窗口位置回到用户放置位、内容恢复完全可见、进度归零
            //（必须仍在"动画进行中"标志下执行，否则这几次位置写入会被 PositionChanged 持久化）
            _hideAnimProgressAv = 0;
            try
            {
                if (_window != null && _hideAnimBasePosAv is { } basePos) _window.Position = basePos;
            }
            catch { }
            try { if (_containerBorder != null) _containerBorder.Opacity = 1; } catch { }
        }
        else
        {
            _hiddenByAnimAv = false;
            RestoreInteractionAv();   // 动画结束：按点击穿透设置恢复交互
            ResumeGlassSamplingAv();  // 已滑回用户放置位：放行采样并立刻补采一帧
        }
        _hideAnimActiveAv = false;
    }

    /// <summary>
    /// 取消过渡动画并让窗口立即回到用户放置位的"完全可见"状态（用户开始拖动 / 关闭开关 / Stop 时）。
    /// 幂等。
    /// 【根因修复：拖动按下瞬间瞬移】旧实现无条件 `Position = _hideAnimBasePosAv`。
    ///   而 _hideAnimBasePosAv 只在"开始一次过渡"时记录（用户放置位），此后用户拖动窗口**不会**更新它，
    ///   于是下一次按下会把窗口整块搬回"上一次过渡前的旧位置"（诊断日志：按下后 15ms 内位置跳变、
    ///   窗口宽高不变、光标一动没动）。拖动入口本身已排除动画中（_hideAnimActiveAv 时按下直接 return），
    ///   故"还原基准位"只在动画确实在跑时执行；没动画时只把基准位同步到当前位置（不移动窗口）。
    /// </summary>
    private void CancelHideShowAv()
    {
        bool animating = _hideAnimActiveAv;
        StopHideShowTimerAv();
        _hiddenByAnimAv = false;
        _hideAnimProgressAv = 0;
        try
        {
            if (animating)
            {
                if (_window != null && _hideAnimBasePosAv is { } basePos) _window.Position = basePos;
            }
            else
            {
                if (_window != null) _hideAnimBasePosAv = _window.Position;   // 只更新记录，不移动窗口
            }
        }
        catch { }
        try { if (_containerBorder != null) _containerBorder.Opacity = 1; } catch { }
        _hideAnimActiveAv = false;
        RestoreInteractionAv();
        if (animating) ResumeGlassSamplingAv();   // 过渡被打断回到完全可见：重新放行液态玻璃采样
    }

    private void StopHideShowTimerAv()
    {
        try
        {
            if (_hideAnimTimerAv != null && _hideAnimTimerAv.IsEnabled) _hideAnimTimerAv.Stop();
        }
        catch { }
    }

    // ==================================== 指针移入淡化（参考 ClassIsland MainWindow.UpdateFadeStatus/GetMouseStatusByPos）====================================
    //  淡化规则与 ClassIsland 完全一致：
    //     IsFaded = 启用淡化  &&  (IsPointerIn  ^  IsMouseInFadingReversed)
    //  淡化时整窗 Opacity 降到 0.05（与 ClassIsland 0.05 同）；否则=1（文字/进度条不淡化，背景Alpha仍由用户设置作用于卡片背景刷）
    //
    //  ===== 本次三项修复（与 WPF 端完全对称）=====
    //   ①. 判定延迟 & 不准确：单独 50ms Timer + 连续 3 次(≈150ms)稳定去抖（消除 DWM 合成 ±1px 抖动），比原 500ms 共用 Tick 快 ~3x。
    //   ②. 切换 250ms 过渡动画：AnimateOpacityAv() 用 Avalonia.Animation.Animation (无 XAML 无 FA 主题依赖，FA2/FA3 全兼容)。
    //   ③. force=true 或 主开关关闭：立即取消动画 + Opacity 落最终值（避免"关淡化还在慢慢恢复"反直觉）。
    private void ApplyHoverFade(bool force = false)
    {
        if (_window == null) return;
        try
        {
            bool observed;
            if (!_settings.FloatingScheduleHoverFade)
            {
                observed = false;
            }
            else
            {
                bool inWindow = IsPointerInWindowAv();
                bool reversed = _settings.FloatingScheduleHoverFadeReverse;
                observed = (inWindow ^ reversed);
            }

            bool shouldApply = true;
            bool faded = observed;
            bool masterDisabled = !_settings.FloatingScheduleHoverFade;

            if (!force && !masterDisabled)
            {
                // 去抖稳定计数（与 WPF 完全一致：达到阈值才切换）
                if (observed == _fadeAvLastObserved)
                {
                    _fadeAvStableCount = Math.Min(_fadeAvStableCount + 1, FadeStableThresholdTicksAv + 1);
                }
                else
                {
                    _fadeAvLastObserved = observed;
                    _fadeAvStableCount = 1;
                }
                if (_fadeAvStableCount < FadeStableThresholdTicksAv)
                    shouldApply = false;
            }
            else
            {
                _fadeAvLastObserved = observed;
                _fadeAvStableCount = FadeStableThresholdTicksAv;
            }

            bool targetChanged = (faded != _lastFadedApplied);

            // 无变化 且 非强制 非主开关切换 → 跳过
            if (!force && !masterDisabled && (!shouldApply || !targetChanged))
                return;

            double targetValue = faded ? FadeTargetOpacityFadedAv : FadeTargetOpacityNormalAv;

            // 主开关关 / force → 立即取消动画 + 立刻落到最终值
            if (masterDisabled || force)
            {
                _fadeAvCts?.Cancel();
                _fadeAvCts?.Dispose();
                _fadeAvCts = null;
                _window.Opacity = targetValue;
                _lastFadedApplied = faded;
                return;
            }

            // 正常过渡路径：250ms 过渡动画
            _lastFadedApplied = faded;
            AnimateOpacityAv(_window, targetValue, TimeSpan.FromMilliseconds(FadeTransitionMsAv));
        }
        catch
        {
            // ignore
        }
    }

    // Avalonia Opacity 0.25s 过渡动画：纯代码 Avalonia.Animation (无 Transitions 属性依赖，FA2/FA3 100% 兼容)
    //   —— 每次新的动画发起前先 Cancel 旧（_fadeAvCts），保证"切方向后立刻改终点，不走老路"。
    private void AnimateOpacityAv(Visual target, double toOpacity, TimeSpan duration)
    {
        if (target == null) return;
        try
        {
            // 先取消旧动画：保证新动画起点用当前 Opacity（防止两动画对同一 dp 叠加）
            _fadeAvCts?.Cancel();
            _fadeAvCts?.Dispose();
            _fadeAvCts = new CancellationTokenSource();

            double fromOpacity = target.Opacity;
            if (Math.Abs(fromOpacity - toOpacity) < 1e-6)
            {
                target.Opacity = toOpacity;
                return;
            }

            var animation = new Avalonia.Animation.Animation
            {
                Duration = duration,
                FillMode = FillMode.Forward,
                Easing = new CubicEaseOut(),
                Children =
                {
                    new KeyFrame
                    {
                        KeyTime = TimeSpan.FromMilliseconds(0),
                        Setters = { new Setter { Property = Visual.OpacityProperty, Value = fromOpacity } }
                    },
                    new KeyFrame
                    {
                        KeyTime = duration,
                        Setters = { new Setter { Property = Visual.OpacityProperty, Value = toOpacity } }
                    }
                }
            };

            // Fire & Forget：await 不会阻塞；_fadeAvCts 被 Cancel/Dispose → RunAsync 抛 OCE → catch 吞
            _ = RunOpacityAnimationAsync(animation, target, toOpacity, _fadeAvCts.Token);
        }
        catch
        {
            // 动画系统异常兜底：直接跳到目标值（体验降级但可见性一致）
            try { target.Opacity = toOpacity; } catch { /* ignore */ }
        }
    }

    private static async Task RunOpacityAnimationAsync(
        Avalonia.Animation.Animation anim,
        Visual target,
        double finalOpacity,
        CancellationToken ct)
    {
        try
        {
            await anim.RunAsync(target, ct);
            // 动画结束后把最终值直接写进本地属性，避免下一帧"动画值 < 本地值"优先级差异导致回跳
            if (!ct.IsCancellationRequested)
                target.Opacity = finalOpacity;
        }
        catch (OperationCanceledException)
        {
            // 方向切换/关闭淡化：正常取消，不做任何事（新动画会从当前 Opacity 接上）
        }
        catch
        {
            try { target.Opacity = finalOpacity; } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// 参考 ClassIsland MainWindowLine.GetMouseStatusByPos：屏幕坐标下判断系统鼠标指针是否在悬浮窗渲染矩形内（考虑容器实际尺寸、DPI）。
    /// 由于悬浮窗本身可能处于点击穿透、收不到 PointerEntered/Exited 事件，因此只能每 Tick 拉取一次全局光标位置。
    /// </summary>
    private bool IsPointerInWindowAv()
    {
        try
        {
            if (_window == null || !_window.IsVisible) return false;
            if (_containerBorder == null) return false;
#if WINDOWS
            if (OperatingSystem.IsWindows() && _window != null)
            {
                if (!GetCursorPos(out var pt)) return false;
                // 用容器边框本身在屏幕上的矩形做判断（比 Window.ClientRect 更精确，Avalonia 装饰/阴影可能在外层）
                if (!_containerBorder.IsEffectivelyVisible) return false;
                var topLeft = _containerBorder.PointToScreen(new Point(0, 0));
                var bottomRight = _containerBorder.PointToScreen(
                    new Point(_containerBorder.Bounds.Width, _containerBorder.Bounds.Height));
                return (topLeft.X <= pt.X && pt.X < bottomRight.X &&
                        topLeft.Y <= pt.Y && pt.Y < bottomRight.Y);
            }
#endif
            // 非 Windows（不使用 MouseDevice 兜底：因 FA2/FA3 双版本 + Avalonia 11 多 TFM Mouse API 差异过大编译不稳定）
            //  ClassIsland 运行平台 = Windows，此处返回 false 等价于"指针永远在窗外"，淡化反向开关在窗外才会生效，行为可接受。
            return false;
        }
        catch
        {
            return false;
        }
    }

#if WINDOWS
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }
#endif

    private void StartOrStopTimer()
    {
        // 【修复：规则集不再满足后未恢复显示】仅以主开关决定定时器是否运行。
        //  若再叠加 _window.IsVisible==true，则 HideWindow 后定时器被 Stop，UpdateProgress→ApplyShouldHideAv
        //  不再轮询，隐藏在条件解除后永远无法重显。现在窗口隐藏期间定时器保持运行，周期性重评隐藏/显示。
        var shouldRun = _settings.EnableFloatingSchedule;
        if (shouldRun)
        {
            if (_timer == null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(500)
                };
                _timer.Tick += (_, _) => UpdateProgress();
            }
            if (!_timer.IsEnabled) _timer.Start();

            // ========== 指针淡化高频轮询：50ms 独立 Timer，解决原 500ms 进度刷新共用导致的延迟 ==========
            if (_hoverFadeTimer == null)
            {
                _hoverFadeTimer = new DispatcherTimer(DispatcherPriority.Normal)
                {
                    Interval = TimeSpan.FromMilliseconds(50)
                };
                _hoverFadeTimer.Tick += (_, _) =>
                {
                    ApplyHoverFade();
                    UpdateEdgeHoverAv();   // 【贴边隐藏】复用 50ms 轮询：光标进入可见条滑回 / 离开滑回隐藏
                    // 【动画打断】动画进行中（或独立进程刚下发过可见性变化的窗口期内）以 50ms 频率重评隐藏规则：
                    //   规则集中途变动会被立即察觉并触发改向，否则 500ms Tick 远慢于 250ms 过渡动画，
                    //   只能等动画播完再放下一个。
                    // 【跟随主界面同步起播】"跟随主界面隐藏规则"下也走 50ms 重评：500ms 轮询会让悬浮窗
                    //   比主界面晚最多半秒才开始隐藏（叠加动画时长即肉眼可见的"滞后"）。
                    if (_hideAnimActiveAv ||
                        _settings.FloatingScheduleHideMode == FloatingScheduleHideMode.FollowHost ||
                        (IndependentRequested &&
                         Environment.TickCount64 - _lastVisibleChangeTicksAv < HideAnimInterruptWindowMsAv))
                    {
                        ApplyShouldHideAv();
                    }
                    // 【修复：贴边隐藏位随尺寸自愈（关键）】50ms 常驻兜底重算隐藏位。
                    //   为什么不能只靠 LayoutUpdated / Resized：实测"下课(高393)→上课(矮362)"变矮时，
                    //   尺寸监听在"平台窗口真正改变尺寸"之前就拿到了旧尺寸（早退出、未重算），此后不再触发，
                    //   隐藏位永久停在 −387 → 窗口底边 −25 → 整块移出屏幕（可见条也消失）。
                    //   这里每 50ms 比对一次尺寸，尺寸真的变了就必定在下一拍纠正（未贴边时零开销早退）。
                    RefreshEdgeGeometryOnResizeAv();
                };
            }
            if (!_hoverFadeTimer.IsEnabled) _hoverFadeTimer.Start();
        }
        else
        {
            if (_timer != null && _timer.IsEnabled) _timer.Stop();
            if (_hoverFadeTimer != null && _hoverFadeTimer.IsEnabled) _hoverFadeTimer.Stop();
        }
    }

    // ===================== 强调色 =====================
    private static Color GetAccentColor()
    {
        try
        {
            var app = Application.Current;
            if (app != null)
            {
                var variant = app.ActualThemeVariant ?? ThemeVariant.Light;
                // 优先从 Styles 中查找资源
                if (app.Styles.TryGetResource("SystemAccentColor", variant, out var r1) && r1 is Color c1) return c1;
                if (app.Styles.TryGetResource("AccentFillColorDefaultBrush", variant, out var r2) && r2 is ISolidColorBrush scb1) return scb1.Color;
                if (app.TryFindResource("SystemAccentColor", out var r3) && r3 is Color c2) return c2;
                if (app.TryFindResource("AccentFillColorDefaultBrush", out var r4) && r4 is ISolidColorBrush scb2) return scb2.Color;
            }
        }
        catch { }
        return Color.Parse("#0078D4");
    }

    private static ISolidColorBrush GetAccentBrush() => new SolidColorBrush(GetAccentColor());

    // 【修复：进度条有时总是满的】统一自绘：Grid(高度/占位/裁剪) → 底层背景 Border(Stretch) + 顶层前景 Border(Left, Width 手动写)。
    //  每 Tick 显式写入前景.Width = host.ActualWidth * ratio，100% 可控，不依赖 ProgressBar 自带模板。
    private static (Grid host, Border indicator) CreateSelfDrawnProgressBar(Color accentColor, double height, Thickness margin)
    {
        var accentBrush = new SolidColorBrush(accentColor);
        var bgBrush = new SolidColorBrush(Color.FromArgb(0x40, accentColor.R, accentColor.G, accentColor.B));

        var host = new Grid
        {
            Height = height,
            Margin = margin,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ClipToBounds = true
        };
        // 【★ 修复：进度条比例改为 Grid Star 列宽驱动（不依赖 host 布局时序/手动 Width）】
        //  之前 indicator.Width = host.Bounds.Width * ratio：RefreshSchedule 重建后 host 未布局
        //  （Bounds.Width=0）→ 进度条 Width 从 0 假重置，待 LayoutUpdated 才写回正确比例；
        //  时间跳变/5s 硬刷新频繁重建时，用户感知"跳变后比例显示错误 / 流速不对（忽快忽慢/倒退）"。
        //  现改为两列比例：Column0 = 进度比例（indicator Stretch 自动占该列全宽），Column1 = 剩余空白。
        //  比例由 Grid 布局自动分配 → 重建后布局瞬间即正确，无假重置、无延迟、无依赖时序。
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) });
        var bg = new Border
        {
            Background = bgBrush,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetColumnSpan(bg, 2);   // 背景铺满整个进度条区域
        var indicator = new Border
        {
            Background = accentBrush,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Stretch,   // 占满 Column0（比例列）
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetColumn(indicator, 0);
        host.Children.Add(bg);
        host.Children.Add(indicator);
        return (host, indicator);
    }

    private void ApplyProgressRatioAv(Layoutable? host, Border? indicator, double ratio)
    {
        // 【★ 修复：进度条比例改为 Grid Star 列宽驱动】
        //  host 是 CreateSelfDrawnProgressBar 创建的 Grid（含 2 列：Column0=进度比例 / Column1=剩余）。
        //  直接设置两列 Star 宽度 → Grid 布局自动按比例分配 indicator 宽度，
        //  不依赖 host.Bounds.Width 是否就绪、无需 LayoutUpdated 延迟写回：
        //  - RefreshSchedule 重建后布局瞬间即正确（消除"重建后 Width=0 假重置/比例显示错误"）
        //  - 时间跳变/5s 硬刷新频繁重建时进度条连续正确（消除"流速不对/忽快忽慢/倒退"）
        if (host is not Grid hostGrid || hostGrid.ColumnDefinitions.Count < 2) return;
        ratio = double.IsNaN(ratio) ? 0.0 : Math.Clamp(ratio, 0.0, 1.0);
        // 只在"比例真的变了"时唤醒渲染保温：进度每 500ms 写入，值不变就没有画面变化，不应打扰渲染睡眠。
        var oldWidth = hostGrid.ColumnDefinitions[0].Width;
        bool changed = oldWidth.GridUnitType != GridUnitType.Star || Math.Abs(oldWidth.Value - ratio) > 0.0005;
        hostGrid.ColumnDefinitions[0].Width = new GridLength(ratio, GridUnitType.Star);
        hostGrid.ColumnDefinitions[1].Width = new GridLength(Math.Max(0.0, 1.0 - ratio), GridUnitType.Star);
        if (changed) PingRenderKeepAliveAv();
    }

    // ===================== 课表行休息分隔线（3px）辅助 =====================
    /// <summary>分隔线画刷：深色主题白色、浅色主题黑色（随主题深浅自适应）。</summary>
    private static IBrush GetBreakSeparatorBrushAv()
    {
        try
        {
            var app = Application.Current;
            bool dark = app?.ActualThemeVariant == ThemeVariant.Dark;
            return dark ? Brushes.White : Brushes.Black;
        }
        catch { return Brushes.Black; }
    }

    /// <summary>首次创建分隔线时订阅 ActualThemeVariantChanged，动态更新已建线颜色（幂等，重复调用只订阅一次）。</summary>
    private void EnsureBreakSeparatorThemeSubAv()
    {
        if (_breakSeparatorThemeHandlerAv != null) return;
        var app = Application.Current;
        if (app == null) return;
        _breakSeparatorThemeHandlerAv = (_, _) => UpdateBreakSeparatorColorsAv();
        app.ActualThemeVariantChanged += _breakSeparatorThemeHandlerAv;
    }

    /// <summary>退订主题事件并清空线控件登记（无分隔线 / Stop 时调用，防泄漏）。</summary>
    private void UnsubscribeBreakSeparatorThemeAv()
    {
        if (_breakSeparatorThemeHandlerAv == null) return;
        try
        {
            var appAv = Application.Current;
            if (appAv != null)
                appAv.ActualThemeVariantChanged -= _breakSeparatorThemeHandlerAv;
        }
        catch { }
        _breakSeparatorThemeHandlerAv = null;
    }

    /// <summary>主题深浅切换时把当前所有分隔线的颜色刷新一遍（白色↔黑色）。</summary>
    private void UpdateBreakSeparatorColorsAv()
    {
        try
        {
            if (_breakSeparatorLinesAv.Count == 0) return;
            var brush = GetBreakSeparatorBrushAv();
            foreach (var line in _breakSeparatorLinesAv)
            {
                try { line.Background = brush; } catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    // ===================== 课表 UI 构建 =====================
    private void RefreshSchedule()
    {
        // 【独立进程模式】模式开启（即使子进程未连接）也要构建模型：未连接时经 PublishModelAv 缓存供 Init 补发；
        //  模式关闭且无进程内窗口 → 无事可做
        if (_window == null && !IndependentRequested) return;
        bool hasContainerAv = _window != null && _containerBorder != null;
        // 画刷 → 0xAARRGGBB（渲染模型只携带已解析颜色，子进程零主题依赖）
        static uint ArgbOfAv(IBrush b) =>
            b is ISolidColorBrush sb ? FloatScheduleRenderer.ToArgb(sb.Color) : 0x00000000;

        // 【修复：初始化时处于课间无法显示时间表】冷启动 sentinel 识别（必须在顶部重置 -1 之前捕获）
        //   _lastRefreshStateCode == -1 表示"从未成功构建过 UI"（冷启动 / Stop→Start 首次重建），
        //   此时若处于 Breaking 时段：跳过 ENTER 250ms 淡入动画直接落地 Opacity=1/Y=0，防止 250ms 内
        //   课间行 Opacity 被先置 0 → 用户启动时感知为「课间行消失 / 时间表卡住不更新」；
        //   同时动画时钟 FillMode.Forward 如未正确走完，元素永久保持透明造成 bug 现象。
        bool isColdStartAv = _lastRefreshStateCode == -1;

        var accentColor = _settings.FloatingScheduleAccentColorEnabled
            ? FloatScheduleRenderer.FromArgb(_settings.FloatingScheduleAccentColor)
            : GetAccentColor();
        var accentBrush = new SolidColorBrush(accentColor);
        // 主题四档：强制浅/深用固定配色组；跟随 CI/系统用宿主实时主题（跟随系统由 OnSystemThemeChanged 重解析）
        bool forceLight = _settings.FloatingScheduleThemeMode == FloatingScheduleThemeMode.Light;
        bool forceDark = _settings.FloatingScheduleThemeMode == FloatingScheduleThemeMode.Dark;
        // 字号：课程名=fontSize；其余按相对差值：表头-2、时间-1、老师-3
        var fontSize = (int)Math.Round(Math.Clamp(_settings.FloatingScheduleFontScale, 8, 32));
        // 背景不透明度：0~1 → SolidColorBrush Alpha (0=全透明, 255=不透明)
        var bgOpacity = Math.Clamp(_settings.FloatingScheduleOpacity, 0.0, 1.0);
        _currentClassRows.Clear();
        _currentOnClassIndex = -1;
        _currentProgressIndicator = null;
        _currentProgressHost = null;
        _currentBreakProgressIndicator = null;
        _currentBreakProgressHost = null;
        _currentBreakLayoutItem = null;
        _breakSeparatorLinesAv.Clear();   // 【课表行休息分隔线】本次重建的线控件重新登记（旧线随 _containerBorder.Child 替换出树）
        // 进度刷新缓存重置：保证 UpdateProgress 在本帧"按本次 RefreshSchedule 构建结果"作为基线比较
        _lastRefreshStateCode = -1;
        _lastRefreshBreakStartTicks = -1;
        _lastRefreshBreakEndTicks = -1;

        try
        {
            // 主题基色（强制浅/深用固定配色组，否则取宿主实时主题）
            Color cardBase, textBase, subBase, sepBase;
            if (forceLight) { cardBase = Color.FromRgb(0xFF, 0xFF, 0xFF); textBase = Color.FromRgb(0x1E, 0x1E, 0x1E); subBase = Color.FromRgb(0x5A, 0x5A, 0x5A); sepBase = Color.FromRgb(0xD8, 0xD8, 0xD8); }
            else if (forceDark) { cardBase = Color.FromRgb(0x2D, 0x2D, 0x30); textBase = Color.FromRgb(0xFF, 0xFF, 0xFF); subBase = Color.FromRgb(0xD3, 0xD3, 0xD3); sepBase = Color.FromRgb(0x55, 0x55, 0x55); }
            else
            {
                cardBase = (ThemeHelper.GetCardBackgroundBrush() as ISolidColorBrush)?.Color ?? Color.FromRgb(0x2D, 0x2D, 0x30);
                textBase = (ThemeHelper.GetTextBrush() as ISolidColorBrush)?.Color ?? Colors.White;
                subBase = (ThemeHelper.GetSubTextBrush() as ISolidColorBrush)?.Color ?? Color.FromRgb(0xD3, 0xD3, 0xD3);
                sepBase = (ThemeHelper.GetSeparatorBrush() as ISolidColorBrush)?.Color ?? Color.FromRgb(0x55, 0x55, 0x55);
            }
            // 表格底色覆盖
            if (_settings.FloatingScheduleTableColorEnabled)
                cardBase = FloatScheduleRenderer.FromArgb(_settings.FloatingScheduleTableColor);
            IBrush bg = new SolidColorBrush(Color.FromArgb((byte)Math.Round(bgOpacity * 255), cardBase.R, cardBase.G, cardBase.B));
            // 分隔线颜色覆盖（A 通道即不透明度，直接采用）
            IBrush sep = _settings.FloatingScheduleSeparatorColorEnabled
                ? new SolidColorBrush(FloatScheduleRenderer.FromArgb(_settings.FloatingScheduleSeparatorColor))
                : new SolidColorBrush(sepBase);
            // 字体颜色覆盖（主文字用所选色；次级 = 同色降透明度派生）
            IBrush textFg, subFg;
            if (_settings.FloatingScheduleTextColorEnabled)
            {
                var tc = FloatScheduleRenderer.FromArgb(_settings.FloatingScheduleTextColor);
                textFg = new SolidColorBrush(tc);
                subFg = new SolidColorBrush(Color.FromArgb((byte)Math.Round(tc.A * 0.80), tc.R, tc.G, tc.B));
            }
            else { textFg = new SolidColorBrush(textBase); subFg = new SolidColorBrush(subBase); }
            // ---------- 当前课高亮：强调色 × 40% 透明度（严格按需求：强调色的 40% Alpha ≈ 0x66/0xFF）----------
            // 不再使用之前硬编码的"浅蓝/浅紫"：任何主题下都是用户系统强调色 × 0.40，避免与应用强调色脱节。
            const double highlightAlphaRatio = 0.40;
            byte highlightAlpha = (byte)Math.Clamp((int)Math.Round(highlightAlphaRatio * 255), 0, 255);
            var highlightBg = new SolidColorBrush(Color.FromArgb(highlightAlpha, accentColor.R, accentColor.G, accentColor.B));

            if (hasContainerAv)
            {
                _containerBorder!.Background = bg;
                _containerBorder.BorderBrush = sep;
                // 圆角/四边距实时应用（高级外观）
                _containerBorder.CornerRadius = new CornerRadius(Math.Clamp(_settings.FloatingScheduleCornerRadius, 0, 10));
                _containerBorder.Padding = new Thickness(_settings.FloatingScheduleMarginLeft, _settings.FloatingScheduleMarginTop, _settings.FloatingScheduleMarginRight, _settings.FloatingScheduleMarginBottom);
            }

            // ---- 获取课表（今日 / 明日，按"显示明天课表"四档模式判定；参考 ClassIsland 课程表组件）----
            //  【修复：调试时间调整不立刻刷新时间表 - Date 锚点】
            //  原来用 DateTime.Today（本地系统日期，不会随 DebugTimeOffsetSeconds 跨天变化），
            //  改为 GetClassIslandNow().Date（走宿主 ExactTimeService，包含 DebugTimeOffsetSeconds + TimeOffsetSeconds 偏移），
            //  这样"调试把日期调到另一天（跨86400秒）"时 ClassPlan 能立刻抓目标日期课表，而不是停留在系统日期课。
            DateTime todayBase = GetClassIslandNow().Date;
            var todayStateRaw = ReflectProp(_lessonsService, "CurrentState");
            TimeState todayState = todayStateRaw != null ? (TimeState)todayStateRaw : TimeState.None;
            object? currentPlan = ReflectProp(_lessonsService, "CurrentClassPlan");
            object? todayPlanByDate = InvokeGeneric(_lessonsService, "GetClassPlanByDate", todayBase);

            // 与 ClassIsland 一致的"放学后"判定：当前时间状态为放学后，或当天课表未加载
            bool isAfterSchoolForTomorrow = todayState == TimeState.AfterSchool || currentPlan == null;
            bool showTomorrow;
            switch (_settings.FloatingScheduleTomorrowShowMode)
            {
                case FloatingScheduleTomorrowShowMode.Always:
                    showTomorrow = true;
                    break;
                case FloatingScheduleTomorrowShowMode.AfterSchool:
                    showTomorrow = isAfterSchoolForTomorrow;
                    break;
                case FloatingScheduleTomorrowShowMode.OnEmpty:
                    showTomorrow = !PlanHasDisplayableRowsAv(currentPlan ?? todayPlanByDate);
                    break;
                default:
                    showTomorrow = false;
                    break;
            }
            _showingTomorrowAv = showTomorrow;

            object? classPlan;
            if (showTomorrow)
            {
                // 明天课表必须按日期独立取，不能复用 CurrentClassPlan（那是今天的课表）
                classPlan = InvokeGeneric(_lessonsService, "GetClassPlanByDate", todayBase.AddDays(1));
            }
            else
            {
                classPlan = currentPlan;
                if (classPlan == null)
                {
                    classPlan = InvokeGeneric(_lessonsService, "GetCurrentClassPlan");
                    if (classPlan == null)
                    {
                        classPlan = todayPlanByDate;
                        if (classPlan == null)
                        {
                            classPlan = InvokeGeneric(_lessonsService, "GetClassPlan", todayBase);
                        }
                    }
                }
            }

            Dictionary<Guid, Subject> subjectsMap = ReflectBuildSubjectsMap(ReflectProp(_profileService, "Profile") is { } p
                ? ReflectProp(p, "Subjects")
                : ReflectProp(_profileService, "Subjects"));

            bool hasClasses = false;
            if (classPlan != null)
            {
                var validRaw = ReflectGetValidTimeLayoutItems(classPlan);
                var validItems = new List<object>();
                // 【★ 连续课间分别走进度】同步收集课间项（TimeType==1），供课间进度条"每个课间分别走"
                // 【课表分隔线·档案组件】同步收集档案分隔线对象（TimeType==2），供分隔线绘制
                _breakItemsAv.Clear();
                _separatorItemsAv.Clear();
                foreach (var x in validRaw)
                {
                    if (x == null) continue;
                    if (ReflectGetTimeType(x) == 0) validItems.Add(x);
                    else if (ReflectGetTimeType(x) == 1) _breakItemsAv.Add(x);
                    else if (ReflectGetTimeType(x) == 2) _separatorItemsAv.Add(x);
                }
                validItems.Sort((a, b) => ReflectGetStartTime(a).CompareTo(ReflectGetStartTime(b)));
                _breakItemsAv.Sort((a, b) => ReflectGetStartTime(a).CompareTo(ReflectGetStartTime(b)));
                _separatorItemsAv.Sort((a, b) => ReflectGetStartTime(a).CompareTo(ReflectGetStartTime(b)));

                var classesList = ReflectGetClasses(classPlan);

                for (int i = 0; i < validItems.Count; i++)
                {
                    var layoutItem = validItems[i];
                    var layoutStart = ReflectGetStartTime(layoutItem);
                    var layoutEnd = ReflectGetEndTime(layoutItem);

                    object? classInfo = null;
                    foreach (var c in classesList)
                    {
                        if (c == null) continue;
                        var curLi = ReflectGetCurLayoutItemOfClass(c);
                        if (curLi == null) continue;
                        if (ReflectGetStartTime(curLi) == layoutStart && ReflectGetEndTime(curLi) == layoutEnd)
                        { classInfo = c; break; }
                    }
                    if (classInfo == null && i < classesList.Count)
                        classInfo = classesList[i];
                    if (classInfo == null || !ReflectGetIsEnabled(classInfo)) continue;

                    Subject? subject = null;
                    var sid = ReflectGetSubjectId(classInfo);
                    if (sid != Guid.Empty && subjectsMap.TryGetValue(sid, out var sbj))
                        subject = sbj;

                    _currentClassRows.Add((classInfo, subject, layoutItem));
                }
                hasClasses = _currentClassRows.Count > 0;
            }

            // ---- 定位当前课程索引 + 当前课间休息位置 ----
            // 【显示明天课表】明天课表不参与"当前课高亮 / 课间插入"定位（those 语义只对当天成立），
            //  故强制关闭 isOnClass / isBreaking → _currentOnClassIndex 保持 -1、breakInsertAfterClassIdx 保持 -1，纯列表展示。
            var now = GetClassIslandNow().TimeOfDay;
            TimeState curState = todayState;
            bool isOnClass = curState == TimeState.OnClass && !showTomorrow;
            bool isBreaking = curState == TimeState.Breaking && !showTomorrow;

            if (isOnClass)
            {
                // 【★ 时间跳变/连续上课 高亮定位】真实时间主选：
                //  - 连续上课 C1→C2：now 一过 C1.End 即定位 C2（比等 SDK 推进更准）
                //  - 时间跳变（改调试偏移/插件 TimeOffsetSeconds）：SDK CurrentTimeLayoutItem 不反映插件时间
                //    → 若只用 SDK 匹配会高亮旧课，进度条按旧课区间+新时间算（继承旧进度/卡 100%）
                //    → 必须用"真实时间 now 落在课表行的 [Start, End) 区间"定位目标课，进度条立即显示目标课新进度。
                _currentOnClassIndex = FindClassIndexByRealTimeAv(now);
                // SDK 匹配兜底：真实时间定位失败（如 SDK 特殊课程/时间异常）时，回退到 SDK CurrentTimeLayoutItem 匹配
                if (_currentOnClassIndex < 0)
                {
                    var curLi = ReflectProp(_lessonsService, "CurrentTimeLayoutItem");
                    if (curLi != null)
                    {
                        var cs = ReflectGetStartTime(curLi);
                        var ce = ReflectGetEndTime(curLi);
                        for (int i = 0; i < _currentClassRows.Count; i++)
                        {
                            if (ReflectGetStartTime(_currentClassRows[i].LayoutItem) == cs &&
                                ReflectGetEndTime(_currentClassRows[i].LayoutItem) == ce)
                            { _currentOnClassIndex = i; break; }
                        }
                    }
                }
            }

            // ---------- 课间休息插入判定（严格按需求：课间休息中才插入；未开始/已结束不处理）----------
            //   判定规则：
            //    1) 必须处于 Breaking 状态；
            //    2) SDK.CurrentTimeLayoutItem.TimeType == 1（是一个课间项目）；
            //    3) 该课间的 StartTime >= 第一节课的 StartTime（未开始时不显示，避免课前假课间）；
            //    4) 该课间的 EndTime   <= 最后一节课的 EndTime（已结束后不显示，避免放学后假课间）；
            //    5) 【修复：连续多课间（B1-B2-B3）不显示后续课间】
            //       旧算法：要求"相邻课程对 classRows[i].End==课间.Start && classRows[i+1].Start==课间.End 同时命中"才能插入。
            //       ——3 个连续课间时，B2/B3 既不等于前一节课 End 又不等于后一节课 Start → 永远找不着插入位置（breakInsertAfterClassIdx=-1）。
            //       新算法（鲁棒兼容任意多连续课间，且对"单课间"场景与原算法完全等价，无破坏性变更）：
            //         a) i_max_end_le_bs  = classRows 中最后一个满足 End <= 当前课间 Start 的索引  (= 前一个上课课)
            //         b) i_min_start_ge_be = classRows 中第一个满足 Start >= 当前课间 End 的索引   (= 后一个上课课)
            //         c) 合法：i_max_end_le_bs >= 0 && i_min_start_ge_be < Count && i_max_end_le_bs < i_min_start_ge_be
            //         d) 插入位置 = i_max_end_le_bs（在上一节课后面插入当前课间行）
            int breakInsertAfterClassIdx = -1;
            object? breakLayoutItem = null;
            TimeSpan breakStart = default;
            TimeSpan breakEnd = default;
            string breakNameText = "课间休息";
            if (isBreaking && _currentClassRows.Count >= 2)
            {
                // 【★ 连续课间分别走进度】首选：真实时间定位当前课间项（连续课间 B1→B2→B3 各自独立区间，
                //  课间行/进度条分别显示每个课间，而非课对空隙总长度）；找不到再回退 SDK CurrentTimeLayoutItem。
                var realBi = FindBreakItemByRealTimeAv(now, out var bsReal, out var beReal);
                var bLi = realBi ?? ReflectProp(_lessonsService, "CurrentTimeLayoutItem");
                if (bLi != null && ReflectGetTimeType(bLi) == 1)
                {
                    // 时间区间：真实时间定位命中用其区间，否则用 SDK item 区间
                    var bs = realBi != null ? bsReal : ReflectGetStartTime(bLi);
                    var be = realBi != null ? beReal : ReflectGetEndTime(bLi);
                    var firstStart = ReflectGetStartTime(_currentClassRows[0].LayoutItem);
                    var lastEnd = ReflectGetEndTime(_currentClassRows[_currentClassRows.Count - 1].LayoutItem);
                    if (bs >= firstStart && be <= lastEnd)
                    {
                        // ---- 新算法（鲁棒兼容连续课间）：按"前后上课课"定位插入位置 ----
                        //  a) 前一节课：最后一个 End <= bs 的上课行
                        int iMaxEndLeBs = -1;
                        for (int k = 0; k < _currentClassRows.Count; k++)
                        {
                            if (ReflectGetEndTime(_currentClassRows[k].LayoutItem) <= bs) iMaxEndLeBs = k;
                            else break;   // classRows 按时间升序，一旦超就不用继续
                        }
                        //  b) 后一节课：第一个 Start >= be 的上课行
                        int iMinStartGeBe = _currentClassRows.Count;
                        for (int k = _currentClassRows.Count - 1; k >= 0; k--)
                        {
                            if (ReflectGetStartTime(_currentClassRows[k].LayoutItem) >= be) iMinStartGeBe = k;
                            else break;   // 反向扫描同样：时间升序，小于 be 就停
                        }
                        //  c) 合法性：前一节课 必须在 后一节课 之前
                        if (iMaxEndLeBs >= 0 && iMinStartGeBe < _currentClassRows.Count &&
                            iMaxEndLeBs < iMinStartGeBe)
                        {
                            //  d) 插入位置 = 在前一节课后面（无论是 1 个课间 中间 还是 N 个连续课间 中间，都正确）
                            breakInsertAfterClassIdx = iMaxEndLeBs;
                            breakLayoutItem = bLi;
                            breakStart = bs;
                            breakEnd = be;
                            breakNameText = ReflectGetBreakNameText(bLi);
                        }
                    }
                    // 【★ 连续课间即时切换（空隙兜底）】真实时间课间项定位失败（如 _breakItemsAv 空/时间异常）
                    //  且 SDK item 超时 → 回退课对空隙定位，保证 SDK 滞后时课间行仍能切到下一段。
                    if (realBi == null && now.TotalSeconds - be.TotalSeconds > EndOverrunToleranceSecAv)
                    {
                        int gapIdx = FindBreakGapIndexByRealTimeAv(now, out var gs, out var ge);
                        if (gapIdx >= 0)
                        {
                            breakInsertAfterClassIdx = gapIdx;
                            breakStart = gs;
                            breakEnd = ge;
                            breakNameText = ReflectGetBreakNameText(bLi);   // 名称沿用 SDK 课间 item（连续课间名称通常一致）
                        }
                        else
                        {
                            // 真实时间已不在任何空隙（SDK 滞后但实际已到上课/放学）→ 不显示课间行
                            breakInsertAfterClassIdx = -1;
                        }
                    }
                }
            }

            // ---- 若无课，显示占位符 ----
            if (!hasClasses)
            {
                // 占位符与"显示明天课表"对齐：今天 / 明天各有独立配置项，留空时回退到各自默认文案
                var placeholderText = showTomorrow
                    ? _settings.FloatingScheduleTomorrowPlaceholderText
                    : _settings.FloatingScheduleTodayPlaceholderText;
                if (string.IsNullOrWhiteSpace(placeholderText))
                    placeholderText = showTomorrow ? "明天没有课程" : "今天没有课程";
                // 【独立进程模式】占位态同样走共享渲染器：构建"占位模型"→ 进程内渲染 / 子进程推送
                var emptyModel = new FloatScheduleRenderModel
                {
                    FontSize = fontSize,
                    FontFamilySource = ResolveFloatingFontFamilySourceAv(),
                    AccentArgb = ArgbOfAv(accentBrush),
                    CardBackgroundArgb = ArgbOfAv(bg),
                    BorderArgb = ArgbOfAv(sep),
                    TextArgb = ArgbOfAv(textFg),
                    SubTextArgb = ArgbOfAv(subFg),
                    HighlightArgb = ArgbOfAv(highlightBg),
                    SeparatorArgb = ArgbOfAv(GetBreakSeparatorBrushAv()),
                    ShowTomorrow = showTomorrow,
                    PlaceholderText = placeholderText,
                };
                PublishModelAv(emptyModel);
                StartOrStopTimer();
                return;
            }

            // ---- 构建 Grid ----
            // 【课表分隔线·档案组件】先算"分隔线插入位置集合"（HashSet 天然去重）：
            //  数据源 = 档案中用户手动插入的分隔线对象（_separatorItemsAv，TimeType==2，StartTime==EndTime 时间点语义），
            //  而不是每个课间都画线。对每个分隔线 s，找 _currentClassRows 中最后一个 End <= s.Start 的索引 i → 在第 i 行之后插一条线；
            //  多条分隔线命中同一 i（如都落在同一节课后）→ 只插一条线。
            //  注意：线作为独立 Grid 行插入，_currentClassRows 索引与 _currentOnClassIndex 均不受影响。
            var sepAfterRowsAv = new HashSet<int>();
            foreach (var s in _separatorItemsAv)
            {
                var sStart = ReflectGetStartTime(s);
                int iMaxEndLeBs = -1;
                for (int k = 0; k < _currentClassRows.Count; k++)
                {
                    if (ReflectGetEndTime(_currentClassRows[k].LayoutItem) <= sStart) iMaxEndLeBs = k;
                    else break;   // classRows 按时间升序，一旦超过就不用继续
                }
                // 只在"两节课之间"插线：i 必须是有效行且不是最后一行
                if (iMaxEndLeBs >= 0 && iMaxEndLeBs < _currentClassRows.Count - 1)
                    sepAfterRowsAv.Add(iMaxEndLeBs);
            }

            // ---- 构建渲染模型（进程内渲染与独立进程渲染共用同一模型 + FloatScheduleRenderer，杜绝双份 UI 代码漂移）----
            var model = new FloatScheduleRenderModel
            {
                FontSize = fontSize,
                FontFamilySource = _settings.FloatingScheduleFontEnabled && !string.IsNullOrWhiteSpace(_settings.FloatingScheduleTextFontFamily)
                    ? _settings.FloatingScheduleTextFontFamily
                    : ResolveFloatingFontFamilySourceAv(),
                AccentArgb = ArgbOfAv(accentBrush),
                CardBackgroundArgb = ArgbOfAv(bg),
                BorderArgb = ArgbOfAv(sep),
                TextArgb = ArgbOfAv(textFg),
                SubTextArgb = ArgbOfAv(subFg),
                HighlightArgb = ArgbOfAv(highlightBg),
                // 课间行整行底色：8% Alpha 淡灰（深色主题白底 / 浅色主题黑底，原 L3700-3702 语义）
                BreakRowBackgroundArgb = (forceLight || (!forceDark && !ThemeHelper.IsDarkTheme())) ? 0x14000000u : 0x14FFFFFFu,
                SeparatorArgb = _settings.FloatingScheduleSeparatorColorEnabled
                    ? _settings.FloatingScheduleSeparatorColor
                    : ArgbOfAv(GetBreakSeparatorBrushAv()),
                ShowTomorrow = showTomorrow,
                CurrentClassIndex = _currentOnClassIndex,
                // ===== 高级外观：布局 / 文本 / 间色 / 分隔线 / FPS（从设置直读终态）=====
                LayoutDirection = (int)_settings.FloatingScheduleLayoutDirection,
                RowSpacingFactor = _settings.FloatingScheduleRowSpacingFactor,
                ColumnSpacingMode = (int)_settings.FloatingScheduleColumnSpacingMode,
                ColumnSpacing = _settings.FloatingScheduleColumnSpacingMode == FloatingScheduleColumnSpacingMode.Custom
                    ? _settings.FloatingScheduleColumnSpacing : 14,
                ZebraStriped = _settings.FloatingScheduleZebraStriped,
                ZebraRowArgb = ThemeHelper.IsDarkTheme() ? 0x1AFFFFFFu : 0x14000000u,
                FontWeightCustom = _settings.FloatingScheduleFontWeightEnabled ? _settings.FloatingScheduleTextFontWeight : 0,
                SeparatorThickness = _settings.FloatingScheduleSeparatorThickness,
                ShowFps = _settings.FloatingScheduleShowFps,
            };
            foreach (var rowAv in _currentClassRows)
            {
                var subject = rowAv.Subject;
                var layoutItem = rowAv.LayoutItem;
                // 教师名：关闭"显示教师"或空 TeacherName 不显示；关闭全名=姓氏+"老师"；开启全名=完整教师名（例：张三）
                string? teacherLine = null;
                var teacherFull = _settings.FloatingScheduleShowTeacher ? subject?.TeacherName : null;
                if (!string.IsNullOrWhiteSpace(teacherFull))
                {
                    if (_settings.FloatingScheduleEnableFullTeacherName)
                    {
                        teacherLine = teacherFull.Trim();
                    }
                    else
                    {
                        // 【新增：外国姓名国家前缀】优先本地 TeacherNameHelper：
                        //   例如 【美国】William Jefferson Clinton → 剥除【美国】→ 取最后单词 Clinton → "Clinton 老师"；
                        //   中文名（含复姓）保持 SDK 语义（张三 → 张 / 欧阳夏雪 → 欧阳）；
                        //   Helper 返回空白时回退 SDK Subject.GetFirstName()，保证与历史行为完全兼容。
                        var surnameFromHelper = TeacherNameHelper.ExtractTeacherShortName(teacherFull);
                        var surname = !string.IsNullOrWhiteSpace(surnameFromHelper)
                            ? surnameFromHelper
                            : subject!.GetFirstName();
                        if (!string.IsNullOrWhiteSpace(surname))
                        {
                            teacherLine = surname + "老师";
                        }
                    }
                }
                var rowStartAv = ReflectGetStartTime(layoutItem);
                var rowEndAv = ReflectGetEndTime(layoutItem);
                // 按学科配色：
                //  FA3（net10，ClassIsland 2.1.1.1+）：直接复用宿主档案 Subject.ColorHex（反射读取，
                //    编译期 NuGet SDK 2.1.1.1 的 ClassIsland.Shared 尚无该属性），插件映射体系已取消；
                //  FA2（net8，旧版 ClassIsland 无原生学科主题色）：沿用插件本地映射（默认色表=官方默认学科色）。
                //  未命中 → 0（渲染器回退全局字体色）
                uint subjectArgb = 0;
                if (_settings.FloatingScheduleSubjectColorEnabled && subject?.Name is { Length: > 0 } sName)
                {
#if NET10_0_OR_GREATER
                    subjectArgb = SubjectColorHelper.GetSubjectColorArgb(subject);
#else
                    if (_settings.FloatingScheduleSubjectColorMap.TryGetValue(sName, out var mappedArgb))
                    {
                        subjectArgb = mappedArgb;
                    }
#endif
                }
                model.Rows.Add(new FloatScheduleRowModel
                {
                    Course = subject?.Name ?? "(未安排)",
                    Teacher = teacherLine,
                    TimeText = $"{FormatHhMm(rowStartAv)} - {FormatHhMm(rowEndAv)}",
                    // 时间区间下传：宿主异常/卡死导致推送中断时，子进程按本地时钟自主定位"当前课"
                    StartSec = rowStartAv.TotalSeconds,
                    EndSec = rowEndAv.TotalSeconds,
                    SubjectColorArgb = subjectArgb,
                });
            }
            if (breakInsertAfterClassIdx >= 0 && breakLayoutItem != null)
            {
                model.Break = new FloatScheduleBreakModel
                {
                    AfterClassIndex = breakInsertAfterClassIdx,
                    Name = breakNameText,
                    TimeText = $"{FormatHhMm(breakStart)} - {FormatHhMm(breakEnd)}",
                    StartSec = breakStart.TotalSeconds,
                    EndSec = breakEnd.TotalSeconds,
                };
            }

            // 【抗宿主异常】下传当天全部课间（含区间与插入位置）：宿主推送中断后，子进程据此
            //  自主判断"现在是否课间、该显示哪个课间行"，从而持续正确呈现，而不只是冻结最后一帧。
            foreach (var breakItemAv in _breakItemsAv)
            {
                var bsAv = ReflectGetStartTime(breakItemAv);
                var beAv = ReflectGetEndTime(breakItemAv);
                if (beAv <= bsAv) continue;   // 非法区间（时间点语义）跳过
                // 插入位置 = 位于该课间之前的最后一节课索引（与课间行插入算法同源）
                int afterIdxAv = -1;
                for (int k = 0; k < _currentClassRows.Count; k++)
                {
                    if (ReflectGetEndTime(_currentClassRows[k].LayoutItem) <= bsAv) afterIdxAv = k;
                    else break;
                }
                model.AllBreaks.Add(new FloatScheduleBreakModel
                {
                    AfterClassIndex = afterIdxAv,
                    Name = ReflectGetBreakNameText(breakItemAv),
                    TimeText = $"{FormatHhMm(bsAv)} - {FormatHhMm(beAv)}",
                    StartSec = bsAv.TotalSeconds,
                    EndSec = beAv.TotalSeconds,
                });
            }
            foreach (var sepIdxAv in sepAfterRowsAv)
                model.SeparatorAfterClassIndex.Add(sepIdxAv);
            // 进度比例 + 冻结锚点（原函数末尾"集中兜底"Apply 块统一进模型；进程内渲染在构建后立即写入真实 ratio，消除假 0% 快照）
            var (classRatioAv, breakRatioAv, anchorAv) = ComputeProgressRatiosAv();
            model.ClassProgressRatio = classRatioAv;
            model.BreakProgressRatio = breakRatioAv;
            model.Anchor = anchorAv;
            _currentBreakLayoutItem = breakLayoutItem;

            PublishModelAv(model);

            // 【课间行 ENTER/EXIT 位移动画已按用户要求删除】仅保留"本帧是否构建了课间行"状态机标记：
            //  UpdateProgress 以此在 Breaking→非Breaking 时触发同步重建（替代旧 EXIT 动画回调重建）。
            _builtBreakRowAv = model.Break != null;
            _wasBreakLastTickAv = _builtBreakRowAv;
            if (!_builtBreakRowAv)
            {
                _currentBreakProgressIndicator = null;
                _currentBreakProgressHost = null;
                _currentBreakLayoutItem = null;
            }
            // ---- 构建完成后记录"本次刷新时的状态快照" ----
            //  下一帧 UpdateProgress 以这里作为基线；这样 Breaking→OnClass 或 OnClass→Breaking 等状态切换能立刻触发重建。
            _lastRefreshStateCode = (int)curState;
            _lastRefreshBreakStartTicks = breakInsertAfterClassIdx >= 0 && breakLayoutItem != null ? breakStart.Ticks : -1;
            _lastRefreshBreakEndTicks   = breakInsertAfterClassIdx >= 0 && breakLayoutItem != null ? breakEnd.Ticks   : -1;
            // 【修复：调试时间不立刻刷新 - Date 兜底快照】记录本次 RefreshSchedule 构建时的调试时间 Date（非系统 DateTime.Today）。
            _lastRefreshDate = GetClassIslandNow().Date;

            StartOrStopTimer();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RefreshSchedule 异常");
            try
            {
                if (hasContainerAv)
                {
                    var isDark = ThemeHelper.IsDarkTheme();
                    var errorPanel = new StackPanel
                    {
                        MinWidth = 200
                    };
                    errorPanel.Children.Add(new TextBlock
                    {
                        Text = "悬浮时间表",
                        FontSize = fontSize,
                        FontWeight = FontWeight.Bold,
                        Foreground = isDark ? Brushes.White : Brushes.Black,
                        Margin = new Thickness(0, 0, 0, 6)
                    });
                    errorPanel.Children.Add(new TextBlock
                    {
                        Text = "加载中...",
                        FontSize = Math.Max(8, fontSize - 2),
                        Foreground = isDark ? Brushes.LightGray : Brushes.DimGray
                    });
                    _containerBorder!.Child = errorPanel;
                    _rootContent = errorPanel;
                }
                else if (IndependentRequested)
                {
                    // 独立进程：推送"加载中..."占位模型（对齐进程内错误面板行为；未连接时缓存供 Init 补发）
                    PublishModelAv(new FloatScheduleRenderModel { PlaceholderText = "悬浮时间表 · 加载中..." });
                }
            }
            catch { /* 极端兜底 */ }
        }
    }

    /// <summary>
    /// 发布渲染模型：进程内有窗口 → 共享 FloatScheduleRenderer 构建控件树并接线进度条引用；
    /// 独立进程模式 → 经管道推送同一模型（子进程用同一渲染器渲染，保证两种模式逐帧一致）。
    /// </summary>
    private void PublishModelAv(FloatScheduleRenderModel model)
    {
        // 离开抓屏材质 → 归还液态玻璃采样期间的排除捕获（对齐 cf78b44 的 RestoreAffinity）；
        // 离开 Win10 桌面层材质 → 释放桌面缓存（4K 桌面 ~33MB，切走后不留常驻）。
        int curMatAv = ResolveMaterialAv();
        if (curMatAv != 3) _glassAv.ReleaseCaptureExclusion();
        if (!FloatScheduleMaterialApplier.NeedsDesktopCapture(curMatAv)) _glassAv.ResetDesktopCache();
        // 独立进程模式优先：进程内窗口对象可能仍存活（Connected 后只 Hide 未销毁），不能再走进程内渲染。
        // 仅在 IndependentRequested（含子进程尚未连上的启动阶段）时缓存模型，连上后由 Init 补发；
        // 子进程失败回退进程内时 IndependentRequested 为 false，仍走下方进程内渲染。
        if (IndependentRequested)
        {
            _hostProcess?.SendModel(model);
            _logger.LogDebug("独立进程模式：已缓存/推送渲染模型 rows={Rows} current={Cur} placeholder={Ph}",
                model.Rows.Count, model.CurrentClassIndex, model.PlaceholderText != null);
            return;
        }
        if (_window != null && _containerBorder != null)
        {
            _lastModelAv = model;   // 供液态玻璃背景采样完成后重新套材质
            FloatScheduleRenderer.ApplyCardStyle(_containerBorder, model);
            var (root, refs) = FloatScheduleRenderer.Build(model);
            int matAv = ResolveMaterialAv();
            if (IsCapturedBackdropMatAv(matAv)) StartGlassTimerAv();   // 液态玻璃 / Win10 桌面层：确保背景采样定时器在跑
            // 高级外观：按材质装配卡片背景层（云母/亚克力/液态玻璃/古卷/自定义图片；实验材质未开实验性功能时回退半透明）
            FloatScheduleMaterialApplier.Apply(
                _containerBorder,
                matAv,
                _settings.FloatingScheduleMaterialIntensity,
                _settings.FloatingScheduleCornerRadius,
                model.CardBackgroundArgb,
                _settings.FloatingScheduleCustomBackgroundPath,
                root,
                // Issue #14：Win10 云母/亚克力不请求系统材质背板（会让壁纸消失），改走抓桌面层 +
                //   现有画刷链路（BuildMica/BuildAcrylic + BlurEffect）→ 这里必须传 osBackdrop:false。
                //   Win11 及液态玻璃保持原样。
                osBackdrop: FloatScheduleMaterialApplier.SupportsSystemBackdrop(matAv)
                            && !FloatScheduleMaterialApplier.NeedsDesktopCapture(matAv),
                // 内容内边距内移（材质层需铺满整卡，避免非半透明材质出现空心边框）
                contentPadding: new Thickness(_settings.FloatingScheduleMarginLeft, _settings.FloatingScheduleMarginTop, _settings.FloatingScheduleMarginRight, _settings.FloatingScheduleMarginBottom),
                backdropLayer: GlassBackdropLayerAv(), backdropIsRefracted: _glassAv.HasContent && matAv == 3);
            // 材质切换 → 窗口透明级别联动（云母需 Mica、亚克力需 AcrylicBlur）
            ApplyWindowTransparencyAv();
            // 装饰边框（液态玻璃/古卷下强制关）
            FloatScheduleMaterialApplier.ApplyBorder(_containerBorder,
                _settings.FloatingScheduleBorderEnabled && matAv != 3 && matAv != 4,
                (int)_settings.FloatingScheduleBorderPreset,
                _settings.FloatingScheduleBorderColorEnabled,
                _settings.FloatingScheduleBorderColor);
            _rootContent = root;
            _currentFpsTextAv = refs.FpsText;
            _currentProgressHost = refs.ClassProgressHost;
            _currentProgressIndicator = refs.ClassProgressIndicator;
            _currentBreakProgressHost = refs.BreakProgressHost;
            _currentBreakProgressIndicator = refs.BreakProgressIndicator;
            // 构建后立即写入真实 ratio（原"集中兜底"块语义：消除新 UI 假 0% 快照）
            FloatScheduleRenderer.ApplyProgressRatio(refs.ClassProgressHost, refs.ClassProgressIndicator, model.ClassProgressRatio);
            FloatScheduleRenderer.ApplyProgressRatio(refs.BreakProgressHost, refs.BreakProgressIndicator, model.BreakProgressRatio);
            // 分隔线主题订阅（进程内主题切换动态更新；独立进程模式由主题变化重发模型覆盖）
            _breakSeparatorLinesAv.Clear();
            _breakSeparatorLinesAv.AddRange(refs.SeparatorLines);
            if (_breakSeparatorLinesAv.Count > 0) EnsureBreakSeparatorThemeSubAv();
            else UnsubscribeBreakSeparatorThemeAv();
            PingRenderKeepAliveAv();   // 内容已重建/更新：唤醒渲染保温
        }
        // 进程内渲染同时把模型写入 HostProcessService 缓存：独立模式刚开启（子进程未连接）时 Init 也能拿到最新数据
        _hostProcess?.CacheModel(model);
    }

    /// <summary>
    /// 计算"当前课/课间进度比例"与冻结锚点（原 RefreshSchedule 末尾"集中兜底"块提取，进程内与独立进程共用）。
    /// 每次重取最新状态（与旧块一致，避免 Post 排队期间状态变化造成旧快照）。
    /// </summary>
    private (double classRatio, double breakRatio, FloatScheduleAnchor? anchor) ComputeProgressRatiosAv()
    {
        double classRatio = 0.0, breakRatio = 0.0;
        var anchor = new FloatScheduleAnchor { SentUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        try
        {
            var svc = _lessonsService;
            if (svc == null) return (0.0, 0.0, anchor);
            var sRaw = ReflectProp(svc, "CurrentState");
            TimeState s = sRaw != null ? (TimeState)sRaw : TimeState.None;
            bool onC = s == TimeState.OnClass;
            bool brk = s == TimeState.Breaking;
            var nn = GetClassIslandNow().TimeOfDay;
            anchor.NowSecOfDay = nn.TotalSeconds;
            // 【显示明天课表】明天课表不存在"当前课 / 当前课间"（那些语义只对当天成立）：
            //  进度比例恒为 0，锚点也不得声称"正在上课/课间"——否则独立进程在宿主推送停更后会据此刻度
            //  把今天的进度"续走"到明天课表上（表现为明天课表也走进度条）。
            if (_showingTomorrowAv) return (0.0, 0.0, anchor);
            anchor.OnClass = onC;
            anchor.Breaking = brk;
            if (brk)
            {
                var biB = FindBreakItemByRealTimeAv(nn, out var gsB, out var geB);
                if (biB != null)
                {
                    anchor.BreakStartSec = gsB.TotalSeconds;
                    anchor.BreakEndSec = geB.TotalSeconds;
                    double tb = (geB - gsB).TotalSeconds;
                    if (tb > 0) breakRatio = Math.Clamp((nn - gsB).TotalSeconds / tb, 0.0, 1.0);
                }
            }
            if (onC && _currentOnClassIndex >= 0 && _currentOnClassIndex < _currentClassRows.Count)
            {
                var rowLi = _currentClassRows[_currentOnClassIndex].LayoutItem;
                var st = ReflectGetStartTime(rowLi);
                var ed = ReflectGetEndTime(rowLi);
                anchor.ClassStartSec = st.TotalSeconds;
                anchor.ClassEndSec = ed.TotalSeconds;
                double t = (ed - st).TotalSeconds;
                if (t > 0) classRatio = Math.Clamp((nn - st).TotalSeconds / t, 0.0, 1.0);
            }
        }
        catch { /* 绝对兜底：与旧集中兜底块一致，异常不影响主流程 */ }
        return (classRatio, breakRatio, anchor);
    }

    /// <summary>
    /// 解析宿主悬浮窗实际生效的字体族名（供独立进程渲染对齐字形）。
    /// 嵌入资源字体（avares://）无法跨进程解析 → 返回 null，由子进程窗口层兜底
    /// "HarmonyOS Sans SC, Microsoft YaHei UI"。
    /// </summary>
    private static string? ResolveFloatingFontFamilySourceAv()
    {
        try
        {
            var app = Application.Current;
            if (app == null) return null;
            var variant = app.ActualThemeVariant ?? ThemeVariant.Light;
            if (app.TryGetResource("ContentControlThemeFontFamily", variant, out var r) && r is FontFamily ff)
            {
                var src = ff.Name;
                if (string.IsNullOrWhiteSpace(src)) return null;
                if (src.Contains("avares", StringComparison.OrdinalIgnoreCase)) return null;
                if (string.Equals(src, "Default", StringComparison.OrdinalIgnoreCase)) return null;
                return src;
            }
        }
        catch { /* ignore */ }
        return null;
    }

    /// <summary>有效材质：未开启实验性功能时，古卷(4)/自定义图片(5) 回退半透明(0)；
    /// 液态玻璃(3) 已转正，不再受实验性开关限制。
    /// 非 Windows 系统无 DWM 系统材质合成（云母/亚克力），一律回退半透明(0)。</summary>
    private int ResolveMaterialAv()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var m = (int)_settings.FloatingScheduleMaterial;
        if (!_settings.EnableExperimentalFeatures && (m == 4 || m == 5)) return 0;
        return m;
    }

    /// <summary>该材质是否依赖抓屏背景（液态玻璃折射 或 Win10 桌面层近似）——两者共用采样定时器与背景层。</summary>
    private bool IsCapturedBackdropMatAv(int material)
        => material == 3 || FloatScheduleMaterialApplier.NeedsDesktopCapture(material);

    // ===== 液态玻璃"真折射"（路线 B）=====
    // 透明窗口拿不到 DWM 合成的桌面像素 → 抓"窗口当前所占区域" → 共享折射核心（SDF 折射 + 色散 + 镜面高光）
    // → 位图作卡片背景。刷新按设置里的采样率（Hz，默认 30），且仅 材质=液态玻璃 且窗口可见时抓。
    // 【关键】刷新路径**只换背景画笔，绝不重建内容树**——早先每次刷新都 PublishModelAv 重套材质，
    //   等于每 tick 推倒重建整棵可视树，正是"整表看起来只有 2fps"的根因。
    readonly FloatScheduleGlassBackdrop _glassAv = new();
    int _glassWorkerBusyAv;
    long _glassWorkerStartTickAv;       // 当前抓帧工作的起始节拍（看门狗用）
    int _glassCacheRetryPendingAv;      // 采样参数缓存为空时，避免重复向 UI 线程讨要
    bool _glassContentPublishedAv;      // 上次发布模型时是否已有折射内容（翻转时需重建材质）
    // 【采样闸门】窗口隐藏 / 隐藏·显示过渡动画期间一律不采样、不提交。
    //   过渡动画会把窗口整体滑到屏幕顶端之外，此时抓到的帧越界部分为纯黑（且过不了全黑判定），
    //   提交上去就是用户报的"规则隐藏再恢复后采样异常"。恢复显示并在最终位置稳定后才重新放行。
    volatile bool _glassSampleAllowedAv = true;
    FloatScheduleHighResTicker? _glassTickerAv;
    FloatScheduleRenderModel? _lastModelAv;

    void StartGlassTimerAv()
    {
        if (_glassTickerAv != null) return;
        // 高精度节拍器替代 DispatcherTimer：后者 Windows 后端粒度约 15.6ms，240Hz 会被硬卡到 60Hz 上下。
        // 采样仍在 UI 线程发起、抓帧折射仍在后台线程（见 RefreshGlassBackdropAvAsync）。
        _glassTickerAv = new FloatScheduleHighResTicker(
            () => EffectiveGlassRateAv(),     // 液态玻璃 120Hz；Win10 桌面层独立限流（见该方法）
            () => SampleGlassBackdropAv());   // 【后台线程直接采样】拖动时 UI 线程被拖动循环占满，
                                              // 若采样还要先 Post 回 UI 排队，背景就会明显滞后于窗口位置。
        _ = RefreshGlassBackdropAvAsync();    // 先把采样参数（句柄/尺寸/DPI）填进缓存
    }

    // 采样率 → 定时器间隔（Hz 1~240）—— 调度由 FloatScheduleHighResTicker 负责，此处不再需要

    // ===== 【拖动位移帧 ↔ 渲染帧同步】把"窗口位置 + 玻璃背景"的提交挂到 Avalonia 的渲染帧上 =====
    //   背景抖动根因：位置由 Win32 SetWindowPos 即时提交、背景由 Avalonia 渲染管线提交 —— 两者提交时刻毫无关系，
    //   而 Avalonia 的渲染节拍（11.x 固定 60fps / 12.x 跟随刷新率的自由运行定时器）与显示器合成帧相位自由，
    //   于是它们会落在不同的 DWM 合成帧（背景相对卡片 ±1 帧抖动）。
    //   做法（见 FloatScheduleRenderFrameSync）：用 TopLevel.RequestAnimationFrame 的渲染帧钩子
    //   （UI 线程、每个渲染帧的渲染之前同步回调）在**同一个渲染帧**内按固定顺序提交：
    //     ① 内容（采样换图）—— 必须排在渲染之前写入，才会被本帧渲染采纳；
    //     ② 窗口位置 —— 用 Background 优先级排到"本帧渲染提交之后"再落（见 OnGlassVSyncFrameAv 的排序说明）。
    //   这样位置不会抢在内容之前一个 vblank 生效，两者落在同一合成帧 → 抵消那 1 帧的位移/背景错位。
    //   代价：不阻塞任何线程、无后台线程；相对"立即提交"最多晚一帧（与内容同步）。
    FloatScheduleRenderFrameSync? _glassVSyncPacerAv;
    bool _glassCommitPendingAv;   // 拖动期间"已采样完成、尚未换图"的背景：并入同一渲染帧一起提交（与位移同帧）
    long _glassFrameSyncSessionAv;   // 拖动会话号：作废上一次拖动遗留的异步"位置提交"任务

    bool IsGlassVSyncActiveAv() => _glassVSyncPacerAv is { IsRunning: true };

    /// <summary>
    /// 【采样率分流】液态玻璃保持 120Hz（真折射，跟手优先）；
    /// Win10 桌面层是 1.5s TTL 的静态底图，每帧只做"内存裁切 + 整卡 BlurEffect 重算"（4K 很重），
    /// 故独立限流：静止 6Hz、拖动 30Hz（底图不变，裁切偏移只跟窗口位置有关，无需 120Hz）。
    /// </summary>
    double EffectiveGlassRateAv()
    {
        if (!FloatScheduleMaterialApplier.NeedsDesktopCapture(ResolveMaterialAv()))
            return Math.Max(_settings.FloatingScheduleGlassSampleRateHz, 120.0);   // 液态玻璃
        return IsGlassVSyncActiveAv() ? 30.0 : 6.0;                                // Win10 桌面层
    }

    void StartGlassVSyncAv()
    {
        try
        {
            if (!_settings.FloatingScheduleGlassVSync) return;   // 用户关闭 → 保持"立即提交"的旧路径
            if (!IsCapturedBackdropMatAv(ResolveMaterialAv())) return;   // 非抓屏材质：背景不随拖动重绘，无不同步问题
            if (_window == null) return;
            if (_glassVSyncPacerAv is { IsRunning: true }) return;
            _glassVSyncPacerAv = new FloatScheduleRenderFrameSync(_window, OnGlassVSyncFrameAv);
            _glassVSyncPacerAv.Start();
        }
        catch (Exception ex) { _logger.LogDebug(ex, "启动渲染帧同步失败（忽略，回退立即提交）"); }
    }

    void StopGlassVSyncAv()
    {
        var pacer = _glassVSyncPacerAv;
        _glassVSyncPacerAv = null;
        try { pacer?.Stop(); } catch { }
    }

    // 【渲染帧·UI 线程·渲染之前】本帧的**帧内排序**（消除 1 帧错位的关键）：
    //   ① 内容（采样换图）：必须排在本帧渲染之前写入 → 才会被本帧渲染采纳并提交给合成器；
    //   ② 窗口位置：用 Background 优先级（低于渲染的 Render 优先级）排到"本帧渲染提交之后"再落。
    //   为什么这么排：位置不经渲染管线、提交即刻进合成器；若把它和内容一起排在本帧渲染之前，
    //   它会抢在内容之前的一个 vblank 生效（位置早一帧 → 背景滞后一帧，即用户看到的 1f 延迟）。
    //   排到渲染之后，位置与内容就落在**同一个** vblank，那 1 帧错位被抵消。
    //   注意：指针停住时仍可能有采样换图在等提交 → 不能只看位置，否则拖动中停手会让背景不再刷新。
    void OnGlassVSyncFrameAv()
    {
        if (!_dragActiveAv || _window == null) return;
        bool hasPos = _dragPendingValidAv;
        bool hasCommit = _glassCommitPendingAv;
        if (!hasPos && !hasCommit) return;

        // ① 内容：渲染前写入（采样换图）
        if (hasCommit)
        {
            _glassCommitPendingAv = false;
            _glassAv.Commit();
        }

        // ② 位置：排到本帧渲染提交之后（Background < Render）；用会话号作废上一次拖动的遗留任务
        if (hasPos)
        {
            _dragPendingValidAv = false;
            long session = _glassFrameSyncSessionAv;
            var target = _dragPendingPosAv;
            Dispatcher.UIThread.Post(() => ApplyDragWindowPosAv(session, target), DispatcherPriority.Background);
        }
    }

    // 实际落窗口位置：Background 优先级 → 在本帧渲染提交之后执行，与①的内容同帧上屏。
    //   拖动会话已翻篇（新一次拖动已开始）则丢弃，避免旧任务把窗口拽回旧位置。
    void ApplyDragWindowPosAv(long session, PixelPoint target)
    {
        if (session != _glassFrameSyncSessionAv || _window == null) return;
        try
        {
            // 【果冻效果】位置真正提交的这一帧才写形变：与窗口位移同帧上屏，避免指针事件与位置提交不同步导致抽搐。
            //   形变中位置 = 锚点 + 中心补偿，不能直接写目标位（否则窗口会"长大而右下漂移"）。
            if (_jellySizingAv) ApplyJellyFrameAv(target);
            else _window.Position = target;
        }
        catch { }
    }

    // 应用一帧拖动（**渲染帧同步关闭时的直接提交路径**）：位置 → 采样换图。
    void ApplyDragFrameAv(PixelPoint target)
    {
        if (_window == null) return;
        // 【果冻效果】同上：形变与位置在同一提交点落地
        if (_jellySizingAv) ApplyJellyFrameAv(target);
        else _window.Position = target;
        if (_glassCommitPendingAv)
        {
            _glassCommitPendingAv = false;
            _glassAv.Commit();      // 采样已完成的新背景：并入本渲染帧（与窗口位置同帧 → 不抖）
        }
    }

    // ===== 【修复：拖动鼠标按下瞬间 1 帧闪烁】按需渲染帧保温 =====
    // 现象与结论：给悬浮窗加"逐帧窗口位置采样"插桩后，按下时的 1 帧闪烁稳定复现不了；撤掉插桩又复现。
    //   两者唯一的结构差异是插桩用链式 RequestAnimationFrame 让渲染循环在窗口可见期间持续出帧
    //   （窗口平时是按需渲染、帧间空闲）。由此判定：按下时把 SizeToContent 从 Auto 切成 Manual 会提交一次
    //   窗口尺寸/布局变更，空闲态的这次提交与内容重绘落在不同合成帧（DWM 先按新窗口框呈现旧内容一帧）。
    // 做法：**按需**保温——任何"可能改变画面/位置"的动作（按下、拖动、内容重建、进度变化、玻璃换图、
    //   过渡/贴边/淡化动画）都 Ping 一次，把渲染帧链续到 now + 200ms；连续 200ms 无动作则由内嵌回调
    //   自行停止（渲染循环回到空闲睡眠）。这样按下瞬间渲染循环是热的（布局+重绘+呈现同帧），
    //   静止时则完全不产生额外帧。
    // 注意：必须用"链式 RequestAnimationFrame 续帧"而不是 Timer 定时刷新，否则睡眠期间仍会唤醒渲染。
    const int RenderKeepAliveQuietMs = 200;

    FloatScheduleRenderFrameSync? _renderKeepAliveAv;
    long _renderKeepAliveUntilAv;

    /// <summary>标记"画面或位置可能变化"，把按需渲染帧保温续到 now + 200ms（幂等）。</summary>
    void PingRenderKeepAliveAv()
    {
        _renderKeepAliveUntilAv = Environment.TickCount64 + RenderKeepAliveQuietMs;
        if (_window == null) return;
        if (_renderKeepAliveAv is { IsRunning: true }) return;
        _renderKeepAliveAv = new FloatScheduleRenderFrameSync(_window, OnRenderKeepAliveFrameAv);
        _renderKeepAliveAv.Start();
    }

    // 渲染帧回调：静默期满即停（停后不再请求下一帧 → 渲染循环回到空闲）。
    void OnRenderKeepAliveFrameAv()
    {
        if (Environment.TickCount64 < _renderKeepAliveUntilAv) return;
        StopRenderKeepAliveAv();
    }

    void StopRenderKeepAliveAv()
    {
        var p = _renderKeepAliveAv;
        _renderKeepAliveAv = null;
        try { p?.Stop(); } catch { }
    }

    // 卡片背景层：每次 Apply 返回新的 Border（底层位图/画笔由 _glassAv 复用），无内容时 null 走近似边缘光。
    // 液态玻璃（折射）与 Win10 云母/亚克力（桌面层）都从这里取背景——交给 Apply 的 backdropLayer 画刷链路。
    Border? GlassBackdropLayerAv()
        => IsCapturedBackdropMatAv(ResolveMaterialAv()) ? _glassAv.TakeLayer(_settings.FloatingScheduleCornerRadius) : null;

    Task RefreshGlassBackdropAvAsync()
    {
        if (_window == null || _containerBorder == null) return Task.CompletedTask;
        if (!IsCapturedBackdropMatAv(ResolveMaterialAv()) || !_window.IsVisible) return Task.CompletedTask;
        if (!_glassSampleAllowedAv) return Task.CompletedTask;   // 隐藏 / 过渡动画中：不采样
        IntPtr hwnd;
        try { hwnd = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero; } catch { return Task.CompletedTask; }
        if (hwnd == IntPtr.Zero) return Task.CompletedTask;
        var size = _containerBorder.Bounds.Size;
        if (size.Width < 4 || size.Height < 4) return Task.CompletedTask;
        double sc = _window.RenderScaling <= 0 ? 1.0 : _window.RenderScaling;
        // 【缓存采样参数】尺寸/句柄/DPI 只能在 UI 线程读；采样线程直接用缓存值，
        // 这样拖动时就算 UI 线程被拖动循环占满，采样也不会跟着停摆。
        _glassHwndAv = hwnd;
        _glassPxWAv = (int)Math.Round(size.Width * sc);
        _glassPxHAv = (int)Math.Round(size.Height * sc);
        _glassCornerPxAv = _settings.FloatingScheduleCornerRadius * sc;
        _glassPreventCaptureAv = _settings.FloatingSchedulePreventCapture;
        SampleGlassBackdropAv();   // 尺寸/材质刚变化时立即采一帧，不必等下一个节拍
        return Task.CompletedTask;
    }

    // 采样参数缓存（UI 线程写、采样线程读）
    IntPtr _glassHwndAv;
    int _glassPxWAv, _glassPxHAv;
    double _glassCornerPxAv;
    bool _glassPreventCaptureAv;

    /// <summary>
    /// 【任意线程】抓帧 + 折射（纯计算，不碰 UI 对象）；完成后把"换图"投递回 UI 线程。
    /// 关键：本方法由高精度节拍器在**后台线程**直接调用，不经过 UI 线程调度 ——
    /// 拖动窗口时 UI 线程被拖动循环占满，若采样还要先 Post 回 UI 排队，
    /// 抓到的画面就会一直落后于窗口实际位置（静止时 UI 空闲所以看不出问题）。
    /// </summary>
    void SampleGlassBackdropAv()
    {
        if (!_glassSampleAllowedAv) return;                                  // 隐藏 / 过渡动画中：不采样
        if (Interlocked.Exchange(ref _glassWorkerBusyAv, 1) == 1)
        {
            // 【看门狗】BitBlt / SetWindowDisplayAffinity 在窗口隐藏-显示、远程会话重配捕获时可能长时间不返回，
            //   busy 一旦卡在 1，节拍器还会继续喊拍但每拍都被跳过 → 背景永久冻结在旧画面上（错位 / 黑块且不恢复）。
            //   超过 3 秒仍未完成即强制复位，让后续节拍继续采样。
            if (Environment.TickCount64 - Interlocked.Read(ref _glassWorkerStartTickAv) < 3000) return;
            Interlocked.Exchange(ref _glassWorkerBusyAv, 0);
            _logger.LogDebug("液态玻璃采样工作线程超过 3s 未返回，已强制复位采样状态");
        }
        Interlocked.Exchange(ref _glassWorkerStartTickAv, Environment.TickCount64);
        // 【派发到线程池，不占节拍器线程】BitBlt / DwmFlush 偶发会卡几百毫秒，
        // 若在节拍器线程里同步做，节拍会被单个卡帧吃掉（表现为"偶尔出现约 1s 的位置延迟"）。
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try { SampleGlassBackdropCoreAv(); }
            catch (Exception ex) { _logger.LogDebug(ex, "液态玻璃背景采样异常（已忽略，回退近似边缘光）"); }
            finally { Interlocked.Exchange(ref _glassWorkerBusyAv, 0); }
        }, null);
    }

    void SampleGlassBackdropCoreAv()
    {
        if (!_glassSampleAllowedAv) return;   // 派发到线程池期间刚好进入了隐藏 / 过渡动画：直接放弃本帧
        IntPtr hwnd = _glassHwndAv;
        int w = _glassPxWAv, h = _glassPxHAv;
        if (hwnd == IntPtr.Zero || w < 4 || h < 4)
        {
            // 初始化时窗口可能还没可见 / 还没布局 → 缓存没填。让 UI 线程回头补一次，
            // 否则节拍器会一直空转，必须等用户拖一下触发重建才变成"满血液态玻璃"。
            if (Interlocked.Exchange(ref _glassCacheRetryPendingAv, 1) == 0)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    Interlocked.Exchange(ref _glassCacheRetryPendingAv, 0);
                    _ = RefreshGlassBackdropAvAsync();
                });
            }
            return;
        }
        _glassAv.PreventCapture = _glassPreventCaptureAv;
        bool captured = FloatScheduleMaterialApplier.NeedsDesktopCapture(ResolveMaterialAv())
            ? _glassAv.CaptureDesktop(hwnd, w, h)                 // Win10 桌面层：壁纸 + 图标，不排除自身
            : _glassAv.CaptureAndRefract(hwnd, w, h, _glassCornerPxAv);  // 液态玻璃：整屏折射
        if (!captured)
        {
            // 【必须自愈】抓帧会被拒（采样尺寸与窗口矩形不一致 / 抓帧区域越界 / 黑帧）——
            //   旧实现只在 Commit 里才发现"缓存尺寸 ≠ 实际尺寸"并顺手刷新参数；现在抓帧阶段就拒帧，
            //   若这里不回头重新同步参数，缓存尺寸一旦与窗口实际尺寸不符就会**永久**抓不到帧：
            //   表现为隐藏恢复后背景冻结在旧画面上（内容对不上、被拉伸、带黑块），且再也不会自行恢复。
            RequestGlassParamResyncAv();
            return;
        }
        Dispatcher.UIThread.Post(CommitGlassBackdropAv, DispatcherPriority.Render);
    }

    long _glassParamResyncTickAv;   // 上次因抓帧被拒而回头同步采样参数的节拍（限频，避免与节拍器互相空转）
    long _glassRejectLogTickAv;     // 上次记录"持续抓帧失败"诊断日志的节拍

    /// <summary>【任意线程】请 UI 线程重新读一次采样参数（句柄 / 尺寸 / DPI / 圆角）并立刻补采一帧。</summary>
    void RequestGlassParamResyncAv()
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _glassParamResyncTickAv);
        if (now - last < 300) return;   // 限频：持续拒帧时最多 300ms 一次
        Interlocked.Exchange(ref _glassParamResyncTickAv, now);
        // 抓帧持续失败时留下原因，便于排查"恢复显示后丢折射"这类只在特定时序出现的问题。
        if (now - Interlocked.Read(ref _glassRejectLogTickAv) > 10000)
        {
            Interlocked.Exchange(ref _glassRejectLogTickAv, now);
            _logger.LogInformation("液态玻璃背景采样连续失败，原因：{Reason}", _glassAv.LastRejectReason ?? "未知");
        }
        if (Interlocked.Exchange(ref _glassCacheRetryPendingAv, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _glassCacheRetryPendingAv, 0);
            _ = RefreshGlassBackdropAvAsync();
        });
    }

    /// <summary>【UI 线程】只做换图：原位更新位图并就地换背景，绝不 PublishModelAv（那会重建整棵可视树）。</summary>
    void CommitGlassBackdropAv()
    {
        try
        {
            // 【采样闸门】隐藏 / 过渡动画期间抓到的帧一律作废：窗口正在屏幕外滑行，抓到的画面与最终位置无关。
            //   保留上一帧（位置正确）的折射内容，等恢复显示稳定后重新采样覆盖。
            if (!_glassSampleAllowedAv) return;
            // 【尺寸校验】位图是按采样时的物理尺寸生成的，承载 Border 又是 Stretch.Fill：
            // 若卡片当前尺寸与之不一致（初始化布局未完成、拖动中尺寸变化），背景就会被硬拉伸 ——
            // 典型表现就是"首次拖动出现极大的纵向拉伸"。不一致就丢弃本帧并刷新采样参数。
            var liveSize = _containerBorder?.Bounds.Size ?? default;
            if (liveSize.Width >= 4 && liveSize.Height >= 4)
            {
                double liveSc = _window == null || _window.RenderScaling <= 0 ? 1.0 : _window.RenderScaling;
                int liveW = (int)Math.Round(liveSize.Width * liveSc), liveH = (int)Math.Round(liveSize.Height * liveSc);
                if (liveW != _glassPxWAv || liveH != _glassPxHAv)
                {
                    _ = RefreshGlassBackdropAvAsync();
                    return;
                }
            }
            // 【直接换图，不再排队等渲染帧】采样已在后台线程完成，本回调又是以 Render 优先级投递的
            // （会在当前渲染帧之前执行）→ 本帧就会被采纳。再丢给 pacer 排队只会平白多等一整帧
            // （16.7~33ms），用户实测到的 50~70ms 滞后里就有这一份。
            _glassAv.Commit(); PingRenderKeepAliveAv();
            // 内容"有/无"发生翻转时必须重建一次模型：初始化时材质是按"还没有折射内容"套的
            // （近似路径：tint + 描边环 + sheen，看起来不是满血液态玻璃），只有重建后
            // backdropIsRefracted 才会变 true。以前要等用户拖动触发一次重建才"加载满血"。
            bool needApply = _glassAv.NeedsApply;
            if (_glassAv.HasContent != _glassContentPublishedAv)
            {
                _glassContentPublishedAv = _glassAv.HasContent;
                needApply = true;
            }
            if (needApply && _lastModelAv != null)
            {
                _glassAv.ClearNeedsApply();
                PublishModelAv(_lastModelAv);
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "液态玻璃背景提交异常（已忽略）"); }
    }

    /// <summary>
    /// 高级外观：按当前材质联动窗口透明级别 + 应用材质背板。
    /// 云母(1) / 亚克力(2) 按三级优先级：
    ///   ① 【对齐 ClassIsland】CompositionMaterial.Avalonia（宿主主界面同一套材质，Win11 自行打开
    ///      DWMWA_USE_HOSTBACKDROPBRUSH 并注入合成笔刷，着色/噪声在 Avalonia 层）——窗口保持纯 Transparent；
    ///   ② 系统原生背板（<see cref="FloatScheduleNativeBackdrop"/>）：Win11 DWM 系统背板 / Win10 窗口级亚克力；
    ///   ③ Avalonia 自带透明级别（仅系统 API 完全不可用时兜底）。
    /// 液态玻璃(3) 刻意保持纯 Transparent —— Apple 取向是"透镜折射而非模糊"，背景保持清晰；
    /// 其余材质同样纯 Transparent（保证卡片圆角外真透明、无系统模糊）。
    /// </summary>
    private void ApplyWindowTransparencyAv()
    {
        try
        {
            if (_window == null) return;
            // 云母/亚克力的深浅变体跟随窗口有效主题：先对齐主题再设材质，
            // 否则强制深色/浅色的悬浮窗会套上错误变体的背板，表现为整块发灰（深色卡片尤为明显）。
            bool dark = ResolveFloatingDarkThemeAv();
            var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            if (_window.RequestedThemeVariant != theme) _window.RequestedThemeVariant = theme;
            int m = ResolveMaterialAv();
            // 系统材质背板（云母 / 亚克力）：云母在无云母的系统上由 ResolveOsMaterial 降级为亚克力。
            bool sysBackdrop = FloatScheduleMaterialApplier.SupportsSystemBackdrop(m);
            // 合成背板几何使用物理像素：按窗口缩放把 DIP 圆角换算后写入（须早于首帧渲染读取）。
            if (sysBackdrop)
                ApplyWin32BackdropCornerRadiusAv(
                    Math.Clamp(_settings.FloatingScheduleCornerRadius, 0, 10) * Math.Max(0.1, _window.RenderScaling));
            // 圆角设置变了但窗口是旧半径创建的（例如先在半透明下调圆角、再切到云母/亚克力）→ 需要重建窗口，
            // 让合成背板按新半径重新裁剪；否则切换材质时仍会露出方形底色。
            if (sysBackdrop && _windowBackdropCornerRadiusAv >= 0 &&
                Math.Abs(_windowBackdropCornerRadiusAv - Math.Clamp(_settings.FloatingScheduleCornerRadius, 0, 10)) > 0.01)
                ScheduleBackdropCornerRebuildAv();
            // 1=云母 2=亚克力 0=纯透明；Win10 无云母 → 云母解析为 2（系统亚克力）
            int mode = FloatScheduleMaterialApplier.ResolveOsMaterial(m);
            // 扩展样式随材质联动：DWM 系统背板要求移除 WS_EX_LAYERED（分层窗口不绘制系统背板）。
            ApplyExStylesAv();
            var hwnd = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            // 【幂等】重绘很频繁（进度刷新 / 周期数据推送），但 DWM 背板与窗口着色 API 每次调用都会让系统重新合成，
            //   表现为固定周期闪烁。这里把"影响背板的全部输入"做成签名，未变化就直接跳过。
            // Issue #14：Win10 云母/亚克力不申请任何系统材质背板——保持纯透明，背景由卡片层
            //   backdropLayer 画刷链路（抓桌面层 + BuildMica/BuildAcrylic + BlurEffect）绘制。
            //   若这里落到 Avalonia 的 Mica/AcrylicBlur 透明级别，DWM 会把桌面区域当背板画布、壁纸整块消失。
            bool desktopCapture = FloatScheduleMaterialApplier.NeedsDesktopCapture(m);
            bool materialPath = !desktopCapture && sysBackdrop && FloatScheduleMaterialApplier.PrefersNativeCompositionMaterial(mode)
                && (FloatScheduleMaterialApplier.MaterialAttached || FloatScheduleMaterialApplier.StartupMaterialPending);
            var signature = (hwnd, mode, dark, materialPath, desktopCapture,
                materialPath ? 0u : ResolveMaterialTintArgbAv(),
                Math.Round(_settings.FloatingScheduleMaterialIntensity, 3),
                Math.Round(Math.Clamp(_settings.FloatingScheduleCornerRadius, 0, 10), 3),
                _settings.FloatingScheduleClickThrough, _settings.FloatingSchedulePreventCapture,
                (int)_settings.FloatingScheduleWindowLayer);
            if (_backdropSignatureAv == signature) return;
            _backdropSignatureAv = signature;
            if (desktopCapture)
            {
                // 清掉上一次可能残留的系统背板（例如从 Win11 云母切过来 / 运行中改了材质）。
                FloatScheduleNativeBackdrop.Apply(hwnd, 0, dark, 0, 0, 0);
                if (_lastTransparencyModeAv == 0) return;
                _lastTransparencyModeAv = 0;
                _window.TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None };
                _logger.LogInformation("材质走桌面层捕获（Win10 无系统云母/亚克力背板），背景由画刷链路绘制，不请求系统材质（Issue #14）");
                return;
            }
            // 【对齐 ClassIsland】云母/亚克力优先复用宿主同款 CompositionMaterial.Avalonia：
            //   该库在 Win11 自行打开 DWMWA_USE_HOSTBACKDROPBRUSH 并注入 Windows.UI.Composition 合成笔刷，
            //   因此这里不能再叠 DWM 系统背板 / 窗口级亚克力（会变成两层模糊发灰），窗口保持纯 Transparent。
            if (materialPath)
            {
                FloatScheduleNativeBackdrop.Apply(hwnd, 0, dark, 0, 0, 0);   // 清掉上一次可能残留的系统背板
                if (_lastTransparencyModeAv == 0) return;
                _lastTransparencyModeAv = 0;
                _window.TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None };
                return;
            }
            // 【原生系统材质背板】必须拿到真实 HWND（窗口 Show 之后才有效）。
            int native = FloatScheduleNativeBackdrop.Apply(
                hwnd, mode, dark, ResolveMaterialTintArgbAv(),
                _settings.FloatingScheduleMaterialIntensity,
                Math.Clamp(_settings.FloatingScheduleCornerRadius, 0, 10));
            if (native != 0 || (sysBackdrop && hwnd == IntPtr.Zero && FloatScheduleNativeBackdrop.SupportsThisSystem))
            {
                // 原生背板接管材质（或窗口句柄尚未创建、稍后由 Opened 重放）→ 窗口保持纯透明，
                // 禁止 Avalonia 再画自己的模糊/云母层（两层叠加必然发灰）。
                if (_lastTransparencyModeAv == 0) return;   // 透明级别未变则跳过（该属性会触发平台调用）
                _lastTransparencyModeAv = 0;
                _window.TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None };
                return;
            }
            if (mode == _lastTransparencyModeAv) return;   // 透明级别未变则跳过（该属性会触发平台调用）
            _lastTransparencyModeAv = mode;
            _window.TransparencyLevelHint = mode switch
            {
                // 云母：Avalonia 合成背板（兜底路径，仅系统背板 API 不可用时）
                1 => new[] { WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None },
                2 => new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None },
                _ => new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None },
            };
        }
        catch (Exception ex) { _logger.LogDebug(ex, "ApplyWindowTransparencyAv 异常（忽略）"); }
    }

    /// <summary>材质 tint 基色（0xAARRGGBB）= 主题卡片色 × 用户不透明度（系统材质着色 / 独立进程快照共用）。</summary>
    private uint ResolveMaterialTintArgbAv()
    {
        uint tintArgb = 0xCC2D2D30;
        if (ThemeHelper.GetCardBackgroundBrush() is SolidColorBrush scbTint)
        {
            var tc = scbTint.Color;
            byte ta = (byte)Math.Round(Math.Clamp(_settings.FloatingScheduleOpacity, 0.0, 1.0) * 255);
            tintArgb = ((uint)ta << 24) | ((uint)tc.R << 16) | ((uint)tc.G << 8) | tc.B;
        }
        return tintArgb;
    }

    /// <summary>进程内 FPS 角标：每 500ms 由渲染 tick 计数换算帧率，写入"渲染/无等待"双值。</summary>
    private void UpdateFpsBadgeAv()
    {
        if (!_settings.FloatingScheduleShowFps || _currentFpsTextAv == null) return;
        long nowMs = Environment.TickCount64;
        double elapsed = (nowMs - _fpsLastTickMsAv) / 1000.0;
        if (elapsed <= 0.001) return;
        _fpsRenderAv = _fpsFrameCountAv / elapsed;
        _fpsFrameCountAv = 0;
        _fpsLastTickMsAv = nowMs;
        // 无等待 FPS：优先取渲染器上报帧率，取不到则回退实测值
        double noWait = _fpsRenderAv;
        try
        {
            if (_window != null)
            {
                var g = RenderTimerHelper.GetFps(_window);
                if (g.HasValue && g.Value > 0) noWait = g.Value;
            }
        }
        catch { }
        _fpsNoWaitAv = noWait;
        try
        {
            var text = $"{_fpsRenderAv:F1}/{_fpsNoWaitAv:F1}";
            if (_currentFpsTextAv.Text != text)
            {
                _currentFpsTextAv.Text = text;
                PingRenderKeepAliveAv();   // 角标文字变了（画面变化）
            }
        }
        catch { }
    }

    /// <summary>构建悬浮窗行为设置快照（独立进程模式经 settings 消息推送；枚举以 int 传输避免跨程序集类型依赖）。</summary>
    private FloatScheduleWindowSettings BuildWindowSettingsSnapshotAv()
    {
        // 材质 tint 基色 = 主题卡片色 × 用户不透明度 Alpha（与进程内卡片背景同源，供子进程材质层）
        uint tintArgb = ResolveMaterialTintArgbAv();
        // 边框与材质互斥：液态玻璃(3)/古卷(4) 下强制不显示边框
        var mat = ResolveMaterialAv();
        bool borderOn = _settings.FloatingScheduleBorderEnabled && mat != 3 && mat != 4;
        return new FloatScheduleWindowSettings
        {
            Layer = (int)_settings.FloatingScheduleWindowLayer,
            TopmostRefreshMode = (int)_settings.FloatingScheduleTopmostRefreshMode,
            ClickThrough = _settings.FloatingScheduleClickThrough,
            HoverFade = _settings.FloatingScheduleHoverFade,
            HoverFadeReverse = _settings.FloatingScheduleHoverFadeReverse,
            EdgeHide = _settings.FloatingScheduleEdgeHide,
            EdgeHideDelay = _settings.FloatingScheduleEdgeHideDelay,
            RandomTitle = _settings.FloatingScheduleRandomTitle,
            RandomTitleEnhanced = _settings.FloatingScheduleRandomTitleEnhanced,
            PreventCapture = _settings.FloatingSchedulePreventCapture,
            PositionX = _settings.FloatingSchedulePositionX,
            PositionY = _settings.FloatingSchedulePositionY,
            // 上次退出时的卡片尺寸（DIP）：子进程在"Init 已到、模型未到"的空窗期据此撑出占位块
            SizeWidth = _settings.FloatingScheduleWindowWidth,
            SizeHeight = _settings.FloatingScheduleWindowHeight,
            PositionResetStamp = _settings.FloatingSchedulePositionResetStamp,
            FollowHostLifetime = _settings.FloatingScheduleFollowHostLifetime,
            // 下传子进程 exe 指纹：旧子进程在插件更新后据此识别自己已过期并退出
            ExeStamp = _hostProcess?.ChildExeStamp ?? "",
            // ===== 高级外观：材质 / 边框 / 圆角 / 果冻 / FPS =====
            Material = mat,
            MaterialIntensity = _settings.FloatingScheduleMaterialIntensity,
            CornerRadius = _settings.FloatingScheduleCornerRadius,
            MarginTop = _settings.FloatingScheduleMarginTop,
            MarginBottom = _settings.FloatingScheduleMarginBottom,
            MarginLeft = _settings.FloatingScheduleMarginLeft,
            MarginRight = _settings.FloatingScheduleMarginRight,
            CustomBackgroundPath = _settings.FloatingScheduleCustomBackgroundPath,
            JellyEnabled = _settings.FloatingScheduleJellyEnabled && mat == 3,
            BorderEnabled = borderOn,
            BorderPreset = (int)_settings.FloatingScheduleBorderPreset,
            BorderColorEnabled = _settings.FloatingScheduleBorderColorEnabled,
            BorderColor = _settings.FloatingScheduleBorderColor,
            ShowFps = _settings.FloatingScheduleShowFps,
            GlassSampleRateHz = _settings.FloatingScheduleGlassSampleRateHz,
            GlassVSync = _settings.FloatingScheduleGlassVSync,
            TintArgb = tintArgb,
            DarkTheme = ResolveFloatingDarkThemeAv(),
        };
    }

    /// <summary>
    /// 悬浮窗有效深色主题（与渲染配色同一判定）：强制深/浅优先，否则跟随宿主主题。
    /// 云母背板的 MicaDark/MicaLight 必须按此设置窗口主题，否则材质变体与卡片配色错位。
    /// </summary>
    private bool ResolveFloatingDarkThemeAv()
    {
        if (_settings.FloatingScheduleThemeMode == FloatingScheduleThemeMode.Dark) return true;
        if (_settings.FloatingScheduleThemeMode == FloatingScheduleThemeMode.Light) return false;
        return ThemeHelper.IsDarkTheme();
    }

    /// <summary>
    /// 把卡片圆角写入 Avalonia 的 WinUI 合成背板裁剪半径
    /// （Win32PlatformOptions.WinUICompositionBackdropCornerRadius）。
    /// 云母/亚克力的模糊背板由系统合成器直接绘制在窗口背后，不经过应用的圆角 Border；
    /// 不设置该值时背板按直角窗口裁剪，卡片圆角外侧会露出一块方形底色（即云母/亚克力圆角异常）。
    /// 该值只在窗口渲染目标创建时读取一次，运行中改圆角不会生效 → 见 ScheduleBackdropCornerRebuildAv。
    /// </summary>
    private static void ApplyWin32BackdropCornerRadiusAv(double radius)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return;
            // AvaloniaLocator 标了 [PrivateApi]，编译用参考程序集里没有 Current（直接引用会 CS0117），
            // 但运行时实现程序集里有 → 用反射取平台选项。
            var locatorType = Type.GetType("Avalonia.AvaloniaLocator, Avalonia.Base");
            var current = locatorType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)
                ?.GetValue(null);
            if (current == null) return;
            var getService = current.GetType().GetMethod("GetService", new[] { typeof(Type) });
            if (getService?.Invoke(current, new object[] { typeof(Win32PlatformOptions) }) is Win32PlatformOptions opt)
                opt.WinUICompositionBackdropCornerRadius = (float)Math.Clamp(radius, 0, 100);
        }
        catch { }
    }

    /// <summary>
    /// 圆角变化后按新半径重新创建承载云母/亚克力背板的进程内窗口。
    /// 独立进程由子进程自检半径后以 ExitCodeSelfUpdate 退出，宿主统一用 --corner-radius 新值重启，无需在此处理。
    /// 拖动滑块会连续触发，这里 450ms 防抖，只执行最后一次。
    /// </summary>
    private void ScheduleBackdropCornerRebuildAv()
    {
        _backdropCornerRebuildCtsAv?.Cancel();
        _backdropCornerRebuildCtsAv?.Dispose();
        var cts = new CancellationTokenSource();
        _backdropCornerRebuildCtsAv = cts;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(450, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch { return; }
            if (cts.IsCancellationRequested) return;
            try
            {
                if (!_settings.EnableFloatingSchedule) return;
                int m = ResolveMaterialAv();
                if (!FloatScheduleMaterialApplier.SupportsSystemBackdrop(m)) return;   // 只有云母/亚克力使用系统合成背板
                // 独立进程由子进程自检半径并主动以 ExitCodeSelfUpdate 退出，宿主统一用新半径重启；
                // 这里只处理进程内窗口（重建窗口才能让合成背板按新半径重新裁剪）。
                if (IndependentRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        if (IndependentRequested || _window == null) return;
                        CloseInProcessWindowAv();
                        RestoreInProcessWindowAv();
                    }
                    catch { }
                });
            }
            catch { }
        });
    }

    /// <summary>悬浮窗行为类设置变化 → 独立进程模式下重推设置快照（即时生效，无需重启 ClassIsland）。
    /// 模式开启但子进程未连接时同样缓存快照（SendSettings 内部缓存，Init 时一并补发）。</summary>
    private void PublishIndependentSettingsAv()
    {
        if (_hostProcess == null || !IndependentRequested) return;
        try { _hostProcess.SendSettings(BuildWindowSettingsSnapshotAv()); }
        catch (Exception ex) { _logger.LogDebug(ex, "PublishIndependentSettingsAv 异常（忽略）"); }
    }

    /// <summary>悬浮窗默认放置位置（物理像素），与 PluginSettings 位置字段初始值一致。</summary>
    private static readonly PixelPoint DefaultWindowPositionAv = new(100, 100);

    /// <summary>
    /// 复位窗口位置：把悬浮窗强制放回默认位置 (100, 100)，并清掉贴边停靠状态（否则贴边逻辑
    /// 会按"已停靠"把窗口再次滑回屏幕边缘）。
    /// 两种模式分别处理：进程内窗口直接改 Position；独立进程模式写回设置 + 递增复位计数，
    /// 子进程经 settings 消息热应用（平时只在 Init 时应用一次位置，必须靠计数强制）。
    /// 供设置页"复位窗口"按钮调用；窗口未创建/子进程未连接时仅落盘设置，下次打开生效。
    /// </summary>
    public void ResetWindowPositionToDefault()
    {
        // 1) 落盘设置（X/Y 相同值不触发 INPC 也会被 stamp 推送兜底）；先写位置再递增计数
        _settings.FloatingSchedulePositionX = DefaultWindowPositionAv.X;
        _settings.FloatingSchedulePositionY = DefaultWindowPositionAv.Y;
        _settings.FloatingSchedulePositionResetStamp++;

        // 2) 进程内窗口（非独立模式）：UI 线程直接移动，并退出贴边停靠状态
        var window = _window;
        if (!IndependentRequested && window != null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (_edgeHiddenAv || _edgeAnimatingAv || _edgeDockedAv)
                    {
                        _edgeAnimatingAv = false;
                        _edgeHiddenAv = false;
                        _edgeDockedAv = false;
                        StopEdgeSlideTimerAv();
                        CancelEdgeTimersAv();
                    }
                    window.Position = DefaultWindowPositionAv;
                    PingRenderKeepAliveAv();   // 位置被重置：位置在变
                }
                catch (Exception ex) { _logger.LogDebug(ex, "复位窗口位置（进程内）异常（忽略）"); }
            });
        }
        // 3) 独立进程模式：stamp 变化已随 2) 的 INPC 触发 PublishIndependentSettingsAv 下发；
        //    若 X/Y 原值就是默认值导致无任何 INPC 触发，这里显式补推一次。
        if (IndependentRequested) PublishIndependentSettingsAv();
    }

    /// <summary>取消贴边评估/滑出延迟定时器（复位位置时调用，避免旧计划把窗口再次滑回边缘）。</summary>
    private void CancelEdgeTimersAv()
    {
        try { _edgeEvalCtsAv?.Cancel(); } catch { }
        try { _edgeSlideOutDelayCtsAv?.Cancel(); } catch { }
    }

    /// <summary>
    /// 判断课表是否存在至少一节"可展示"课程（有效时段条目 + 已启用课程），
    /// 供"显示明天课表 → 无展示课程时显示"档位判定当天课表是否为空。
    /// </summary>
    private static bool PlanHasDisplayableRowsAv(object? classPlan)
    {
        if (classPlan == null) return false;
        var validItems = new List<object>();
        foreach (var x in ReflectGetValidTimeLayoutItems(classPlan))
        {
            if (x != null && ReflectGetTimeType(x) == 0) validItems.Add(x);
        }
        if (validItems.Count == 0) return false;

        var classesList = ReflectGetClasses(classPlan);
        for (int i = 0; i < validItems.Count; i++)
        {
            var layoutItem = validItems[i];
            var start = ReflectGetStartTime(layoutItem);
            var end = ReflectGetEndTime(layoutItem);

            object? classInfo = null;
            foreach (var c in classesList)
            {
                if (c == null) continue;
                var curLi = ReflectGetCurLayoutItemOfClass(c);
                if (curLi == null) continue;
                if (ReflectGetStartTime(curLi) == start && ReflectGetEndTime(curLi) == end) { classInfo = c; break; }
            }
            if (classInfo == null && i < classesList.Count) classInfo = classesList[i];
            if (classInfo == null || !ReflectGetIsEnabled(classInfo)) continue;
            return true;
        }
        return false;
    }

    // ===================== 高级外观预览数据（当前加载档案的真实课表） =====================
    /// <summary>
    /// 用宿主当前已加载档案的真实课表填充渲染模型（课程行 / 当前课高亮 / 课间行 / 档案分隔线 / 空表占位），
    /// 判定口径与悬浮窗 RefreshSchedule 完全一致，供「高级外观」右侧预览使用，避免预览显示写死的示例数据。
    /// 返回 false 表示宿主服务尚未就绪（调用方可回退到示例数据）。
    /// </summary>
    public static bool FillPreviewFromProfile(FloatScheduleRenderModel model, PluginSettings settings)
    {
        var host = IAppHost.Host;
        if (host == null) return false;
        var sp = host.Services;

        // LessonsService：优先公开接口，其次具体类型（不同宿主版本的 DI 注册方式不同）
        var tLessons = FindHostServiceType("ClassIsland.Core.Abstractions.Services.ILessonsService")
                    ?? FindHostServiceType("ClassIsland.Services.LessonsService")
                    ?? FindHostServiceType("ClassIsland.Core.Services.LessonsService");
        var lessons = tLessons == null ? null : sp.GetService(tLessons);
        if (lessons == null) return false;

        var tProfile = FindHostServiceType("ClassIsland.Core.Abstractions.Services.IProfileService")
                    ?? FindHostServiceType("ClassIsland.Services.ProfileService")
                    ?? FindHostServiceType("ClassIsland.Core.Services.ProfileService");
        var profile = tProfile == null ? null : sp.GetService(tProfile);

        // 预览时间与悬浮窗同源（含宿主调试时间偏移），保证"当前课"高亮与真实悬浮窗一致。
        var nowDateTime = TimeBaseService.Instance?.GetClassIslandTime() ?? DateTime.Now;
        DateTime todayBase = nowDateTime.Date;

        // ---- 今日 / 明日课表判定（与悬浮窗同一套四档模式）----
        var todayStateRaw = ReflectProp(lessons, "CurrentState");
        TimeState todayState = todayStateRaw != null ? (TimeState)todayStateRaw : TimeState.None;
        object? currentPlan = ReflectProp(lessons, "CurrentClassPlan");
        object? todayPlanByDate = InvokeGeneric(lessons, "GetClassPlanByDate", todayBase);
        bool isAfterSchool = todayState == TimeState.AfterSchool || currentPlan == null;
        bool showTomorrow = settings.FloatingScheduleTomorrowShowMode switch
        {
            FloatingScheduleTomorrowShowMode.Always => true,
            FloatingScheduleTomorrowShowMode.AfterSchool => isAfterSchool,
            FloatingScheduleTomorrowShowMode.OnEmpty => !PlanHasDisplayableRowsAv(currentPlan ?? todayPlanByDate),
            _ => false,
        };
        model.ShowTomorrow = showTomorrow;

        object? classPlan = showTomorrow
            ? InvokeGeneric(lessons, "GetClassPlanByDate", todayBase.AddDays(1))
            : currentPlan
              ?? InvokeGeneric(lessons, "GetCurrentClassPlan")
              ?? todayPlanByDate
              ?? InvokeGeneric(lessons, "GetClassPlan", todayBase);

        var subjectsMap = ReflectBuildSubjectsMap(ReflectProp(profile, "Profile") is { } p
            ? ReflectProp(p, "Subjects")
            : ReflectProp(profile, "Subjects"));

        // ---- 收集有效时段 / 课间 / 分隔线（口径同 RefreshSchedule）----
        var rowItems = new List<(object LayoutItem, Subject? Subject)>();
        var breakItems = new List<object>();
        var separatorItems = new List<object>();
        if (classPlan != null)
        {
            var validItems = new List<object>();
            foreach (var x in ReflectGetValidTimeLayoutItems(classPlan))
            {
                if (x == null) continue;
                switch (ReflectGetTimeType(x))
                {
                    case 0: validItems.Add(x); break;
                    case 1: breakItems.Add(x); break;
                    case 2: separatorItems.Add(x); break;
                }
            }
            validItems.Sort((a, b) => ReflectGetStartTime(a).CompareTo(ReflectGetStartTime(b)));
            breakItems.Sort((a, b) => ReflectGetStartTime(a).CompareTo(ReflectGetStartTime(b)));
            separatorItems.Sort((a, b) => ReflectGetStartTime(a).CompareTo(ReflectGetStartTime(b)));

            var classesList = ReflectGetClasses(classPlan);
            for (int i = 0; i < validItems.Count; i++)
            {
                var layoutItem = validItems[i];
                var layoutStart = ReflectGetStartTime(layoutItem);
                var layoutEnd = ReflectGetEndTime(layoutItem);

                object? classInfo = null;
                foreach (var c in classesList)
                {
                    if (c == null) continue;
                    var curLi = ReflectGetCurLayoutItemOfClass(c);
                    if (curLi == null) continue;
                    if (ReflectGetStartTime(curLi) == layoutStart && ReflectGetEndTime(curLi) == layoutEnd)
                    { classInfo = c; break; }
                }
                if (classInfo == null && i < classesList.Count)
                    classInfo = classesList[i];
                if (classInfo == null || !ReflectGetIsEnabled(classInfo)) continue;

                Subject? subject = null;
                var sid = ReflectGetSubjectId(classInfo);
                if (sid != Guid.Empty && subjectsMap.TryGetValue(sid, out var sbj))
                    subject = sbj;

                rowItems.Add((layoutItem, subject));
            }
        }

        // ---- 无课：与悬浮窗一致显示占位文案 ----
        if (rowItems.Count == 0)
        {
            var placeholderText = showTomorrow
                ? settings.FloatingScheduleTomorrowPlaceholderText
                : settings.FloatingScheduleTodayPlaceholderText;
            if (string.IsNullOrWhiteSpace(placeholderText))
                placeholderText = showTomorrow ? "明天没有课程" : "今天没有课程";
            model.PlaceholderText = placeholderText;
            return true;
        }

        // ---- 课程行（教师名 / 学科色解析与悬浮窗同源）----
        foreach (var (layoutItem, subject) in rowItems)
        {
            string? teacherLine = null;
            var teacherFull = settings.FloatingScheduleShowTeacher ? subject?.TeacherName : null;
            if (!string.IsNullOrWhiteSpace(teacherFull))
            {
                if (settings.FloatingScheduleEnableFullTeacherName)
                {
                    teacherLine = teacherFull.Trim();
                }
                else
                {
                    var surnameFromHelper = TeacherNameHelper.ExtractTeacherShortName(teacherFull);
                    var surname = !string.IsNullOrWhiteSpace(surnameFromHelper)
                        ? surnameFromHelper
                        : subject!.GetFirstName();
                    if (!string.IsNullOrWhiteSpace(surname))
                        teacherLine = surname + "老师";
                }
            }

            uint subjectArgb = 0;
            if (settings.FloatingScheduleSubjectColorEnabled && subject?.Name is { Length: > 0 } sName)
            {
#if NET10_0_OR_GREATER
                subjectArgb = SubjectColorHelper.GetSubjectColorArgb(subject);
#else
                if (settings.FloatingScheduleSubjectColorMap.TryGetValue(sName, out var mappedArgb))
                    subjectArgb = mappedArgb;
#endif
            }

            var start = ReflectGetStartTime(layoutItem);
            var end = ReflectGetEndTime(layoutItem);
            model.Rows.Add(new FloatScheduleRowModel
            {
                Course = subject?.Name ?? "(未安排)",
                Teacher = teacherLine,
                TimeText = $"{FormatHhMm(start)} - {FormatHhMm(end)}",
                StartSec = start.TotalSeconds,
                EndSec = end.TotalSeconds,
                SubjectColorArgb = subjectArgb,
            });
        }

        var now = nowDateTime.TimeOfDay;

        // ---- 当前课高亮：真实时间落在课区间内才高亮（明日课表不高亮）----
        if (!showTomorrow)
        {
            for (int i = 0; i < rowItems.Count; i++)
            {
                var st = ReflectGetStartTime(rowItems[i].LayoutItem);
                var ed = ReflectGetEndTime(rowItems[i].LayoutItem);
                if (now < st || now >= ed) continue;
                model.CurrentClassIndex = i;
                var spanSec = (ed - st).TotalSeconds;
                model.ClassProgressRatio = spanSec > 0 ? Math.Clamp((now - st).TotalSeconds / spanSec, 0, 1) : 0;
                break;
            }
        }

        // ---- 课间行：真实时间命中某个课间项时插入（未在课间则不显示，与悬浮窗一致）----
        if (!showTomorrow)
        {
            foreach (var b in breakItems)
            {
                var bs = ReflectGetStartTime(b);
                var be = ReflectGetEndTime(b);
                if (now < bs || now >= be) continue;
                if (be <= bs) continue;
                // 插入位置 = 位于该课间之前的最后一节课（课前 / 课后课间不插行）
                int afterIdx = -1;
                for (int k = 0; k < rowItems.Count; k++)
                {
                    if (ReflectGetEndTime(rowItems[k].LayoutItem) <= bs) afterIdx = k;
                    else break;
                }
                if (afterIdx < 0 || afterIdx >= rowItems.Count - 1) continue;
                model.Break = new FloatScheduleBreakModel
                {
                    AfterClassIndex = afterIdx,
                    Name = ReflectGetBreakNameText(b),
                    TimeText = $"{FormatHhMm(bs)} - {FormatHhMm(be)}",
                    StartSec = bs.TotalSeconds,
                    EndSec = be.TotalSeconds,
                };
                break;
            }
        }

        // ---- 档案分隔线：在相邻两节课之间插入 ----
        foreach (var s in separatorItems)
        {
            var sStart = ReflectGetStartTime(s);
            int afterIdx = -1;
            for (int k = 0; k < rowItems.Count; k++)
            {
                if (ReflectGetEndTime(rowItems[k].LayoutItem) <= sStart) afterIdx = k;
                else break;
            }
            if (afterIdx >= 0 && afterIdx < rowItems.Count - 1)
                model.SeparatorAfterClassIndex.Add(afterIdx);
        }
        return true;
    }

    // ===================== 进度刷新 =====================
    // 最后一次 RefreshSchedule 时缓存的"状态+当前课间 Start/End"：用于 500ms Tick 检测状态或课间位置变化，
    //  一旦变化立刻 Post RefreshSchedule 重建整表（保证插入行出现/消失与高亮位置切换即时响应）。
    private int _lastRefreshStateCode = -1;
    private long _lastRefreshBreakStartTicks = -1;
    private long _lastRefreshBreakEndTicks = -1;

    private void UpdateProgress()
    {
        // 【防止截图周期重设】每 5s 重设一次 WDA affinity（参考 ClassIsland MainWindow.UpdateWindowFeatures 的
        //  重设保证机制；悬浮窗 ShowActivated=false 收不到 Activated 事件，只能靠周期兜底维持防护）
        _preventCaptureRecheckTickAv = (_preventCaptureRecheckTickAv + 1) % PreventCaptureRecheckIntervalAv;
        if (_preventCaptureRecheckTickAv == 0) ApplyPreventCaptureAv();

        // 【悬浮窗隐藏】每 500ms Tick 重评一次隐藏/显示（基础/高级模式复用宿主设置与规则集、跟随模式查主窗口可见性）
        ApplyShouldHideAv();
        UpdateFpsBadgeAv();
        if (_lessonsService == null) return;
        bool breaking = false;   // 提升到 try 外，供 finally 同步 _wasBreakLastTickAv 快照
        try
        {
            // ---- 指针淡化每帧先判断（悬浮窗可能在点击穿透/或 PointerEntered 不可用，只能每帧拉）----
            ApplyHoverFade();

            // 【修复：调试时间不立刻刷新 - Date 跳变兜底】
            //  每 Tick 先取一次"调试时间完整 DateTime"（包含 DebugTimeOffsetSeconds/TimeOffsetSeconds 偏移）。
            //  - 用途1：dateChanged 检测（跨天调试、NTP 回跳、系统时间改）→ 强制 stateOrBreakChanged=true。
            //  - 用途2：后续所有 .TimeOfDay 比率计算可复用 now，避免每 Tick 调多次 GetClassIslandNow()（减少宿主 ExactTimeService 开销）。
            var now = GetClassIslandNow();

            var curStateRaw = ReflectProp(_lessonsService, "CurrentState");
            TimeState curState = curStateRaw != null ? (TimeState)curStateRaw : TimeState.None;
            bool onClass = curState == TimeState.OnClass;
            breaking = curState == TimeState.Breaking;

            // ====== 需求 1：悬浮窗随时间状态变化而变化（含课间插入行显示/消失）======
            //  比"仅 OnClass 索引校验"更强：当状态在 None/OnClass/Breaking/AfterSchool 之间切换，
            //  或 Breaking 模式下 当前课间 Start/End 与上次刷新时不一致（跨课间），立即整表重建。
            int stateCode = (int)curState;
            long breakStartTicks = -1;
            long breakEndTicks = -1;
            object? bLi = null;
            if (breaking)
            {
                bLi = ReflectProp(_lessonsService, "CurrentTimeLayoutItem");
                if (bLi != null && ReflectGetTimeType(bLi) == 1)
                {
                    breakStartTicks = ReflectGetStartTime(bLi).Ticks;
                    breakEndTicks = ReflectGetEndTime(bLi).Ticks;
                }
            }
            bool stateOrBreakChanged = stateCode != _lastRefreshStateCode ||
                                       breakStartTicks != _lastRefreshBreakStartTicks ||
                                       breakEndTicks != _lastRefreshBreakEndTicks;

            // 【★ 时间跳变 → 进度条立即更新兜底】
            //  若 now 与上次 Tick 差距超过 2s（正常 500ms Tick 差距 ~0.5s），视为时间跳变
            //  （宿主调试偏移 / 系统时间 / NTP 同步导致）。若宿主 Settings.PropertyChanged 事件丢失
            //  （订阅失败 / 宿主版本差异 / 事件被吞）→ OnHostSettingsDebugTimeChanged 未触发 →
            //  进度条只能等 5s 硬刷新才用新时间重建（用户感知"时间跳变进度条不立即更新"）。
            //  修复：跳变时强制 stateOrBreakChanged=true → needRefresh → RefreshSchedule 真实时间定位 + Apply。
            //  去重：最近 1s 内宿主已触发刷新（OnHostSettingsDebugTimeChanged 执行过）→ 跳过，避免重复重建闪 0。
            if (_lastTickNowAv != DateTime.MinValue &&
                Math.Abs((now - _lastTickNowAv).TotalSeconds) > 2.0 &&
                Environment.TickCount64 - _lastHostTimeChangeRefreshTicksAv > 1000)
            {
                stateOrBreakChanged = true;
            }
            _lastTickNowAv = now;

            // 【修复：调试时间不立刻刷新 - Date 跳变兜底强制 Refresh】
            //  场景：用户在调试页调 DebugTimeOffsetSeconds += 86400（跨1天），或系统时间被 NTP 回拨/拨快超过一天。
            //  即使宿主 SettingsService.Settings.PropertyChanged 事件丢失（极端场景），500ms Tick 内检测到 now.Date 与
            //  上次 RefreshSchedule 记录的 _lastRefreshDate 不一致 → 直接把 stateOrBreakChanged 置 true，
            //  这样 needRefresh=true 会触发 RefreshSchedule，ClassPlan 会用新 todayBase 抓取目标日期课表。
            //  注意：_lastRefreshDate==MinValue 代表首次启动（从未 Refresh 成功过），此时不强制（sentinel=-1 已经会强制 Refresh）。
            if (_lastRefreshDate != DateTime.MinValue && now.Date != _lastRefreshDate)
                stateOrBreakChanged = true;

            // 【★ 连续课间即时切换触发源（保留 breaking 分支）】
            //  课间行是动态插入的，连续课间 B1→B2 时 SDK CurrentTimeLayoutItem 滞后 1-2 Tick 仍返回 B1：
            //  真实 now 超过 SDK 课间 item.End + 容忍 → 强制 needRefresh → RefreshSchedule 用真实时间空隙
            //  定位 B2 → 课间行立即切到 B2 + 进度条正确重置。（连续上课无此问题：课程行总在列表里，
            //  高亮切换由 5s 硬刷新兜底，无需 500ms 级即时检测，故不再对 onClass 分支做超时强制。）
            if (!stateOrBreakChanged && breaking && bLi != null)
            {
                var eBrk = ReflectGetEndTime(bLi);
                if (now.TimeOfDay.TotalSeconds - eBrk.TotalSeconds > EndOverrunToleranceSecAv)
                    stateOrBreakChanged = true;
            }

            // 【5s 全量强制刷新（用户：任何情况下每 5s 刷新，而不是兜底）】
            //  对齐 Experience 1279696 双定时器分层（低频做重数据刷新） + Experience 1034846 到点必刷（不得用比对/动画阻断）：
            //   · 500ms Tick（高频轻量）：进度条 ratio 更新 + state/breakTicks/date 变化 → 即时 needRefresh 触发（保持 500ms 级灵敏度）
            //   · 每 10 Tick = 5s（低频全量）：【无条件】强制 RefreshSchedule 重建整表
            //     ✅ 无论"是否刚刷新过/EXIT 动画是否在进行/SDK 状态是否变化"—— 每 5s 必刷，用户要求绝对保证时间表与宿主最新 ClassPlan/LessonsService 状态同步。
            //     保护：5s 到点先强制清理正在进行的 EXIT 动画（Cancel CTS + 清所有标志/pending），避免 250ms 后 onCompleted 脏覆盖（与 DebugTime Post 开头完全对称）；
            //           串行性保证：DispatcherTimer Tick 与 RefreshSchedule 都在 UI 线程跑，无重入（回调返回前 Timer 不会再发下一 Tick）。
            _hardSyncTickCounterAv = (_hardSyncTickCounterAv + 1) % HardSyncTickIntervalAv;
            if (_hardSyncTickCounterAv == 0)
            {
                //  (1) 强制清理 EXIT 动画：与 OnHostSettingsDebugTimeChangedAv Post 开头完全一致的复位块（无条件执行，即使 EXIT 没在跑也安全）
                // 【修复：课间向上位移 0.5-1s】同步清理 ENTER CTS：每 10 Tick = 5s 强制重建前，Cancel 任何前 5s 内排队的 FireEnter
                //    （DispatcherPriority.Loaded 异步，若 UI 线程繁忙，排队 FireEnter 可能在 RefreshSchedule #N 替换 UI 之后才执行）
                // 【★ 修复：3-10s 向上位移（5s 硬清理 ENTER 假命中）】
                //   根因：之前此处无条件 `_wasBreakLastTickAv = false;`，但本 Tick 顶部 L2043 刚根据 SDK CurrentState 算出 breaking 布尔快照
                //         （此刻用户若仍在 Breaking 时段，breaking=true）；紧接着 RefreshSchedule ENTER 块的 prevWasBreakAv=L1910 会读
                //         清理后被抹零的字段 → 取到"假非-break→break 过渡"的 prevWasBreakAv=false → 命中 ENTER 写 Y=-24/Opacity=0 起点。
                //         时间窗口：启动后第 1 次 5s 到点、第 2 次 10s 到点、CrossPlugin 3s 彩蛋定时器若触发 PropertyChanged→RefreshSchedule →
                //         与用户报告「先正常显示，约 3-10s 后向上位移」完全一致。
                //   修复：_wasBreakLastTickAv 不得一刀切 false，必须写=本 Tick 刚算出的真实 breaking 快照 → 若此刻 Breaking=true → ENTER 快照
                //         prevWasBreakAv=true → ENTER 判断短路不触发 → 不写 Y=-24 起点。DebugTime/Stop 两处写 false 合理（sentinel=-1 使 isColdStartAv=true 短路 ENTER）。
                try
                {
                    try { _breakRowExitCtsAv?.Cancel(); } catch { /* ignore */ }
                    try { _breakRowEnterCtsAv?.Cancel(); } catch { /* ignore */ }
                    try
                    {
                        var oldCts = System.Threading.Interlocked.Exchange(ref _breakRowExitCtsAv, null);
                        oldCts?.Dispose();
                    }
                    catch { /* ignore */ }
                    try
                    {
                        var oldEnter = System.Threading.Interlocked.Exchange(ref _breakRowEnterCtsAv, null);
                        oldEnter?.Dispose();
                    }
                    catch { /* ignore */ }
                    _breakRowExitAnimatingAv = false;
                    // 【★ 关键修复行】写入本 Tick 的真实 breaking 快照（不是永远 false）
                    _wasBreakLastTickAv = breaking;
                    _breakRowExitPendingStateCode = -1;
                    _breakRowExitPendingBreakStart = -1;
                    _breakRowExitPendingBreakEnd = -1;
                    _builtBreakRowAv = false;
                    _currentBreakProgressIndicator = null;
                    _currentBreakProgressHost = null;
                }
                catch { /* ignore：所有引用/CTS 操作本不抛，这里只是绝对兜底保证下面 RefreshSchedule 必执行 */ }

                //  (2) 【核心要求】任何情况下每 5s 全量重建时间表
                RefreshSchedule();
                // 【★ 修复：5s 硬刷新不生效（双重重建闪 0）】
                //  5s 硬刷新已无条件 RefreshSchedule（覆盖本 Tick 一切状态变化），若此处 stateOrBreakChanged 仍为 true
                //  （本 Tick 状态变化 / 时间跳变检测 / dateChanged 触发）→ 下方 needRefresh 会再 Post 一次 RefreshSchedule
                //  → 同 Tick 双重重建：进度条每次重建 Width 先归 0 再恢复，用户感知"5s 硬刷新不生效/进度条闪 0"。
                //  修复：无条件重建后立即置 false，仅保留 `onClass != indexValid` 的一致性兜底触发。
                stateOrBreakChanged = false;
            }

            // ======== 【用户：删除淡化渐变动画以外的所有动画 Ava】课间 EXIT 不再播放 250ms TranslateY/淡出，直接整表重建 ========
            //   原实现：Breaking→非Breaking 先 EXIT 250ms 动画再回调 RefreshSchedule。现改为同步：
            //   立即写 pending 快照 + 复位 EXIT/ENTER 标志 + 调 RefreshSchedule()；淡化 Opacity 1↔0 的保留不影响（课间行 UI 被从 Children 移除自然"消失"，淡化仅用于 Hover）。
            if (_wasBreakLastTickAv && !breaking && !_breakRowExitAnimatingAv && _builtBreakRowAv)
            {
                stateOrBreakChanged = false;
                try { _breakRowExitCtsAv?.Cancel(); } catch { /* ignore */ }
                try { _breakRowEnterCtsAv?.Cancel(); } catch { /* ignore */ }
                try
                {
                    var oldExit = System.Threading.Interlocked.Exchange(ref _breakRowExitCtsAv, null);
                    oldExit?.Dispose();
                } catch { /* ignore */ }
                try
                {
                    var oldEnter = System.Threading.Interlocked.Exchange(ref _breakRowEnterCtsAv, null);
                    oldEnter?.Dispose();
                } catch { /* ignore */ }
                _breakRowExitAnimatingAv = false;
                _wasBreakLastTickAv = false;
                _builtBreakRowAv = false;
                _currentBreakProgressIndicator = null;
                _currentBreakProgressHost = null;
                _lastRefreshStateCode = stateCode;
                _lastRefreshBreakStartTicks = breakStartTicks;
                _lastRefreshBreakEndTicks = breakEndTicks;
                try { RefreshSchedule(); } catch { /* ignore */ }
            }

            // ---- 时间表状态变化 → 触发 RefreshSchedule 重建高亮行与进度条位置 ----
            //  连续上课（C1→C2）：课程行总在列表里，高亮/进度条切换由 5s 硬刷新兜底，无需额外 LayoutItem 比对；
            //  连续课间（B1→B2）：由上方 breaking 超时触发源 + RefreshSchedule 真实时间空隙定位即时切换。
            bool needRefresh = stateOrBreakChanged;
            bool indexValid = _currentOnClassIndex >= 0 && _currentOnClassIndex < _currentClassRows.Count;
            if (!needRefresh && !_showingTomorrowAv && onClass != indexValid)
            {
                // 上课状态与索引存在性不一致（例如：进入上课但仍没高亮索引，或下课了还有进度条）
                needRefresh = true;
            }
            // EXIT 动画窗口期间：任何 needRefresh（break indicator 非空触发的、状态不一致触发的等）全部延后到动画结束回调，
            //  避免课间行控件在动画播放途中被提前销毁导致"动画半截突然消失"。
            if (_breakRowExitAnimatingAv)
                needRefresh = false;

            if (needRefresh)
            {
                // ===== 把 RefreshSchedule + 本次进度计算 + ApplyProgressRatioAv 打包成**同一个** Dispatcher Post 连续执行 =====
                //   原因 1 (之前 bug)：RefreshSchedule 在 Post A，Apply 逻辑在 return 后立刻跑 BEFORE Post A，导致"本 tick Apply 作用到旧 UI/旧 ratio"；
                //   原因 2 (用户报告卡 100%)：课间→上课 tick 前一帧结束时，break progress 已 = 1.0（Width 已满容器）。
                //      若 RefreshSchedule 后没"立刻写新 UI 的正确 ratio"，新进度条 Width 保持构造默认 0，下一帧才补。
                //      加上旧 ApplyProgressRatioAv 的 LayoutUpdated 在 Bounds.Width<=0 时直接 return 却已 -= 事件，导致新 UI 永远拿不到回调。
                //      现在：LayoutUpdated 只有**成功写 Width**才 -=；并在 Post 中 RefreshSchedule 紧接就写 ratio（双保险）。
                int capturedStateCode = stateCode;
                long capturedBreakStartTicks = breakStartTicks;
                long capturedBreakEndTicks = breakEndTicks;
                bool capturedOnClass = onClass;
                bool capturedBreaking = breaking;

                Dispatcher.UIThread.Post(() =>
                {
                    // 在 RefreshSchedule 将要执行前把缓存同步好，避免 Post 排队期间下一帧再次命中 needRefresh 造成重复刷新。
                    _lastRefreshStateCode = capturedStateCode;
                    _lastRefreshBreakStartTicks = capturedBreakStartTicks;
                    _lastRefreshBreakEndTicks = capturedBreakEndTicks;
                    RefreshSchedule();

                    // ===== RefreshSchedule 同步完成后：立刻 Apply 一次"本帧真实 ratio" =====
                    //   注意：SDK 状态/时间可能在 Post 排队间隔中再变，故**必须重取**再算，不能用外面抓包的值（那样会在跨边界时错）。
                    try
                    {
                        var svc = _lessonsService;
                        if (svc == null) return;
                        var s2Raw = ReflectProp(svc, "CurrentState");
                        TimeState s2 = s2Raw != null ? (TimeState)s2Raw : TimeState.None;
                        bool onClass2 = s2 == TimeState.OnClass;
                        bool breaking2 = s2 == TimeState.Breaking;

                        // -- 课间进度条（真实时间定位当前课间空隙，SDK 滞后时也能正确推进/重置）--
                        if (breaking2)
                        {
                            var n = GetClassIslandNow().TimeOfDay;
                            var biB2 = FindBreakItemByRealTimeAv(n, out var gsB2, out var geB2);
                            if (biB2 != null && _currentBreakProgressIndicator != null)
                            {
                                double totalB = (geB2 - gsB2).TotalSeconds;
                                if (totalB > 0)
                                {
                                    double ratioB = Math.Clamp((n - gsB2).TotalSeconds / totalB, 0.0, 1.0);
                                    ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, ratioB);
                                }
                                else ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, 0.0);
                            }
                            else if (_currentBreakProgressIndicator != null)
                            {
                                ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, 0.0);
                            }
                        }
                        else if (_currentBreakProgressIndicator != null)
                        {
                            ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, 0.0);
                        }

                        // -- 当前课进度条（用高亮行区间 + 真实时间，不依赖 SDK 滞后 item）--
                        if (onClass2)
                        {
                            // RefreshSchedule 刚执行完，_currentOnClassIndex 已含真实时间兜底（onClass 时非 -1）
                            if (_currentOnClassIndex >= 0 && _currentOnClassIndex < _currentClassRows.Count &&
                                _currentProgressIndicator != null)
                            {
                                var rowLi = _currentClassRows[_currentOnClassIndex].LayoutItem;
                                var start = ReflectGetStartTime(rowLi);
                                var end = ReflectGetEndTime(rowLi);
                                double total = (end - start).TotalSeconds;
                                if (total <= 0) { ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, 0.0); return; }
                                var n = GetClassIslandNow().TimeOfDay;
                                double prog = Math.Clamp((n - start).TotalSeconds / total, 0.0, 1.0);
                                ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, prog);
                            }
                            else { ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, 0.0); }
                        }
                        else
                        {
                            ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, 0.0);
                        }
                    }
                    catch { /* 安全忽略：下一帧 UpdateProgress 正常会兜底继续写 */ }
                });

                // 关键：needRefresh 分支不再对"旧 UI"再 Apply 任何东西（RefreshSchedule 马上重建）。直接 return。
                return;
            }

            // 【独立进程模式】进度条由子进程按推送值更新：这里只推 progress 增量
            // （整表重建触发源 stateOrBreakChanged/needRefresh/5s 硬刷新在上面已统一处理，RefreshSchedule 会顺带 SendModel）
            if (IndependentActive)
            {
                var (crAv, brAv, _) = ComputeProgressRatiosAv();
                _hostProcess?.SendProgress(crAv, brAv);
                return;
            }

            // ========== 课间进度条（Breaking 命中时：真实时间定位当前课间项计算百分比，每个课间分别走进度） ==========
            if (breaking && _currentBreakProgressIndicator != null)
            {
                // 复用 UpdateProgress 开头已拿到的 now（含最新 DebugTimeOffset 偏移）
                var nn = now.TimeOfDay;
                var biCur = FindBreakItemByRealTimeAv(nn, out var breakStart, out var breakEnd);
                if (biCur != null)
                {
                    var breakTotal = (breakEnd - breakStart).TotalSeconds;
                    if (breakTotal > 0)
                    {
                        var bElapsed = (nn - breakStart).TotalSeconds;
                        double ratio = Math.Clamp(bElapsed / breakTotal, 0.0, 1.0);
                        ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, ratio);
                    }
                    else
                    {
                        ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, 0.0);
                    }
                }
                else
                {
                    // 真实时间不在任何课间项（SDK Breaking 但实际已到上课/放学）→ 课间进度条 0
                    ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, 0.0);
                }
            }
            else if (_currentBreakProgressIndicator != null)
            {
                ApplyProgressRatioAv(_currentBreakProgressHost, _currentBreakProgressIndicator, 0.0);
            }

            // ========== 当前课进度条（OnClass 命中时，用高亮行区间 + 真实时间，不依赖 SDK 滞后 item） ==========
            if (_currentProgressIndicator == null || !onClass ||
                _currentOnClassIndex < 0 || _currentOnClassIndex >= _currentClassRows.Count)
            {
                ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, 0.0);
                return;
            }

            var rowLiCur = _currentClassRows[_currentOnClassIndex].LayoutItem;
            var start = ReflectGetStartTime(rowLiCur);
            var end = ReflectGetEndTime(rowLiCur);
            var total = (end - start).TotalSeconds;
            if (total <= 0) { ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, 0.0); return; }

            var now2 = GetClassIslandNow().TimeOfDay;
            var elapsed = (now2 - start).TotalSeconds;
            var progress = Math.Clamp(elapsed / total, 0.0, 1.0);
            ApplyProgressRatioAv(_currentProgressHost, _currentProgressIndicator, progress);
        }
        catch { /* 安全忽略 */ }
        finally
        {
            if (!_breakRowExitAnimatingAv)
                _wasBreakLastTickAv = breaking;
        }
    }

    // ===================== 课间行 ENTER / EXIT 动画辅助（Avalonia Animation，纯代码不依赖主题资源）=====================
    /// <summary>
    /// 为一组课间行控件（左名/右时/底部进度 host）统一设置 RenderTransform = TranslateTransform，
    /// 保证后续 TranslateY 动画可用；Avalonia Visual 默认 RenderTransform=null，必须先赋值否则对 (TranslateTransform.Y) 的动画会抛 NRE。
    /// </summary>
    private static void EnsureBreakRowTransformAv(IEnumerable<Control> elements)
    {
        foreach (var el in elements)
        {
            if (el.RenderTransform is not TranslateTransform)
                el.RenderTransform = new TranslateTransform(0, 0);
        }
    }

    /// <summary>
    /// ENTER：Opacity 0 → 1 + TranslateY -24 → 0（CubicEaseOut，250ms）。
    /// 动画结束后本地值写回 Opacity / Y，避免 Avalonia 动画值 HoldEnd 优先级高于本地值导致后续刷新失效。
    /// </summary>
    private static async Task AnimateBreakRowEnterAv(List<Control> elements, CancellationToken ct)
    {
        if (elements.Count == 0) return;
        // 【修复：课间向上位移 0.5-1s】Ava 端取消路径：在写 Opacity=0/TT.Y=-24 起点之前抛。
        //   —— 与 WPF AnimateBreakRowEnterWpf 首行 ct.IsCancellationRequested 完全同构。
        //      只要 RefreshSchedule #N 重建前 Cancel ENTER CTS → 本 FireEnter 到这里立刻走 OperationCanceled
        //      → 外层 catch 吞 → 不再写 -24/0 → 不闪烁位移。
        if (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        EnsureBreakRowTransformAv(elements);

        // 统一先落地"动画起点"本地值，避免第 0 帧闪现控件默认 Opacity=1/Y=0
        foreach (var el in elements)
        {
            // 循环途中（理论上 UI 线程不会被抢，但绝对兜底）也检查
            if (ct.IsCancellationRequested)
            {
                // 走到一半 Cancel：立即把已经落到起点的元素拉回最终态 1/0（防"一半位移一半不位移"中间态残留）
                foreach (var e in elements)
                {
                    try
                    {
                        e.Opacity = 1.0;
                        if (e.RenderTransform is TranslateTransform ttR) ttR.Y = 0.0;
                    }
                    catch { /* ignore */ }
                }
                throw new OperationCanceledException(ct);
            }
            el.Opacity = 0.0;
            if (el.RenderTransform is TranslateTransform tt) tt.Y = BreakRowEnterTranslatePxAv;
        }

        var duration = TimeSpan.FromMilliseconds(BreakRowAnimationMsAv);
        var easeOut = new CubicEaseOut();
        var opacityAnim = new Avalonia.Animation.Animation
        {
            Duration = duration,
            Easing = easeOut,
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    KeyTime = TimeSpan.Zero,
                    Setters = { new Setter { Property = Visual.OpacityProperty, Value = 0.0 } }
                },
                new KeyFrame
                {
                    KeyTime = duration,
                    Setters = { new Setter { Property = Visual.OpacityProperty, Value = 1.0 } }
                },
            }
        };
        var translateYAnim = new Avalonia.Animation.Animation
        {
            Duration = duration,
            Easing = easeOut,
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    KeyTime = TimeSpan.Zero,
                    Setters = { new Setter { Property = TranslateTransform.YProperty, Value = BreakRowEnterTranslatePxAv } }
                },
                new KeyFrame
                {
                    KeyTime = duration,
                    Setters = { new Setter { Property = TranslateTransform.YProperty, Value = 0.0 } }
                },
            }
        };

        var tasks = new List<Task>(capacity: elements.Count * 2);
        try
        {
            foreach (var el in elements)
            {
                ct.ThrowIfCancellationRequested();
                var tt = (TranslateTransform)el.RenderTransform!;
                tasks.Add(opacityAnim.RunAsync(el, ct));
                tasks.Add(translateYAnim.RunAsync(tt, ct));
            }
            // 250ms + 20ms 兜底：防止 RunAsync 在极端渲染阻塞下不返回
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(BreakRowAnimationMsAv + 40));
            try { await Task.WhenAll(tasks).WaitAsync(cts.Token); } catch (OperationCanceledException) { /* 正常结束或取消 */ }
        }
        catch (OperationCanceledException) { /* 用户取消：落地默认终态即可 */ }

        // 动画结束（或取消/异常）：清动画时钟 + 本地值写回，防止后续 RefreshSchedule / UpdateProgress 写本地值被动画优先级吞噬
        foreach (var el in elements)
        {
            el.Opacity = 1.0;
            if (el.RenderTransform is TranslateTransform tt) tt.Y = 0.0;
        }
    }

    /// <summary>
    /// EXIT：Opacity 当前值 → 0 + TranslateY 当前值 → +24（CubicEaseIn，250ms）。
    /// 外部传入 CTS 可由"下一次 needRefresh 强制刷新"触发提前终止（例如用户手动换天/手动触发整表重建）。
    /// </summary>
    private async Task AnimateBreakRowExitAv(List<Control> elements, CancellationToken ct, Action onCompleted)
    {
        bool done = false;
        void Finish()
        {
            if (done) return; done = true;
            // 本地值落地：动画结束控件应该在"全透明 + 已滑到最下方"，后续 RefreshSchedule 会销毁它们；
            // 但仍要写本地值 + 取消动画引用，避免极端下 Reuse/缓存 UI 继承动画状态。
            foreach (var el in elements)
            {
                try { el.Opacity = 0.0; } catch { /* ignore */ }
                if (el.RenderTransform is TranslateTransform tt) { try { tt.Y = BreakRowExitTranslatePxAv; } catch { /* ignore */ } }
            }
            onCompleted?.Invoke();
        }

        try
        {
            EnsureBreakRowTransformAv(elements);
            var duration = TimeSpan.FromMilliseconds(BreakRowAnimationMsAv);
            var easeIn = new CubicEaseIn();

            var opacityAnim = new Avalonia.Animation.Animation
            {
                Duration = duration,
                Easing = easeIn,
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame
                    {
                        KeyTime = TimeSpan.Zero,
                        Setters = { new Setter { Property = Visual.OpacityProperty, Value = 1.0 } }
                    },
                    new KeyFrame
                    {
                        KeyTime = duration,
                        Setters = { new Setter { Property = Visual.OpacityProperty, Value = 0.0 } }
                    },
                }
            };
            var translateYAnim = new Avalonia.Animation.Animation
            {
                Duration = duration,
                Easing = easeIn,
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame
                    {
                        KeyTime = TimeSpan.Zero,
                        Setters = { new Setter { Property = TranslateTransform.YProperty, Value = 0.0 } }
                    },
                    new KeyFrame
                    {
                        KeyTime = duration,
                        Setters = { new Setter { Property = TranslateTransform.YProperty, Value = BreakRowExitTranslatePxAv } }
                    },
                }
            };

            var tasks = new List<Task>(capacity: elements.Count * 2);
            foreach (var el in elements)
            {
                ct.ThrowIfCancellationRequested();
                var tt = (TranslateTransform)el.RenderTransform!;
                tasks.Add(opacityAnim.RunAsync(el, ct));
                tasks.Add(translateYAnim.RunAsync(tt, ct));
            }
            // Double guard: Task.WhenAll + 250ms+20ms Delay，任一先到都 Finish
            var delay = Task.Delay(TimeSpan.FromMilliseconds(BreakRowAnimationMsAv + 20), ct);
            var whenAll = Task.WhenAll(tasks);
            var finished = await Task.WhenAny(whenAll, delay);
            try { await finished; } catch (OperationCanceledException) { /* 取消 */ }
            Finish();
        }
        catch (OperationCanceledException)
        {
            Finish();
        }
        catch
        {
            Finish();
        }
    }
}
