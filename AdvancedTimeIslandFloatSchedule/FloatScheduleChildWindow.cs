// 子进程悬浮窗：窗口属性/交互语义对齐主项目 Services\FloatingScheduleService.cs 的进程内实现
// （统一指针拖拽、贴边隐藏状态机、悬停淡化、层级竞争防护、点击穿透三件套、防截图、随机标题），
// 数据源换成插件管道推送的渲染模型（FloatScheduleRenderer 共享渲染，保证两种模式逐帧一致）。
// 差异说明：
//  - TopmostRefreshMode 0/1（依赖宿主事件/子类化）退化为 50ms 定时器 + z-order 条件断言
//    （稳态零 SetWindowPos 调用，行为等价）；
//  - 位置仅 Init 时应用（拖拽后子进程为唯一事实源并经管道回报插件）。
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AdvancedTimeIsland.Shared.FloatingSchedule;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AdvancedTimeIsland.FloatScheduleChild;

internal sealed class FloatScheduleChildWindow : Window
{
    const string DefaultTitle = "AdvancedTimeIsland FloatingSchedule";

    readonly FloatSchedulePipeClient _pipe = new();
    CancellationTokenSource _cts = new();

    Border _card;
    FloatScheduleProgressRefs? _refs;
    FloatScheduleRenderModel? _lastModel;
    // 背板 API 的幂等签名：输入未变就完全不碰 DWM / 窗口透明级别（重复调用会让系统重新合成 → 可见闪烁）
    (IntPtr, int, bool, bool, bool, uint, double, double)? _backdropSig;
    FloatScheduleWindowSettings _snap = new();
    bool _initialPositionApplied;
    bool _hostVisible = true;          // 插件 HideMode 判定结果（false=被要求隐藏）
    bool _trayHidden;                  // 托盘菜单手动隐藏（独立于插件判定；再次点托盘可显示）
    bool _firstDataReceived;
    int _exitRequested;                // 托盘"退出"幂等标记（Command 与 Click 双挂，防止重复处理）

    // 液态玻璃真折射（路线 B）：抓窗口背后的桌面像素 → 共享折射核心 → 作卡片背景。
    // 刷新只做"换背景"，绝不重建内容树（重建是此前把整表压到 2fps 的根因）。
    readonly FloatScheduleGlassBackdrop _glass = new();
    FloatScheduleHighResTicker? _glassTicker;

    public FloatScheduleChildWindow()
    {
        Title = DefaultTitle;
        ExtendClientAreaToDecorationsHint = true;
        CanResize = false;
        ShowInTaskbar = false;
        ShowActivated = false;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None };
        SizeToContent = SizeToContent.WidthAndHeight;
        Opacity = 1.0;
        MinWidth = 150;
        MaxWidth = 820;
#if NET10_0_OR_GREATER
        // Avalonia 12：SystemDecorations 已过时（枚举类型换为 WindowDecorations）
        WindowDecorations = WindowDecorations.None;
#else
        SystemDecorations = SystemDecorations.None;
#endif
        // 窗口级字体兜底（模型带 FontFamilySource 时渲染器在内容根上覆盖）
        FontFamily = new FontFamily("HarmonyOS Sans SC, Microsoft YaHei UI");

        _card = new Border
        {
            CornerRadius = new CornerRadius(FloatScheduleRenderer.CardCornerRadius),
            Padding = new Thickness(0),   // 内边距由材质层内部承载（材质需铺满整卡）
            Margin = new Thickness(0),
            BorderThickness = FloatScheduleRenderer.CardBorderThickness,
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x2D, 0x2D, 0x30)),
        };
        Content = _card;
        // 【空窗期占位】Init 只带行为设置，课表渲染模型要等宿主整理完档案才推送；这段时间卡片没有内容，
        //   SizeToContent 会把窗口缩成一小块空白。先挂上"转圈 + 上次尺寸"的占位块，模型到达即移除（见 RenderModel）。
        ShowLoadingPlaceholder();
        // 【果冻效果】整卡挂在中心缩放的 RenderTransform 上：拖动时按水平速度横向拉伸、纵向压缩，
        // 松手用欠阻尼弹簧回弹。RenderTransform 只走合成层，不触发布局（不影响 SizeToContent）。
        _card.RenderTransformOrigin = RelativePoint.Center;
        _card.RenderTransform = _jellyScale;

        _card.PointerPressed += Card_PointerPressed;
        _card.PointerReleased += Card_PointerReleased;
        _card.PointerMoved += Card_PointerMoved;
        _card.PointerCaptureLost += Card_PointerCaptureLost;

        Opened += OnOpened;
        // 【材质即时生效】WinUI 合成器在窗口首帧之后才创建：窗口一打开就重渲染一次，
        //   让 11.3 合成材质宿主在第一帧就挂上亚克力 / 云母（否则要等下一次模型推送）。
        Opened += (_, _) => { try { if (_lastModel != null) RenderModel(_lastModel); } catch { } };
        PositionChanged += OnPositionChanged;
        // 【修复：贴边隐藏后内容变矮/变窄 → 窗口整块跑出屏幕】
        //   悬浮窗 SizeToContent：内容变化会改变窗口尺寸，而贴边隐藏位是按旧尺寸算的（left/top 含"减尺寸"项），
        //   尺寸变小后窗口连可见条一起被推出屏幕 → 用户看到"时间表突然完全不见"。
        // 这里在每次布局完成后按新尺寸重算隐藏位（未贴边时零开销早退，且尺寸未变时不重复处理）。
        // 双钩（LayoutUpdated + Resized）：前者覆盖"内容重排但窗口尺寸尚未变"的中间态，
        // 后者是"窗口客户区尺寸真的变了"的权威信号，任一先到都会按最终尺寸重算一次。
        LayoutUpdated += (_, _) => { RefreshEdgeGeometryOnResize(); ReportCardSizeIfChanged(); };
        Resized += (_, _) => { RefreshEdgeGeometryOnResize(); ReportCardSizeIfChanged(); };
        Activated += (_, _) => { try { if (_snap.ClickThrough) ApplyClickThrough(force: true); else ApplyExStylesSafe(); } catch { } };

        _pipe.MessageReceived += OnPipeMessage;
        _pipe.ConnectedChanged += OnPipeConnectedChanged;

        // 【对齐 ClassIsland】CompositionMaterial.Avalonia 原生后端不可用（库与 Avalonia 私有 ABI 不匹配）时，
        //   该库只会画 FallbackBrush（纯色）。这里收到通知后重渲染一次 → 自动回退系统原生背板实现。
        FloatScheduleCompositionMaterialHost.OnRetry = () =>
        {
            try { if (_lastModel != null) RenderModel(_lastModel); } catch { }
        };
        FloatScheduleCompositionMaterialHost.OnUnavailable = () =>
        {
            try { if (_lastModel != null) RenderModel(_lastModel); } catch { }
        };
        // 11.3 合成材质宿主判定不可用 → 同样重渲染一次，回退系统原生背板。
        FloatScheduleWinUi11MaterialHost.OnUnavailable = () =>
        {
            try { if (_lastModel != null) RenderModel(_lastModel); } catch { }
        };
        // 合成器首帧就绪 → 立刻重渲染，让亚克力 / 云母在启动时就挂上
        FloatScheduleWinUi11MaterialHost.OnRetry = () =>
        {
            try { if (_lastModel != null) RenderModel(_lastModel); } catch { }
        };
    }

    IntPtr Hwnd
    {
        get { try { return this.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero; } catch { return IntPtr.Zero; } }
    }

    /// <summary>管道连接状态（供看门狗误报守卫读取）。</summary>
    public bool PipeConnected => _pipe.Connected;

    // ===================== 空窗期加载占位 =====================
    // 时序：连接建立 → Init（行为设置，可能还没有渲染模型）→ 窗口 Show() → 宿主整理完档案后才推 Model。
    // 中间这段窗口没有任何内容，SizeToContent 会让它缩成一小块空白（"初始化后闪出一个小空窗"）。
    // 做法：用插件随快照下发的"上次退出时的卡片尺寸"撑出占位块，居中一个 20px 转圈；
    //   RenderModel 一到立即移除并停掉转圈计时器，尺寸交还给真实内容。
    const double LoadingRingSize = 20;
    const double LoadingDefaultWidth = 260;      // 从未记录过尺寸时的兜底（接近常见课表窗口）
    const double LoadingDefaultHeight = 150;
    const double LoadingTurnDegPerSecond = 300;  // ≈1.2s 一圈（接近 FluentAvalonia ProgressRing 的观感）

    Border? _loadingHost;
    Avalonia.Controls.Shapes.Path? _loadingArc;
    RotateTransform? _loadingRotate;
    DispatcherTimer? _loadingTimer;
    long _loadingStartTicks;

    void ShowLoadingPlaceholder()
    {
        if (_loadingHost != null) return;
        _loadingRotate = new RotateTransform();
        _loadingArc = new Avalonia.Controls.Shapes.Path
        {
            Data = BuildLoadingArcGeometry(),
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            Width = LoadingRingSize,
            Height = LoadingRingSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = _loadingRotate,
        };
        _loadingHost = new Border
        {
            Background = Brushes.Transparent,
            Child = _loadingArc,
        };
        UpdateLoadingPlaceholderVisual();
        _card.Child = _loadingHost;
        _loadingStartTicks = Environment.TickCount64;
        if (_loadingTimer == null)
        {
            // Render 优先级 + 1ms 间隔 = 每个渲染帧一次（与贴边滑移动画同款驱动），只在空窗期短暂运行
            _loadingTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(1) };
            _loadingTimer.Tick += (_, _) =>
            {
                if (_loadingRotate == null) return;
                _loadingRotate.Angle = (Environment.TickCount64 - _loadingStartTicks) * LoadingTurnDegPerSecond / 1000.0 % 360.0;
            };
        }
        _loadingTimer.Start();
    }

    /// <summary>空窗期结束（渲染模型到达）：立刻收回占位块并停掉转圈计时器。幂等。</summary>
    void StopLoadingPlaceholder()
    {
        var host = _loadingHost;
        _loadingHost = null;
        _loadingArc = null;
        _loadingRotate = null;
        try { _loadingTimer?.Stop(); } catch { }
        _loadingTimer = null;
        if (host != null && ReferenceEquals(_card.Child, host)) _card.Child = null;
    }

    /// <summary>按当前快照刷新占位块尺寸与配色（快照带回"上次退出时的尺寸"后调用；不在空窗期时零开销返回）。</summary>
    void UpdateLoadingPlaceholderVisual()
    {
        if (_loadingHost == null) return;
        _loadingHost.Width = _snap.SizeWidth > 1 ? Math.Min(_snap.SizeWidth, MaxWidth) : LoadingDefaultWidth;
        _loadingHost.Height = _snap.SizeHeight > 1 ? _snap.SizeHeight : LoadingDefaultHeight;
        if (_loadingArc != null)
            _loadingArc.Stroke = new SolidColorBrush(_snap.DarkTheme
                ? Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0xC8, 0x20, 0x20, 0x20));
        // 占位期卡片外观：与快照的主题卡片 tint / 圆角保持一致（材质要等模型颜色才能套）
        _card.CornerRadius = new CornerRadius(Math.Clamp(_snap.CornerRadius, 0, 10));
        _card.Background = new SolidColorBrush(FloatScheduleRenderer.FromArgb(_snap.TintArgb));
    }

    /// <summary>20×20 框内、12 点方向起顺时针 270° 的圆弧（留缺口形成"转圈"观感）。</summary>
    static StreamGeometry BuildLoadingArcGeometry()
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(10, 2), false);
            ctx.ArcTo(new Point(10, 18), new Size(8, 8), 0, false, SweepDirection.Clockwise);
            ctx.ArcTo(new Point(2, 10), new Size(8, 8), 0, false, SweepDirection.Clockwise);
            ctx.EndFigure(false);
        }
        return geo;
    }

    // ===== 卡片尺寸回报（插件落盘 → 下次启动空窗期占位用）=====
    double _lastReportedSizeW, _lastReportedSizeH;

    /// <summary>把当前卡片尺寸（DIP）回报给插件。占位期不上报：占位尺寸不代表真实内容。</summary>
    void ReportCardSizeIfChanged()
    {
        if (_lastModel == null || _loadingHost != null) return;
        var size = ClientSize;
        if (size.Width < 1 || size.Height < 1) return;
        if (Math.Abs(size.Width - _lastReportedSizeW) < 0.5 && Math.Abs(size.Height - _lastReportedSizeH) < 0.5) return;
        _lastReportedSizeW = size.Width;
        _lastReportedSizeH = size.Height;
        try
        {
            _pipe.Send(FloatScheduleIpcMsgType.Size,
                new FloatScheduleSizePayload { Width = size.Width, Height = size.Height });
        }
        catch { }
    }

    // ===================== 启动 =====================

    public void StartWithPipe()
    {
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => _pipe.RunAsync(_cts.Token));
        StartStartupGuard();
        StartLocalDrive();   // 抗宿主异常的本地推进（宿主推送停更时按本地时钟维持课表状态）
        StartFpsTimers();    // 高级外观：FPS 角标本地统计（写值按 _snap.ShowFps 门控）
        StartGlassTimer();   // 高级外观：液态玻璃真折射的背景采样（低频，材质=3 且可见时才抓）
    }

    // ===== 高级外观：子进程 FPS（16ms 帧计数 + 500ms 写值；近似渲染帧率）=====
    DispatcherTimer? _fpsFrameTimer, _fpsWriteTimer;
    int _fpsFrames;
    void StartFpsTimers()
    {
        if (_fpsFrameTimer != null) return;
        _fpsFrameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _fpsFrameTimer.Tick += (_, _) => { if (_snap.ShowFps) _fpsFrames++; };
        _fpsFrameTimer.Start();
        _fpsWriteTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _fpsWriteTimer.Tick += (_, _) =>
        {
            if (!_snap.ShowFps || _refs?.FpsText == null) return;
            double fps = _fpsFrames * 2.0;   // 500ms 窗口 → ×2
            _fpsFrames = 0;
            try { _refs.FpsText.Text = $"{fps:F1}/{fps:F1}"; } catch { }
        };
        _fpsWriteTimer.Start();
    }

    // ===== 高级外观：液态玻璃"真折射"（路线 B）+ Win10 桌面层近似 =====
    // 透明窗口拿不到 DWM 合成的桌面像素，唯一来源是屏幕捕获。液态玻璃抓"窗口所占区域"→ 共享折射核心
    // （SDF 折射 + 色散 + 镜面高光）→ 位图作卡片背景；Win10 云母/亚克力改抓桌面层（壁纸+图标）不折射。
    // 刷新策略：**刷新路径只换背景画笔，绝不重建内容树**（重建内容/材质是卡顿根因）。
    // 注意：抓帧**不再**强制"排除捕获"（移除该逻辑），窗口捕获亲和性完全交给用户自己的"防截图"设置。
    //   桌面层捕获抓的是 Progman 自身，更不需要排除——否则截图/录屏里悬浮窗会消失（Issue #14）。

    /// <summary>该材质是否依赖抓屏背景（液态玻璃折射 或 Win10 桌面层近似）——两者共用采样定时器与背景层。</summary>
    bool IsCapturedBackdropMat(int material)
        => material == 3 || FloatScheduleMaterialApplier.NeedsDesktopCapture(material);

    /// <summary>
    /// 【采样率分流】液态玻璃 120Hz；Win10 桌面层是 1.5s TTL 静态底图，每帧只做内存裁切 + 整卡 BlurEffect，
    /// 故独立限流：静止 6Hz、拖动 30Hz。
    /// </summary>
    double EffectiveGlassRate()
    {
        if (!FloatScheduleMaterialApplier.NeedsDesktopCapture(_snap.Material))
            return Math.Max(_snap.GlassSampleRateHz, 120.0);   // 液态玻璃
        return IsGlassVSyncActive() ? 30.0 : 6.0;              // Win10 桌面层
    }

    void StartGlassTimer()
    {
        if (_glassTicker != null) return;
        // 高精度节拍器替代 DispatcherTimer：后者 Windows 后端粒度约 15.6ms，240Hz 会被硬卡到 60Hz 上下。
        _glassTicker = new FloatScheduleHighResTicker(
            () => EffectiveGlassRate(),
            () => SampleGlassBackdrop());    // 【后台线程直接采样】拖动时 UI 线程被拖动循环占满，
                                             // 若采样还要先 Post 回 UI 排队，背景就会明显滞后于窗口位置
        _ = RefreshGlassBackdropAsync();     // 先把采样参数（句柄/尺寸/DPI）填进缓存
    }

    // 采样率 → 定时器间隔（Hz 1~240）—— 调度由 FloatScheduleHighResTicker 负责，此处不再需要

    // ===== 【拖动位移帧 ↔ 渲染帧同步】把"窗口位置 + 玻璃背景"的提交挂到 Avalonia 的渲染帧上 =====
    //   背景抖动根因：位置由 Win32 SetWindowPos 即时提交、背景由 Avalonia 渲染管线提交 —— 两者提交时刻毫无关系，
    //   而 Avalonia 的渲染节拍（11.x 固定 60fps / 12.x 跟随刷新率的自由运行定时器）与显示器合成帧相位自由，
    //   于是它们会落在不同的 DWM 合成帧（背景相对卡片 ±1 帧抖动）。
    //   做法（见 FloatScheduleRenderFrameSync）：用 TopLevel.RequestAnimationFrame 的渲染帧钩子
    //   （UI 线程、每个渲染帧的渲染之前同步回调），在同一个渲染帧里依次提交
    //   "窗口位置 → 采样换图" → 位移帧与渲染帧严格一一对应，两者落在同一合成帧。
    //   代价：固定的 1 帧延迟；不阻塞任何线程、无后台线程、无跨线程 Post。
    FloatScheduleRenderFrameSync? _glassVSyncPacer;
    bool _glassCommitPending;   // 拖动期间"已采样完成、尚未换图"的背景：并入同一渲染帧一起提交（与位移同帧）
    long _glassFrameSyncSession;   // 拖动会话号：作废上一次拖动遗留的异步"位置提交"任务

    bool IsGlassVSyncActive() => _glassVSyncPacer is { IsRunning: true };

    void StartGlassVSync()
    {
        try
        {
            if (!_snap.GlassVSync) return;      // 用户关闭 → 保持"立即提交"的旧路径
            if (!IsCapturedBackdropMat(_snap.Material)) return;   // 非抓屏材质：背景不随拖动重绘，无不同步问题
            if (_glassVSyncPacer is { IsRunning: true }) return;
            _glassVSyncPacer = new FloatScheduleRenderFrameSync(this, OnGlassVSyncFrame);
            _glassVSyncPacer.Start();
        }
        catch { }
    }

    void StopGlassVSync()
    {
        var pacer = _glassVSyncPacer;
        _glassVSyncPacer = null;
        try { pacer?.Stop(); } catch { }
    }

    // 【渲染帧·UI 线程·渲染之前】本帧的**帧内排序**（消除 1 帧错位的关键）：
    //   ① 内容（采样换图）：必须排在本帧渲染之前写入 → 才会被本帧渲染采纳并提交给合成器；
    //   ② 窗口位置：用 Background 优先级（低于渲染的 Render 优先级）排到"本帧渲染提交之后"再落。
    //   为什么这么排：位置不经渲染管线、提交即刻进合成器；若把它和内容一起排在本帧渲染之前，
    //   它会抢在内容之前的一个 vblank 生效（位置早一帧 → 背景滞后一帧，即用户看到的 1f 延迟）。
    //   排到渲染之后，位置与内容就落在**同一个** vblank，那 1 帧错位被抵消。
    //   注意：指针停住时仍可能有采样换图在等提交 → 不能只看位置，否则拖动中停手会让背景不再刷新。
    void OnGlassVSyncFrame()
    {
        if (!_dragActive) return;
        bool hasPos = _dragPendingValid;
        bool hasCommit = _glassCommitPending;
        if (!hasPos && !hasCommit) return;

        // ① 内容：渲染前写入（采样换图）
        if (hasCommit)
        {
            _glassCommitPending = false;
            _glass.Commit();
        }

        // ② 位置：排到本帧渲染提交之后（Background < Render）；用会话号作废上一次拖动的遗留任务
        if (hasPos)
        {
            _dragPendingValid = false;
            long session = _glassFrameSyncSession;
            var target = _dragPendingPos;
            Dispatcher.UIThread.Post(() => ApplyDragWindowPos(session, target), DispatcherPriority.Background);
        }
    }

    // 实际落窗口位置：Background 优先级 → 在本帧渲染提交之后执行，与①的内容同帧上屏。
    //   拖动会话已翻篇（新一次拖动已开始）则丢弃，避免旧任务把窗口拽回旧位置。
    void ApplyDragWindowPos(long session, PixelPoint target)
    {
        if (session != _glassFrameSyncSession) return;
        try
        {
            // 形变中位置 = 锚点 + 中心补偿，不能直接写目标位（否则窗口会"长大而右下漂移"）
            if (_jellySizing) ApplyJellyFrame(target);
            else Position = target;
        }
        catch { }
    }

    // 应用一帧拖动（**渲染帧同步关闭时的直接提交路径**）：位置 → 采样换图。
    void ApplyDragFrame(PixelPoint target)
    {
        if (_jellySizing) ApplyJellyFrame(target);   // 形变与窗口位置/尺寸同帧提交（见 SampleJellyDrag 注释）
        else Position = target;
        if (_glassCommitPending)
        {
            _glassCommitPending = false;
            _glass.Commit();     // 采样已完成的新背景：并入本渲染帧（与窗口位置同帧 → 不抖）
        }
    }

    // ===== 【修复：拖动鼠标按下瞬间 1 帧闪烁】按需渲染帧保温 =====
    // 现象与结论：加"逐帧窗口位置采样"插桩后按下时的 1 帧闪烁稳定复现不了，撤掉插桩又复现；
    //   两者唯一的结构差异是插桩用链式 RequestAnimationFrame 让渲染循环持续出帧（窗口平时按需渲染、帧间空闲）。
    //   由此判定：按下时 SizeToContent 从 Auto 切成 Manual 提交的窗口尺寸变更，在空闲态与内容重绘落在不同合成帧。
    // 做法：**按需**保温——按下/拖动/内容重建/进度变化/玻璃换图/过渡与贴边动画都 Ping 一次，
    //   把渲染帧链续到 now + 200ms；连续 200ms 无动作即自行停止（渲染循环回到空闲睡眠）。
    const int RenderKeepAliveQuietMs = 200;

    FloatScheduleRenderFrameSync? _renderKeepAlive;
    long _renderKeepAliveUntil;

    /// <summary>标记"画面或位置可能变化"，把按需渲染帧保温续到 now + 200ms（幂等）。</summary>
    void PingRenderKeepAlive()
    {
        _renderKeepAliveUntil = Environment.TickCount64 + RenderKeepAliveQuietMs;
        if (_renderKeepAlive is { IsRunning: true }) return;
        _renderKeepAlive = new FloatScheduleRenderFrameSync(this, OnRenderKeepAliveFrame);
        _renderKeepAlive.Start();
    }

    void OnRenderKeepAliveFrame()
    {
        if (Environment.TickCount64 < _renderKeepAliveUntil) return;
        StopRenderKeepAlive();
    }

    void StopRenderKeepAlive()
    {
        var p = _renderKeepAlive;
        _renderKeepAlive = null;
        try { p?.Stop(); } catch { }
    }

    // 卡片背景层：每次 Apply 返回新的 Border（底层位图/画笔由 _glass 复用），无内容时返回 null 走近似边缘光。
    // 液态玻璃（折射）与 Win10 云母/亚克力（桌面层）都从这里取背景，交给 Apply 的 backdropLayer 画刷链路。
    Border? GlassBackdropLayer() => IsCapturedBackdropMat(_snap.Material) ? _glass.TakeLayer(_snap.CornerRadius) : null;

    Task RefreshGlassBackdropAsync()
    {
        if (!IsCapturedBackdropMat(_snap.Material) || !EffectiveVisible) return Task.CompletedTask;
        if (!_glassSampleAllowed) return Task.CompletedTask;   // 隐藏 / 过渡动画中：不采样
        var hwnd = Hwnd;
        if (hwnd == IntPtr.Zero) return Task.CompletedTask;
        var size = _card.Bounds.Size;
        if (size.Width < 4 || size.Height < 4) return Task.CompletedTask;
        double sc = RenderScaling <= 0 ? 1.0 : RenderScaling;
        // 【缓存采样参数】尺寸/句柄/DPI 只能在 UI 线程读；采样线程直接用缓存值，
        // 拖动时即使 UI 线程被拖动循环占满，采样也不会跟着停摆。
        _glassHwnd = hwnd;
        _glassPxW = (int)Math.Round(size.Width * sc);
        _glassPxH = (int)Math.Round(size.Height * sc);
        _glassCornerPx = _snap.CornerRadius * sc;
        // 果冻效果开关（仅液态玻璃；关闭时立即复位形变，避免残留缩放）
        bool jelly = _snap.JellyEnabled;
        if (_jellyEnabled != jelly)
        {
            _jellyEnabled = jelly;
            if (!jelly) ResetJelly();
        }
        SampleGlassBackdrop();   // 尺寸/材质刚变化时立即采一帧，不必等下一个节拍
        return Task.CompletedTask;
    }

    // 采样参数缓存（UI 线程写、采样线程读）
    IntPtr _glassHwnd;
    int _glassPxW, _glassPxH;
    double _glassCornerPx;
    int _glassWorkerBusy;
    long _glassWorkerStartTick;       // 当前抓帧工作的起始节拍（看门狗用）
    int _glassCacheRetryPending;      // 采样参数缓存为空时，避免重复向 UI 线程讨要
    bool _glassContentPublished;      // 上次发布模型时是否已有折射内容（翻转时需重建材质）
    // 【采样闸门】宿主要求隐藏 / 隐藏·显示过渡动画期间一律不采样、不提交：过渡会把窗口整体滑到屏幕顶端之外，
    //   抓到的帧越界部分为纯黑（且过不了全黑判定），提交上去就是"规则隐藏再恢复后采样异常"。
    volatile bool _glassSampleAllowed = true;

    /// <summary>
    /// 【任意线程】抓帧 + 折射，完成后把"换图"投递回 UI 线程。
    /// 由高精度节拍器在后台线程直接调用：拖动窗口时 UI 线程被拖动循环占满，
    /// 若采样还要先 Post 回 UI 排队，画面就会一直落后于窗口实际位置（静止时 UI 空闲看不出来）。
    /// </summary>
    void SampleGlassBackdrop()
    {
        if (!_glassSampleAllowed) return;                                     // 隐藏 / 过渡动画中：不采样
        if (Interlocked.Exchange(ref _glassWorkerBusy, 1) == 1)
        {
            // 【看门狗】抓帧偶发会被系统调用卡住，busy 卡在 1 就会永久跳过所有采样（背景冻结在旧画面上）。
            //   超过 3 秒仍未完成即强制复位。
            if (Environment.TickCount64 - Interlocked.Read(ref _glassWorkerStartTick) < 3000) return;
            Interlocked.Exchange(ref _glassWorkerBusy, 0);
        }
        Interlocked.Exchange(ref _glassWorkerStartTick, Environment.TickCount64);
        // 【派发到线程池，不占节拍器线程】BitBlt / DwmFlush 偶发会卡几百毫秒，
        // 若在节拍器线程里同步做，节拍会被单个卡帧吃掉（表现为"偶尔出现约 1s 的位置延迟"）。
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try { SampleGlassBackdropCore(); }
            catch { }
            finally { Interlocked.Exchange(ref _glassWorkerBusy, 0); }
        }, null);
    }

    void SampleGlassBackdropCore()
    {
        if (!_glassSampleAllowed) return;   // 派发到线程池期间刚好进入了隐藏 / 过渡动画：直接放弃本帧
        IntPtr hwnd = _glassHwnd;
        int w = _glassPxW, h = _glassPxH;
        if (hwnd == IntPtr.Zero || w < 4 || h < 4)
        {
            // 初始化时窗口可能还没可见 / 还没布局 → 缓存没填。让 UI 线程回头补一次，
            // 否则节拍器一直空转，必须等用户拖一下才变成"满血液态玻璃"。
            if (Interlocked.Exchange(ref _glassCacheRetryPending, 1) == 0)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    Interlocked.Exchange(ref _glassCacheRetryPending, 0);
                    _ = RefreshGlassBackdropAsync();
                });
            }
            return;
        }
        _glass.PreventCapture = _snap.PreventCapture;
        bool captured = FloatScheduleMaterialApplier.NeedsDesktopCapture(_snap.Material)
            ? _glass.CaptureDesktop(hwnd, w, h)                 // Win10 桌面层：壁纸 + 图标，不排除自身
            : _glass.CaptureAndRefract(hwnd, w, h, _glassCornerPx);  // 液态玻璃：整屏折射
        if (!captured)
        {
            // 【必须自愈】抓帧会被拒（采样尺寸与窗口矩形不一致 / 区域越界 / 黑帧）→ 请 UI 线程重新同步采样参数。
            //   否则缓存尺寸一旦与窗口实际尺寸不符就会永久抓不到帧（背景冻结在旧画面上，且不会自行恢复）。
            RequestGlassParamResync();
            return;
        }
        Dispatcher.UIThread.Post(CommitGlassBackdrop, DispatcherPriority.Render);
    }

    long _glassParamResyncTick;   // 上次因抓帧被拒而回头同步采样参数的节拍（限频）

    /// <summary>【任意线程】请 UI 线程重新读一次采样参数（句柄 / 尺寸 / DPI / 圆角）并立刻补采一帧。</summary>
    void RequestGlassParamResync()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _glassParamResyncTick) < 300) return;   // 限频：持续拒帧时最多 300ms 一次
        Interlocked.Exchange(ref _glassParamResyncTick, now);
        if (Interlocked.Exchange(ref _glassCacheRetryPending, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _glassCacheRetryPending, 0);
            _ = RefreshGlassBackdropAsync();
        });
    }

    /// <summary>【UI 线程】只做换图：原位更新位图并就地换背景，绝不重建可视树。</summary>
    void CommitGlassBackdrop()
    {
        try
        {
            // 【采样闸门】隐藏 / 过渡动画期间抓到的帧一律作废（窗口正在屏幕外滑行，与最终位置无关），
            //   保留上一帧位置正确的折射内容，恢复显示稳定后重新采样覆盖。
            if (!_glassSampleAllowed) return;
            // 【尺寸校验】位图按采样时的物理尺寸生成、承载 Border 是 Stretch.Fill：
            // 卡片当前尺寸与之不一致（初始化布局未完成 / 拖动中尺寸变化）就会被硬拉伸 ——
            // 典型表现是"首次拖动出现极大的纵向拉伸"。不一致就丢弃本帧并刷新采样参数。
            var liveSize = _card.Bounds.Size;
            if (liveSize.Width >= 4 && liveSize.Height >= 4)
            {
                double liveSc = RenderScaling <= 0 ? 1.0 : RenderScaling;
                int liveW = (int)Math.Round(liveSize.Width * liveSc), liveH = (int)Math.Round(liveSize.Height * liveSc);
                if (liveW != _glassPxW || liveH != _glassPxH)
                {
                    _ = RefreshGlassBackdropAsync();
                    return;
                }
            }
            // 【直接换图，不再排队等渲染帧】采样已在后台线程完成，本回调以 Render 优先级投递
            // （渲染前执行）→ 本帧即被采纳；再经 pacer 排队只会平白多等一整帧（16.7~33ms）。
            _glass.Commit(); PingRenderKeepAlive();
            // 内容"有/无"翻转时重建一次模型：初始化时材质按"还没有折射内容"套的是近似路径，
            // 只有重建后 backdropIsRefracted 才会变 true（以前要等拖动触发才"加载满血"）。
            bool needApply = _glass.NeedsApply;
            if (_glass.HasContent != _glassContentPublished)
            {
                _glassContentPublished = _glass.HasContent;
                needApply = true;
            }
            if (needApply && _lastModel != null)
            {
                _glass.ClearNeedsApply();
                RenderModel(_lastModel);
            }
        }
        catch { }
    }

    // 启动兜底：跟随启停=开 时，若 60s 内始终没能建立连接并收到数据（宿主侧异常），自动退出，
    //  避免留下永久重连的"孤儿"悬浮窗进程（这类进程会与宿主侧重启逻辑互相干扰）。
    DispatcherTimer? _startupGuardTimer;
    void StartStartupGuard()
    {
        if (_startupGuardTimer != null) return;
        _startupGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _startupGuardTimer.Tick += (_, _) =>
        {
            StopStartupGuard();
            if (Program.FollowHostLifetime && !_firstDataReceived) CloseAndExit();
        };
        _startupGuardTimer.Start();
    }
    void StopStartupGuard()
    {
        try { _startupGuardTimer?.Stop(); } catch { }
        _startupGuardTimer = null;
    }

    void OnOpened(object? sender, EventArgs e)
    {
        var hwnd = Hwnd;
        if (hwnd != IntPtr.Zero)
        {
            try { FloatScheduleNative.SetWindowDpiAwarenessContext(hwnd, FloatScheduleNative.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }
            try { FloatScheduleNative.SetProcessDpiAwarenessContext(FloatScheduleNative.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }
        }
        ApplyExStylesSafe();
        // 合成背板的圆角裁剪使用物理像素：窗口显示后拿到真实 DPI，把 DIP 圆角换算后再写回平台选项
        // （OnOpened 早于首帧渲染，此时更新仍能作用到即将创建的模糊背板几何）。
        try
        {
            if (Program.Win32Options != null)
                Program.Win32Options.WinUICompositionBackdropCornerRadius =
                    (float)Math.Max(0, _snap.CornerRadius * Math.Max(0.1, RenderScaling));
        }
        catch { }
        // 【系统材质背板】DWM / 窗口着色 API 只接受真实 HWND：Show 出句柄后重放一次，
        //   否则首次创建窗口时（ApplySettings 早于 Show）云母/亚克力只能退回 Avalonia 自带透明级别。
        ApplyTransparency();
        ApplyPreventCapture();
        ApplyWindowLayer();
        ApplyClickThrough(force: true);
        ApplyHoverFade(force: true);
        StartOrStopHoverTimer();
        ReattachTopmostRefresh();
        ScheduleEdgeEval();
        PingRenderKeepAlive();   // 显示：画面刚变化，唤醒按需渲染保温
    }

    // ===================== 管道消息 =====================

    void OnPipeConnectedChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_pipe.Connected)
            {
                StopReconnectGuard();
                // 已连接但插件迟迟不发 Init（异常场景）→ 30s 兜底退出，避免孤儿隐藏窗口
                if (!_firstDataReceived) StartInitTimeoutGuard();
            }
            else if (_firstDataReceived)
            {
                // 断线：本地推进器（500ms 常驻）会在推送停更 6s 后自动接管，按本地时钟继续维护
                //   课表状态（换课 / 课间行 / 高亮 / 进度），因此这里无需额外切换显示模式。
                //   跟随启停=开 → 宿主多半已退出，加"60s 未重连即退出"兜底，避免变成僵尸；
                //   跟随启停=关 → 保持存活与自主推进，等待宿主重启后被 adopt。
                if (Program.FollowHostLifetime) StartReconnectGuard();
            }
        });
    }

    // 断线重连兜底（跟随启停=开）：60s 内未能重连成功则主动退出。
    DispatcherTimer? _reconnectGuardTimer;
    void StartReconnectGuard()
    {
        if (_reconnectGuardTimer != null) return;
        _reconnectGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _reconnectGuardTimer.Tick += (_, _) =>
        {
            StopReconnectGuard();
            if (!_pipe.Connected) CloseAndExit();
        };
        _reconnectGuardTimer.Start();
    }
    void StopReconnectGuard()
    {
        try { _reconnectGuardTimer?.Stop(); } catch { }
        _reconnectGuardTimer = null;
    }

    DispatcherTimer? _initGuardTimer;
    void StartInitTimeoutGuard()
    {
        if (_initGuardTimer != null) return;
        _initGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _initGuardTimer.Tick += (_, _) =>
        {
            StopInitTimeoutGuard();
            if (!_firstDataReceived) CloseAndExit();
        };
        _initGuardTimer.Start();
    }

    void StopInitTimeoutGuard()
    {
        try { _initGuardTimer?.Stop(); } catch { }
        _initGuardTimer = null;
    }

    void OnPipeMessage(FloatScheduleIpcMsgType type, System.Text.Json.JsonElement data)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                switch (type)
                {
                    case FloatScheduleIpcMsgType.Init:
                    {
                        var init = FloatScheduleIpc.Deserialize<FloatScheduleInitPayload>(data);
                        // 协议版本校验：插件被更新后（跟随启停=关 时旧子进程可能仍在运行并被 adopt），
                        //   新旧协议可能不兼容 —— 版本不匹配则主动退出，让插件启动与自身匹配的新版本实例，
                        //   避免"旧子进程接管新插件"造成的错乱。
                        if (init?.Settings != null && init.Settings.ProtocolVersion != FloatScheduleIpc.ProtocolVersion)
                        {
                            CloseAndExit(FloatScheduleIpc.ExitCodeSelfUpdate);
                            break;
                        }
                        // 自身构建指纹校验（自检"我是否已被新版插件淘汰"）：
                        //   插件下发它包内 exe 的内容指纹；与本进程启动瞬间采集的指纹不一致 ⇒ 运行中的是旧构建
                        //   （典型：插件更新后，跟随启停=关 时冻结存活的旧子进程被新宿主 adopt）
                        //   ⇒ 主动退出，让插件立刻用新构建重启一个新子进程；否则新功能/修复永远不会生效。
                        if (init?.Settings != null && !string.IsNullOrEmpty(init.Settings.ExeStamp))
                        {
                            var selfHash = Program.SelfExeHash;
                            if (!string.IsNullOrEmpty(selfHash) && selfHash != init.Settings.ExeStamp)
                            {
                                try
                                {
                                    Console.Error.WriteLine(
                                        "ATI.FloatSchedule self-update detected (running build is obsolete); " +
                                        "exiting with ExitCodeSelfUpdate so host restarts a fresh child");
                                }
                                catch { }
                                CloseAndExit(FloatScheduleIpc.ExitCodeSelfUpdate);
                                break;
                            }
                        }
                        if (init?.Settings != null) ApplySettings(init.Settings, isInit: true);
                        if (init?.Model != null) ApplyModel(init.Model);
                        if (!_firstDataReceived)
                        {
                            _firstDataReceived = true;
                            StopInitTimeoutGuard();
                            StopStartupGuard();
                            StopReconnectGuard();
                            if (EffectiveVisible) { try { Show(); } catch { } ApplyWindowLayer(); ArmPositionReportingAfterSettle(); PingRenderKeepAlive(); ResumeGlassSampling(); }
                            // 托盘图标（原生 Win32 实现，独立于本窗口，无需等待窗口就绪）
                            try { FloatScheduleApp.Self?.EnsureTrayIcon(); } catch { }
                        }
                        // 【修复：连接后插件显示 PID -1】Ready（PID 握手）必须**每次连接**都发，而不是只在首次收到数据时发：
                        //  本进程早于 ClassIsland 启动（跟随启停=关 时上一代子进程冻结存活 / 手动先开独立程序）时，
                        //  _firstDataReceived 可能已是 true（连过上一代宿主）→ 原先不再发 Ready →
                        //  新宿主的插件收不到 PID，状态栏显示"已连接 (PID -1)"。
                        try { _pipe.Send(FloatScheduleIpcMsgType.Ready, new FloatScheduleReadyPayload { Pid = Environment.ProcessId }); } catch { }
                        break;
                    }
                    case FloatScheduleIpcMsgType.Settings:
                    {
                        var s = FloatScheduleIpc.Deserialize<FloatScheduleWindowSettings>(data);
                        if (s != null) ApplySettings(s, isInit: false);
                        break;
                    }
                    case FloatScheduleIpcMsgType.Model:
                    {
                        var m = FloatScheduleIpc.Deserialize<FloatScheduleRenderModel>(data);
                        if (m != null) ApplyModel(m);
                        break;
                    }
                    case FloatScheduleIpcMsgType.Progress:
                    {
                        var p = FloatScheduleIpc.Deserialize<FloatScheduleProgressPayload>(data);
                        if (p != null) ApplyProgress(p.ClassRatio, p.BreakRatio);
                        break;
                    }
                    case FloatScheduleIpcMsgType.Visible:
                    {
                        var v = FloatScheduleIpc.Deserialize<FloatScheduleVisiblePayload>(data);
                        if (v != null) SetHostVisible(v.Visible);
                        break;
                    }
                    case FloatScheduleIpcMsgType.Shutdown:
                        CloseAndExit();
                        break;
                }
            }
            catch { /* 单条消息异常不致命 */ }
        });
    }

    /// <summary>关闭窗口并退出本进程。
    /// exitCode 默认 0；自检发现"已被新版插件淘汰"时传 <see cref="FloatScheduleIpc.ExitCodeSelfUpdate"/>，
    /// 宿主据此识别为计划内重启（不受"意外退出"限频约束）并立刻用新构建重启。</summary>
    void CloseAndExit(int exitCode = 0)
    {
        // 11.3 合成材质视觉必须在窗口句柄失效前卸载（宿主会按 --corner-radius 重启本进程）
        try { FloatScheduleWinUi11MaterialHost.Detach(); } catch { }
        StopRenderKeepAlive();
        try { _cts.Cancel(); } catch { }
        try { Close(); } catch { }
        Environment.Exit(exitCode);
    }

    /// <summary>用户从托盘图标选择"退出"。
    /// 必须先告知插件：否则插件会把这次退出当作"子进程意外退出"而自动重启（限频 3 次/30s），
    /// 用户会看到悬浮窗"关不掉"。插件收到 ExitRequested 后会关闭独立进程模式并回退到进程内渲染
    /// （悬浮课表继续显示，只是改由 ClassIsland 进程绘制），且停止跟踪本进程。
    /// 然后再退出本进程；即使插件无响应也会在 300ms 后自行退出，不留残留。</summary>
    public void RequestExitByUser()
    {
        // 幂等：菜单项的 Command 与 Click 都挂了（双保险），可能先后触发，这里只处理第一次。
        if (Interlocked.Exchange(ref _exitRequested, 1) != 0) return;
        try { _pipe.Send(FloatScheduleIpcMsgType.ExitRequested, null); } catch { }
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        t.Tick += (_, _) =>
        {
            try { t.Stop(); } catch { }
            CloseAndExit();
        };
        t.Start();
    }

    // ===================== 托盘菜单：其余命令统一交由插件执行 =====================
    //  打开设置页 / 高级外观 / 层级 / 复位 / 重启都必须走 ClassIsland 进程（设置持久化与页面导航在宿主内），
    //  子进程只负责把动作名经管道发过去，不自行改设置，避免两侧状态分叉。

    /// <summary>当前是否置顶（托盘菜单勾选态）。</summary>
    public bool IsTopmost => _snap.Layer == 1;

    /// <summary>是否被托盘菜单手动隐藏。</summary>
    public bool IsTrayHidden => _trayHidden;

    void SendTrayCommand(string action) =>
        _pipe.Send(FloatScheduleIpcMsgType.Command, new FloatScheduleCommandPayload { Action = action });

    public void RequestOpenSettings() => SendTrayCommand(FloatScheduleTrayCommand.OpenSettings);

    public void RequestOpenAdvancedSettings() => SendTrayCommand(FloatScheduleTrayCommand.OpenAdvancedSettings);

    public void RequestSetLayerTopmost() => SendTrayCommand(FloatScheduleTrayCommand.SetLayerTopmost);

    public void RequestSetLayerBottom() => SendTrayCommand(FloatScheduleTrayCommand.SetLayerBottom);

    public void RequestResetWindow() => SendTrayCommand(FloatScheduleTrayCommand.ResetWindow);

    public void RequestRestart() => SendTrayCommand(FloatScheduleTrayCommand.Restart);

    /// <summary>托盘"隐藏悬浮窗/显示悬浮窗"：切到 UI 线程改可见性。</summary>
    public void ToggleTrayHidden() => Dispatcher.UIThread.Post(() => SetTrayHidden(!_trayHidden));

    // ===================== 数据应用 =====================

    void ApplyModel(FloatScheduleRenderModel model)
    {
        _lastModel = model;
        _modelUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();   // 刷新"数据新鲜度"
        // 宿主推送到达 → 交回推送驱动：重置本地推进已应用状态，避免与推送结果互相覆盖
        _localClassIndex = int.MinValue;
        _localBreakStart = -1;
        RenderModel(model);
    }

    void ApplyProgress(double classRatio, double breakRatio)
    {
        if (_refs == null) return;
        bool changed = Math.Abs(classRatio - _lastClassRatio) > 0.0005 || Math.Abs(breakRatio - _lastBreakRatio) > 0.0005;
        _lastClassRatio = classRatio;
        _lastBreakRatio = breakRatio;
        FloatScheduleRenderer.ApplyProgressRatio(_refs.ClassProgressHost, _refs.ClassProgressIndicator, classRatio);
        FloatScheduleRenderer.ApplyProgressRatio(_refs.BreakProgressHost, _refs.BreakProgressIndicator, breakRatio);
        if (changed) PingRenderKeepAlive();   // 进度真的变了（画面变化）才唤醒渲染
    }

    double _lastClassRatio, _lastBreakRatio;

    void ApplySettings(FloatScheduleWindowSettings s, bool isInit)
    {
        var prev = _snap;
        _snap = s;
        // 【空窗期占位】快照带回"上次退出时的卡片尺寸"→ 同步占位块大小与配色（模型已到时零开销返回）
        UpdateLoadingPlaceholderVisual();
        // 离开抓屏材质 → 归还排除捕获（对齐 cf78b44）；离开 Win10 桌面层材质 → 释放桌面缓存。
        if (s.Material != 3) _glass.ReleaseCaptureExclusion();
        if (!FloatScheduleMaterialApplier.NeedsDesktopCapture(s.Material)) _glass.ResetDesktopCache();
        Program.FollowHostLifetime = s.FollowHostLifetime;   // 热更新（看门狗触发时读最新值）

        // 【修复：重启时位置被重置（根因一）】必须在**第一次收到任意设置快照**时应用位置，
        //  而不是只在 Init 里应用：插件启动时子进程可能先于设置快照建立连接（Init 的 Settings 为 null），
        //  此时若跳过应用，窗口会用平台默认位置显示，并把该默认位置回报给插件 → 覆盖掉存档位置。
        //  后续 Connected 事件补发的 Settings 消息携带同样的位置，在这里补应用即可纠正。
        if (!_initialPositionApplied)
        {
            try { Position = new PixelPoint(s.PositionX, s.PositionY); } catch { }
            _initialPositionApplied = true;
        }
        // 【复位窗口】插件设置页"复位窗口" → 复位计数随快照下发：强制放回插件下发的存档位置（默认 100,100），
        //  并退出贴边停靠状态（否则贴边逻辑会按"已停靠"把窗口再次滑回屏幕边缘，复位无效）。
        else if (prev.PositionResetStamp != s.PositionResetStamp)
        {
            try
            {
                if (_edgeHiddenAv || _edgeAnimating || _edgeDockedAv)
                {
                    _edgeAnimating = false;
                    _edgeHiddenAv = false;
                    _edgeDockedAv = false;
                    StopEdgeSlideTimer();
                    try { _edgeEvalCts?.Cancel(); } catch { }
                    try { _edgeSlideOutDelayCts?.Cancel(); } catch { }
                    _edgeSlideOutPending = false;
                }
                Position = new PixelPoint(s.PositionX, s.PositionY);
                ScheduleEdgeEval();     // 按默认位置重新评估贴边（默认位置不在边缘，不会再次隐藏）
            }
            catch { }
        }

        ApplyExStylesSafe();
        ApplyClickThrough(force: true);
        ApplyPreventCapture();
        ApplyWindowLayer();
        // 【置顶/置底切换】两条基准矩形（物理边界 / 工作区）相差一条任务栏厚度 → 重新锚定贴边位置
        //  （Init 的首个快照不做：此时窗口刚按存档位摆放、尚未布局，尺寸查不到，钳制没有意义）
        if (!isInit && prev.Layer != s.Layer) ReanchorEdgeOnLayerChange();
        ReattachTopmostRefresh();

        if (prev.RandomTitle != s.RandomTitle || prev.RandomTitleEnhanced != s.RandomTitleEnhanced || isInit)
        {
            ApplyRandomTitle();
            StartOrStopRandomTitleTimer();
        }
        if (prev.HoverFade != s.HoverFade || prev.HoverFadeReverse != s.HoverFadeReverse)
            ApplyHoverFade(force: true);
        StartOrStopHoverTimer();
        if (!s.EdgeHide) DisableEdgeHide();
        else if (prev.EdgeHideDelay != s.EdgeHideDelay) ScheduleEdgeEval();

        // 高级外观：材质/圆角/边距/强度/图片/主题变化 → 用最近模型重渲染卡片（即时生效，无需新数据）
        if (isInit || prev.Material != s.Material || prev.CornerRadius != s.CornerRadius
            || prev.MaterialIntensity != s.MaterialIntensity || prev.CustomBackgroundPath != s.CustomBackgroundPath
            || prev.MarginTop != s.MarginTop || prev.MarginBottom != s.MarginBottom
            || prev.MarginLeft != s.MarginLeft || prev.MarginRight != s.MarginRight
            || prev.DarkTheme != s.DarkTheme || prev.TintArgb != s.TintArgb)
        {
            ApplyTransparency();   // 材质联动窗口系统背板（云母 / 亚克力，深浅主题变体随 DarkTheme）
            if (_lastModel != null) { try { RenderModel(_lastModel); } catch { } }
        }
        PingRenderKeepAlive();   // 设置快照应用后画面可能变化（位置/透明度/材质/边距）
    }

    /// <summary>
    /// 高级外观：按当前材质联动窗口透明级别 + 应用系统材质背板。
    /// 云母(1) / 亚克力(2) 由 <see cref="FloatScheduleNativeBackdrop"/> 直接调用系统 API：
    ///   Win11 → DWM 系统背板（云母 / 桌面亚克力，深浅主题 + 圆角同步）；
    ///   Win10 → 不申请系统材质背板（会盖掉桌面壁纸，Issue #14），保持纯 Transparent，
    ///           背景由卡片层 backdropLayer 画刷链路（抓桌面层 + BuildMica/BuildAcrylic + BlurEffect）绘制。
    ///   原生调用成功时窗口保持纯 Transparent（Avalonia 不再绘制自己的模糊层）；失败才回退 Avalonia 透明级别。
    /// 液态玻璃(3) 刻意保持纯 Transparent（Apple 取向"折射而非模糊"，背景保持清晰）；其余同样纯 Transparent。
    /// </summary>
    void ApplyTransparency()
    {
        try
        {
            // 云母/亚克力的深浅变体跟随窗口主题：先对齐主题再设材质，
            // 否则强制深色的悬浮窗始终套浅色背板（整块发灰的浅色板）。
            var theme = _snap.DarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
            if (RequestedThemeVariant != theme) RequestedThemeVariant = theme;
            int mode = FloatScheduleMaterialApplier.ResolveOsMaterial(_snap.Material);
            bool sysBackdrop = mode == 1 || mode == 2;
            // Issue #14：Win10 云母/亚克力不申请任何系统材质背板——保持纯透明，背景由卡片层
            //   backdropLayer 画刷链路（抓桌面层 + BuildMica/BuildAcrylic + BlurEffect）绘制。
            bool desktopCapture = FloatScheduleMaterialApplier.NeedsDesktopCapture(_snap.Material);
            // 云母/亚克力背板的裁剪半径在子进程启动时由 --corner-radius 固定（合成背板只在创建时读取一次），
            // 运行中无法热改。半径设置变化（或 adopt 到旧进程）→ 主动退出，让宿主用新半径重启子进程。
            // 桌面层材质不走系统背板（圆角由卡片 Border 裁剪），无需因半径重启。
            if (sysBackdrop && !desktopCapture &&
                Math.Abs(_snap.CornerRadius - Program.BackdropCornerRadius) > 0.01)
            {
                CloseAndExit(FloatScheduleIpc.ExitCodeSelfUpdate);
                return;
            }
            // 【原生系统材质背板】句柄为 0（尚未 Show）时先按原生背板预留透明级别（避免 Avalonia 先画一层模糊层），
            // Show 后由 OnOpened 重放一次；若届时系统 API 仍不可用则回退 Avalonia 自带透明级别。
            var hwnd = Hwnd;
            bool materialPath = !desktopCapture && sysBackdrop && FloatScheduleMaterialApplier.PrefersNativeCompositionMaterial(mode)
                && (FloatScheduleMaterialApplier.MaterialAttached || FloatScheduleMaterialApplier.StartupMaterialPending);
            // 【幂等】重绘很频繁，但 DWM 背板 / 窗口着色 API 与 TransparencyLevelHint 每次设置都会触发系统重新合成
            //   （表现为固定周期闪烁）→ 输入未变直接跳过。
            var sig = (hwnd, mode, _snap.DarkTheme, materialPath, desktopCapture, materialPath ? 0u : _snap.TintArgb,
                Math.Round(_snap.MaterialIntensity, 3), Math.Round(_snap.CornerRadius, 3));
            if (_backdropSig == sig) return;
            _backdropSig = sig;
            if (desktopCapture)
            {
                // 清掉残留系统背板，保持纯透明（若落到 Avalonia Mica/AcrylicBlur 会盖掉桌面壁纸）。
                FloatScheduleNativeBackdrop.Apply(hwnd, 0, _snap.DarkTheme, 0, 0, 0);
                TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None };
                return;
            }
            // 【对齐 ClassIsland】云母/亚克力优先复用宿主同款 CompositionMaterial.Avalonia：
            //   该库自行打开 DWMWA_USE_HOSTBACKDROPBRUSH 并注入合成笔刷，不能再叠 DWM 系统背板 / 窗口级亚克力。
            if (materialPath)
            {
                FloatScheduleNativeBackdrop.Apply(hwnd, 0, _snap.DarkTheme, 0, 0, 0);   // 清掉上一次残留的系统背板
                TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None };
                return;
            }
            int native = FloatScheduleNativeBackdrop.Apply(hwnd, mode, _snap.DarkTheme, _snap.TintArgb,
                _snap.MaterialIntensity, _snap.CornerRadius);
            bool nativeMode = native != 0
                || (sysBackdrop && hwnd == IntPtr.Zero && FloatScheduleNativeBackdrop.SupportsThisSystem);
            TransparencyLevelHint = nativeMode
                ? new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None }
                : mode switch
                {
                    // 云母：Avalonia 合成背板（兜底路径，仅系统背板 API 不可用时）
                    1 => new[] { WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None },
                    2 => new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None },
                    _ => new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None },
                };
        }
        catch { }
    }

    void SetHostVisible(bool visible)
    {
        if (_hostVisible == visible) return;
        _hostVisible = visible;
        ApplyEffectiveVisibility();
    }

    /// <summary>托盘菜单"隐藏悬浮窗/显示悬浮窗"（仅影响本进程窗口，不改变插件设置）。</summary>
    void SetTrayHidden(bool hidden)
    {
        if (_trayHidden == hidden) return;
        _trayHidden = hidden;
        ApplyEffectiveVisibility();
    }

    /// <summary>最终可见性 = 宿主隐藏规则判定 && 未被托盘手动隐藏。</summary>
    bool EffectiveVisible => _hostVisible && !_trayHidden;

    void ApplyEffectiveVisibility()
    {
        if (!_firstDataReceived) return;
        try
        {
            if (EffectiveVisible)
            {
                // 入场：窗口先以"完全移出 + 透明"状态显示，再滑入 + 淡入
                if (!StartHideShow(false))
                {
                    Show();
                    ResumeGlassSampling();   // 无过渡动画：直接放行采样
                }
                ApplyWindowLayer();
                ArmPositionReportingAfterSettle();
            }
            else
            {
                // 退场：播内容位移 + 淡化的过渡动画，动画结束后才真正 Hide()
                if (!StartHideShow(true))
                {
                    // 取不到几何时的回退：先恢复到贴边前位置再隐藏，避免恢复时闪现
                    try { if (_edgeHiddenAv) Position = _edgeDockedPosAv; } catch { }
                    _glassSampleAllowed = false;   // 窗口不可见：停止液态玻璃采样
                    Hide();
                    StopRenderKeepAlive();
                }
            }
        }
        catch { }
    }

    /// <summary>放行液态玻璃背景采样，并在窗口已可见时立刻补采一帧
    /// （宿主要求显示 / 隐藏·显示过渡动画结束后调用；过渡期间窗口在屏幕外，抓到的帧不可用）。</summary>
    void ResumeGlassSampling()
    {
        _glassSampleAllowed = true;
        if (!IsCapturedBackdropMat(_snap.Material) || !EffectiveVisible || !IsVisible) return;
        // 【作废旧帧】隐藏期间卡片尺寸/位置可能都变过，恢复显示前那一帧折射内容不再可信（放大 / 错位 / 黑块）。
        //   先作废并立刻换回近似玻璃层，等第一帧新采样提交后由"内容有/无翻转"机制自动重套满血折射。
        _glass.InvalidateContent();
        _glassContentPublished = false;
        if (_lastModel != null) RenderModel(_lastModel);
        // 【立刻重置捕获排除】隐藏-显示后 DWM 侧的捕获亲和性会失效（抓到整块纯黑，要等兜底逻辑才恢复）。
        //   先主动归还，下一帧抓帧会重新设置，恢复显示后第一帧即可拿到干净画面。
        _glass.ReleaseCaptureExclusion();
        _ = RefreshGlassBackdropAsync();
    }

    // ===================== 隐藏/显示过渡动画（对齐 ClassIsland 主界面 MainWindow.VisibilityAnimation） =====================
    //  对齐 ClassIsland 的部分：250ms；入场 cubic-bezier(0.25,1,0.5,1)（减速）、出场 cubic-bezier(0.4,0,1,1)（加速）；
    //  内容透明度同时 0↔1；动画结束后才 Hide()；打断时从当前进度向新目标补间（隐式动画语义），不会漂移或抽动。
    //  运动方式（本插件差异）：**窗口整体向上滑到屏幕顶端之外**，而不是仅在窗口内平移内容——
    //  窗口会把内容裁剪在自身边界内，只平移内容只会"原地消失"，无法产生"滑到屏幕顶端再滑出"的效果。
    static readonly TimeSpan HideShowDuration = TimeSpan.FromMilliseconds(250);
    static readonly Easing HideShowEntranceEasing = Easing.Parse("0.25, 1, 0.5, 1");
    static readonly Easing HideShowExitEasing = Easing.Parse("0.4, 0, 1, 1");
    const double HideShowDistanceExtra = 1.0;
    bool _hideAnimActive;
    bool _hideAnimTargetHidden;
    bool _hiddenByAnim;
    double _hideAnimProgress;
    double _hideAnimFrom;
    double _hideAnimTarget;
    long _hideAnimStartTicks;
    int _hideAnimDurationMs;
    Easing? _hideAnimEasing;
    Vector _hideAnimDelta;                    // 完全滑出屏幕顶端所需的 Y 位移增量（负值）
    PixelPoint? _hideAnimBasePos;             // 本次过渡的基准位置（用户放置位）
    DispatcherTimer? _hideAnimTimer;

    /// <summary>
    /// 计算"完全滑出屏幕顶端"所需的窗口 Y 位移增量：
    /// 目标 Y = 工作区上边缘 − 内容高度 − 1（即内容底边刚好越过屏幕顶端）。
    /// 之所以移动**窗口**而不是只移动内容：窗口会把内容裁剪在自身边界内，
    /// 只平移内容只会"原地消失"，无法产生"滑到屏幕顶端再滑出"的效果。
    /// </summary>
    bool TryResolveHideShowDelta(out Vector delta)
    {
        delta = default;
        var waResolved = ResolveEdgeWorkArea();
        if (waResolved is not { } wa) return false;
        if (!TryGetWindowDeviceSize(out int w, out int h)) return false;

        double targetY = wa.Y - h - HideShowDistanceExtra;
        delta = new Vector(0, targetY - Position.Y);
        return true;
    }

    /// <summary>按进度 p（0=完全可见，1=完全滑出屏幕顶端）应用窗口位移与内容透明度。</summary>
    void ApplyHideShowProgress(double p)
    {
        try
        {
            if (_hideAnimBasePos is { } basePos)
            {
                var hp = new PixelPoint(basePos.X, (int)Math.Round(basePos.Y + _hideAnimDelta.Y * p));
                Position = hp;
            }
        }
        catch { }
        try { _card.Opacity = 1 - p; } catch { }
    }

    /// <summary>
    /// 过渡动画期间禁止窗口交互（拖动/点击）：动画中窗口会滑到屏幕顶端之外，
    /// 此时若允许拖拽会与动画争夺位置，并可能把屏幕外的坐标当成用户位置上报给插件（位置异常）。
    /// </summary>
    void SuppressInteraction()
    {
        try { _card.IsHitTestVisible = false; } catch { }
    }

    /// <summary>过渡动画结束后按"点击穿透"设置恢复交互（穿透开启时仍不可交互）。</summary>
    void RestoreInteraction()
    {
        try { _card.IsHitTestVisible = !_snap.ClickThrough; } catch { }
    }

    /// <summary>
    /// 开始 / 改向"隐藏或显示"过渡动画（250ms + ClassIsland 的两条贝塞尔缓动，透明度同时 0↔1）。
    /// hidden=true → 退场：窗口整体向上滑到屏幕顶端之外，动画结束后 Hide()；
    /// hidden=false → 入场：窗口先以"完全滑出 + 透明"状态显示，再滑回用户放置位并淡入（避免闪出一帧完整内容）。
    /// 动画进行中再次调用表示"改向"：从当前进度向新目标补间，不跳变（等价于 ClassIsland 的隐式动画）。
    /// 返回 false 表示取不到几何，调用方回退为即时 Hide/Show。
    /// </summary>
    bool StartHideShow(bool hidden)
    {
        try
        {
            // 【液态玻璃采样闸门】过渡期间窗口会滑到屏幕顶端之外，抓到的帧不可用（越界部分为纯黑）。
            //   先关闸，滑入完成后再放行（见 FinishHideShow）。
            _glassSampleAllowed = false;
            if (!_hideAnimActive)
            {
                // 新的一次过渡：先确定基准位置（用户放置位）与"完全滑出屏幕顶端"的位移量
                if (!hidden && !IsVisible)
                {
                    // 入场且窗口当前不可见：先恢复到用户位置（贴边隐藏态下当前位是隐藏位）
                    try
                    {
                        if (_edgeHiddenAv)
                        {
                            Position = _edgeDockedPosAv;
                            _edgeHiddenAv = false;
                        }
                    }
                    catch { }
                    try { _edgeSlideOutDelayCts?.Cancel(); } catch { }
                    _edgeSlideOutPending = false;
                }
                _hideAnimBasePos = Position;
                if (!TryResolveHideShowDelta(out var delta)) { RestoreInteraction(); return false; }
                _hideAnimDelta = delta;
                SuppressInteraction();   // 动画期间禁止交互，避免与动画争夺位置

                if (!hidden)
                {
                    // 入场：先落到"完全滑出 + 透明"状态再显示，避免先闪出一帧完整内容
                    _hideAnimProgress = 1;
                    ApplyHideShowProgress(1);
                    Show();
                }
                else
                {
                    _hideAnimProgress = 0;
                }
            }
            else if (TryResolveHideShowDelta(out var deltaNow))
            {
                // 改向：基准与位移量沿用本次过渡，只更新目标（几何可能已变化，同步刷新位移量）
                _hideAnimDelta = deltaNow;
            }

            _hideAnimFrom = _hideAnimProgress;
            _hideAnimTargetHidden = hidden;
            _hideAnimTarget = hidden ? 1 : 0;
            _hideAnimDurationMs = (int)HideShowDuration.TotalMilliseconds;
            _hideAnimEasing = hidden ? HideShowExitEasing : HideShowEntranceEasing;
            _hideAnimStartTicks = Environment.TickCount64;
            _hideAnimActive = true;
            _hideAnimTimer ??= new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(1) };
            _hideAnimTimer.Tick -= HideShowTimer_Tick;
            _hideAnimTimer.Tick += HideShowTimer_Tick;
            _hideAnimTimer.Start();
            return true;
        }
        catch
        {
            _hideAnimActive = false;
            RestoreInteraction();
            return false;
        }
    }

    void HideShowTimer_Tick(object? sender, EventArgs e)
    {
        try
        {
            double u = (Environment.TickCount64 - _hideAnimStartTicks) / (double)_hideAnimDurationMs;
            if (u >= 1.0)
            {
                FinishHideShow();
                return;
            }
            double eased = _hideAnimEasing?.Ease(u) ?? u;
            _hideAnimProgress = _hideAnimFrom + (_hideAnimTarget - _hideAnimFrom) * eased;
            ApplyHideShowProgress(_hideAnimProgress);
            PingRenderKeepAlive();   // 过渡动画：内容透明度/位置在变
        }
        catch
        {
            try { FinishHideShow(); } catch { }
        }
    }

    /// <summary>
    /// 过渡动画完成：落到目标进度。目标是隐藏 → 标记隐藏态、Hide()，并把窗口位置复位到用户放置位、
    /// 内容复位为"完全可见"（此时窗口不可见，不会闪出；下次入场再从"完全滑出"状态滑回）。
    /// 目标是显示 → 清除隐藏态。全程保持"动画进行中"标志，避免复位过程中的位置变化被上报持久化。
    /// </summary>
    void FinishHideShow()
    {
        StopHideShowTimer();
        if (!_hideAnimActive) return;
        _hideAnimProgress = _hideAnimTarget;
        ApplyHideShowProgress(_hideAnimProgress);
        if (_hideAnimTargetHidden)
        {
            _hiddenByAnim = true;
            // 贴边滑出态下窗口停在"贴边位"，隐藏期间尺寸自愈会依据旧标记把它挪回屏外 → 下次显示落在屏外。
            //  这里复位"已滑出"标记（保留贴边记录），显示后由贴边状态机按原延迟重新滑出。
            if (_edgeDockedAv)
            {
                _edgeHiddenAv = false;
                _edgeHoverTicks = 0;
                _edgeHoverLastIn = false;
                try { _edgeSlideOutDelayCts?.Cancel(); } catch { }
                _edgeSlideOutPending = false;
            }
            try { Hide(); } catch { }
            StopRenderKeepAlive();   // 窗口隐藏：停止渲染帧保温（重新显示时再挂上）
            // 隐藏后再复位：窗口位置回到用户放置位、内容恢复完全可见、进度归零
            //（必须仍在"动画进行中"标志下执行，否则位置变化会被上报给插件持久化）
            _hideAnimProgress = 0;
            try
            {
                if (_hideAnimBasePos is { } basePos) Position = basePos;
            }
            catch { }
            try { _card.Opacity = 1; } catch { }
        }
        else
        {
            _hiddenByAnim = false;
            RestoreInteraction();   // 动画结束：按点击穿透设置恢复交互
            ResumeGlassSampling();  // 已滑回用户放置位：放行采样并立刻补采一帧
        }
        _hideAnimActive = false;
    }

    /// <summary>取消过渡动画并让窗口立即回到用户放置位的"完全可见"状态（用户开始拖动）。幂等。</summary>
    void CancelHideShow()
    {
        // 【根因修复：拖动按下瞬间瞬移】旧实现无条件 `Position = _hideAnimBasePos`。
        //   而 _hideAnimBasePos 只在"开始一次过渡"时记录（用户放置位），此后用户拖动窗口**不会**更新它，
        //   于是下一次按下会把窗口整块搬回"上一次过渡前的旧位置"——诊断日志完全吻合：
        //   按下后 15ms 内 left 1458→2121、top 15→0，窗口宽高不变、光标一动没动。
        //   而拖动入口本身已排除动画中（_hideAnimActive 时按下直接 return），
        //   所以"还原基准位"只有在动画确实在跑时才该发生；没动画时只把基准位同步到当前位置（不移动窗口）。
        bool animating = _hideAnimActive;
        StopHideShowTimer();
        _hiddenByAnim = false;
        _hideAnimProgress = 0;
        try
        {
            if (animating)
            {
                if (_hideAnimBasePos is { } basePos) Position = basePos;
            }
            else
            {
                _hideAnimBasePos = Position;   // 只更新记录，不移动窗口
            }
        }
        catch { }
        try { _card.Opacity = 1; } catch { }
        _hideAnimActive = false;
        RestoreInteraction();
        if (animating) ResumeGlassSampling();   // 过渡被打断回到完全可见：重新放行液态玻璃采样
    }

    void StopHideShowTimer()
    {
        try { if (_hideAnimTimer != null && _hideAnimTimer.IsEnabled) _hideAnimTimer.Stop(); } catch { }
    }

    // ===================== 层级（置顶/置底 + 竞争防护，对齐 ApplyWindowLayer） =====================

    bool _suppressTopmostRefresh;
    long _lastOpportunisticPushTick;
    bool _bottomContentionYielded;
    readonly Queue<long> _opportunisticPushTicks = new();
    const int OpportunisticBottomMinIntervalMs = 1500;
    const int BottomContentionPushThreshold = 4;
    static readonly TimeSpan BottomContentionWindow = TimeSpan.FromSeconds(10);

    void ApplyWindowLayer(bool opportunistic = false)
    {
        if (_suppressTopmostRefresh) return;
        var hwnd = Hwnd;
        if (hwnd == IntPtr.Zero) { try { Topmost = _snap.Layer == 1; } catch { } return; }
        try
        {
            ApplyExStylesSafe();
            if (_snap.Layer == 1)   // Topmost
            {
                bool needTop = true;
                try { needTop = FloatScheduleNative.GetWindow(hwnd, FloatScheduleNative.GW_HWNDFIRST) != hwnd; } catch { }
                if (needTop)
                    FloatScheduleNative.SetWindowPos(hwnd, FloatScheduleNative.HWND_TOPMOST, 0, 0, 0, 0,
                        FloatScheduleNative.SWP_NOMOVE | FloatScheduleNative.SWP_NOSIZE | FloatScheduleNative.SWP_NOACTIVATE |
                        FloatScheduleNative.SWP_NOSENDCHANGING | FloatScheduleNative.SWP_NOOWNERZORDER);
            }
            else
            {
                bool needBottom = FloatScheduleNative.IsRaisedAboveForeignWindow(hwnd);
                if (needBottom && (!opportunistic || AllowOpportunisticBottomPush()))
                    FloatScheduleNative.SetWindowPos(hwnd, FloatScheduleNative.HWND_BOTTOM, 0, 0, 0, 0,
                        FloatScheduleNative.SWP_NOMOVE | FloatScheduleNative.SWP_NOSIZE | FloatScheduleNative.SWP_NOACTIVATE |
                        FloatScheduleNative.SWP_NOSENDCHANGING | FloatScheduleNative.SWP_NOOWNERZORDER);
            }
        }
        catch { }
    }

    bool AllowOpportunisticBottomPush()
    {
        if (_bottomContentionYielded) return false;
        var now = Environment.TickCount64;
        if (now - _lastOpportunisticPushTick < OpportunisticBottomMinIntervalMs) return false;
        _lastOpportunisticPushTick = now;
        _opportunisticPushTicks.Enqueue(now);
        var windowMs = (long)BottomContentionWindow.TotalMilliseconds;
        while (_opportunisticPushTicks.Count > 0 && now - _opportunisticPushTicks.Peek() > windowMs)
            _opportunisticPushTicks.Dequeue();
        if (_opportunisticPushTicks.Count >= BottomContentionPushThreshold)
        {
            _bottomContentionYielded = true;
            _opportunisticPushTicks.Clear();
        }
        return true;
    }

    // 层级重设触发源：Mode 2/3/4 = 50ms/1ms/2s 定时器；Mode 0/1（依赖宿主事件/子类化）退化为 50ms 定时器
    //（z-order 条件断言保证稳态零 SetWindowPos → 无闪烁，行为等价）。
    DispatcherTimer? _topmostRefreshTimer;
    void ReattachTopmostRefresh()
    {
        try
        {
            var intervalMs = _snap.TopmostRefreshMode switch
            {
                3 => 1,
                4 => 2000,
                _ => 50,
            };
            if (_topmostRefreshTimer == null)
            {
                _topmostRefreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(intervalMs) };
                _topmostRefreshTimer.Tick += (_, _) => ApplyWindowLayer(opportunistic: true);
            }
            else _topmostRefreshTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);
            if (!_topmostRefreshTimer.IsEnabled) _topmostRefreshTimer.Start();
        }
        catch { }
    }

    // ===================== 扩展样式 / 点击穿透 / 防截图 =====================

    void ApplyExStylesSafe()
    {
        var hwnd = Hwnd;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int current = (int)(long)FloatScheduleNative.GetWindowLong(hwnd, FloatScheduleNative.GWL_EXSTYLE);
            int target = FloatScheduleNative.ComputeDesiredExStyle(current, _snap.ClickThrough, _snap.PreventCapture, _snap.Layer,
                FloatScheduleMaterialApplier.SupportsSystemBackdrop(_snap.Material)
                && FloatScheduleNativeBackdrop.SupportsThisSystem
                && !(FloatScheduleMaterialApplier.PrefersNativeCompositionMaterial(_snap.Material)
                     && (FloatScheduleMaterialApplier.MaterialAttached || FloatScheduleMaterialApplier.StartupMaterialPending)));
            FloatScheduleNative.ApplyExStyles(hwnd, target);
        }
        catch { }
    }

    bool _lastAppliedClickThrough;
    void ApplyClickThrough(bool force = false)
    {
        var hwnd = Hwnd;
        if (hwnd == IntPtr.Zero) return;
        bool through = _snap.ClickThrough;
        if (!force && _lastAppliedClickThrough == through) return;
        _lastAppliedClickThrough = through;
        try
        {
            // 统一由 ComputeDesiredExStyle 收敛全部扩展样式位（TRANSPARENT 必须与 LAYERED 同存）。
            // 注意：不要在此调用 SetLayeredWindowAttributes——Win8.x 上会使悬浮窗完全不可见
            //  （原因见 FloatScheduleNative.ApplyExStyles 注释，对齐主项目 ApplyClickThrough）。
            ApplyExStylesSafe();
            if (through && FloatScheduleNative.GetForegroundWindow() == hwnd)
            {
                // 若本窗口当前是前台窗口，把焦点交给 z-order 下方第一个可见窗口（对齐 ClassIsland）
                FloatScheduleNative.MoveFocusToWindowBehind(hwnd);
            }
        }
        catch { }
        try { _card.IsHitTestVisible = !through && !_hideAnimActive; } catch { }   // 过渡动画期间保持不可交互
    }

    void ApplyPreventCapture()
    {
        var hwnd = Hwnd;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            // 方案2 采样期间玻璃会持续持有"排除捕获"；用户防截图关闭时不要去抢它（否则会周期性闪黑）。
            if (!_snap.PreventCapture && _glass.IsCaptureExclusionActive) return;
            // 先归还液态玻璃采样期间的临时排除，再按用户设置写亲和性（避免把用户新开的"防截图"覆盖掉）。
            _glass.ReleaseCaptureExclusion();
            // 捕获亲和性：方案2 采样期间临时排除自身（不支持截图）；方案1 不排除（支持截图）。
            // 用户的"防截图"设置始终优先。
            if (_snap.PreventCapture)
            {
                if (!FloatScheduleNative.SetWindowDisplayAffinity(hwnd, FloatScheduleNative.WDA_EXCLUDEFROMCAPTURE))
                    FloatScheduleNative.SetWindowDisplayAffinity(hwnd, FloatScheduleNative.WDA_MONITOR);
            }
            else FloatScheduleNative.SetWindowDisplayAffinity(hwnd, FloatScheduleNative.WDA_NONE);
        }
        catch { }
    }

    // ===================== 随机标题 =====================

    static string GetRandomTitleString()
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

    void ApplyRandomTitle()
    {
        try { Title = _snap.RandomTitle ? GetRandomTitleString() : DefaultTitle; } catch { }
    }

    DispatcherTimer? _randomTitleTimer;
    void StartOrStopRandomTitleTimer()
    {
        var shouldRun = _snap.RandomTitle && _snap.RandomTitleEnhanced;
        try
        {
            if (shouldRun)
            {
                _randomTitleTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
                _randomTitleTimer.Tick -= RandomTitleTick;
                _randomTitleTimer.Tick += RandomTitleTick;
                if (!_randomTitleTimer.IsEnabled) _randomTitleTimer.Start();
            }
            else _randomTitleTimer?.Stop();
        }
        catch { }
    }
    void RandomTitleTick(object? sender, EventArgs e) => ApplyRandomTitle();

    // ===================== 拖拽（统一指针事件模型，对齐主项目语义） =====================

    bool _dragActive;
    IPointer? _dragPointer;
    PixelPoint _dragStartScreenPx;
    PixelPoint _dragStartWindowPx;
    long _lastDragMoveTs;   // 上次实际提交位置的 Stopwatch 时间戳（高精度，见 PointerMoved 注释）
    double _dragThrottleMs = 1000.0 / 60.0 * 0.5;   // 位置提交节流阈值（显示帧间隔的一半；60Hz→8.3ms，高刷按刷新率）
    PixelRect? _dragScreenBounds;                  // 间隔计算所依据的屏幕（换屏时重算刷新率）
    // ===== 果冻效果（仅液态玻璃材质：拖动时横向拉伸 / 纵向压缩，松手欠阻尼弹簧回弹）=====
    // 形变数学在 FloatScheduleJelly（共享层），这里只负责把 ScaleTransform 写回卡片；
    // 弹簧由 144Hz 的 DispatcherTimer 驱动（RenderTransform 只走合成层，不触发布局）。
    readonly FloatScheduleJelly _jelly = new();
    readonly ScaleTransform _jellyScale = new(1, 1);
    bool _jellyEnabled;
    long _jellyLastTs;               // 上次采样时间（Stopwatch 时间戳）
    DispatcherTimer? _jellyTimer;

    PixelPoint _dragPendingPos;
    bool _dragPendingValid;
    SizeToContent _preDragSizeMode;

    // ===== 【果冻：窗口尺寸跟随形变】=====
    // 旧做法是"窗口尺寸固定 + 只缩放内容"：拉伸时内容被窗口裁掉、压缩（过冲）时底部露出没有折射的空白。
    // 新做法是让整块玻璃（折射层/圆角/描边）一起变形：起拖时冻结内容尺寸作为基准，每帧按量化比例改窗口尺寸。
    Size _jellyBaseDip;                              // 基准窗口客户区尺寸（DIP，同时也是冻结后的内容尺寸）
    PixelPoint _jellyAnchorPx;                       // 与"比例=1"对应的窗口左上角（形变绕它做中心锚定）
    double _jellyAppliedSx = 1, _jellyAppliedSy = 1; // 已落到窗口上的量化比例（避免每帧改尺寸重建采样缓冲）
    PixelPoint _jellyAppliedPos;                     // 已应用的窗口位置（同值不重复写）
    bool _jellyAppliedPosValid;
    bool _jellySizing;                               // 是否处于"窗口跟随形变"状态（含松手回弹）
    double _jellyPreMinWidth, _jellyPreMaxWidth;     // 形变期间临时放宽的窗口宽度限制
    HorizontalAlignment _jellyPreHAlign;
    VerticalAlignment _jellyPreVAlign;

    void Card_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_snap.ClickThrough) return;
        // 隐藏/显示过渡动画期间禁止拖拽：动画正在移动窗口，此时接管位置会造成位置异常。
        if (_hideAnimActive) return;
        var point = e.GetCurrentPoint(_card);
        bool isMouseLeft = e.Pointer.Type == PointerType.Mouse && point.Properties.IsLeftButtonPressed;
        bool isTouchOrPen = e.Pointer.Type == PointerType.Touch || e.Pointer.Type == PointerType.Pen;
        if (!isMouseLeft && !isTouchOrPen) return;
        if (_dragActive) return;
        try
        {
            // 【按下瞬间】先唤醒渲染帧保温：让紧随其后的 SizeToContent 切换、布局与重绘落在同一合成帧。
            PingRenderKeepAlive();
            // 上一次果冻回弹尚未收敛时窗口本来就被切成 Manual → 不能把 Manual 记成"用户原模式"（否则会永久失去自动尺寸）
            if (!_jellySizing) _preDragSizeMode = SizeToContent;
            if (SizeToContent != SizeToContent.Manual) SizeToContent = SizeToContent.Manual;
            _dragActive = true;
            _dragPointer = e.Pointer;
            StartGlassVSync();              // 位移帧同步：拖动开始时启动渲染帧节拍（位置与背景在同一渲染帧提交）
            _glassFrameSyncSession++;       // 新一次拖动：作废上一次拖动遗留的异步"位置提交"任务
            _suppressTopmostRefresh = true;
            CancelHideShow();   // 【隐藏/显示过渡动画】拖动开始：取消动画并让内容立即完全可见
            try { _edgeSlideOutDelayCts?.Cancel(); } catch { }
            _edgeSlideOutPending = false;
            _lastDragMoveTs = 0;
            _dragPendingValid = false;
            // 【高刷适配】按窗口所在显示器的刷新率取位置提交阈值（60Hz 保持约 60fps，120/144/240Hz 相应提高）。
            _dragThrottleMs = FloatScheduleDisplayRefresh.GetDragThrottleMs(Hwnd);
            _dragScreenBounds = null;   // 让首次 Moved 按实际屏幕记录（跨屏后重算）
            _dragStartScreenPx = this.PointToScreen(e.GetPosition(this));
            ResetJellyForDrag();   // 果冻：拖动开始清掉上一次回弹残留，形变从 1 起算
            BeginJellySizing();    // 果冻：记录基准尺寸/位置并冻结内容尺寸（窗口尺寸随后跟随形变）
            // 取"形变复位之后"的真实窗口位：否则上一次回弹留下的中心补偿偏移会被算进拖动基准。
            // 【硬化】基准取 Win32 真实窗口矩形（权威值）而非托管 Position 缓存：
            //   这样即使按下流程里还有别的地方写过 Position，位移起点也永远是"窗口此刻真实所在位置"。
            _dragStartWindowPx = FloatScheduleNative.TryGetWindowTopLeft(Hwnd, out var trueTopLeft)
                ? trueTopLeft
                : Position;
            try { e.Pointer.Capture(_card); } catch { }
            try { e.Handled = true; } catch { }
        }
        catch { EndDrag(); }
    }

    void Card_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragActive) return;
        if (_dragPointer != null && !ReferenceEquals(e.Pointer, _dragPointer)) return;
        try
        {
            PingRenderKeepAlive();   // 拖动：位置在变，保持渲染帧热
            var curScreenPx = this.PointToScreen(e.GetPosition(this));
            // 果冻：这里只累积速度/目标形变；真正的 ScaleTransform 写入放到 ApplyDragFrame，
            // 与窗口位置同帧提交。否则指针事件（最高 240Hz）会让内容在窗口不动时反复变形 → 视觉抽搐。
            SampleJellyDrag(curScreenPx.X, curScreenPx.Y);
            var target = new PixelPoint(
                _dragStartWindowPx.X + (curScreenPx.X - _dragStartScreenPx.X),
                _dragStartWindowPx.Y + (curScreenPx.Y - _dragStartScreenPx.Y));
            target = ClampDragTargetToScreen(target);
            // 【位移帧同步】开启时：本帧位置只记入 pending，由渲染帧钩子在下一个渲染帧（渲染之前）
            //   把"窗口位置 + 玻璃背景"一起提交（位移帧与渲染帧一一对应 → 不抖）。节拍即渲染帧，无需 16ms 节流。
            if (IsGlassVSyncActive())
            {
                _dragPendingPos = target;
                _dragPendingValid = true;
                e.Handled = true;
                return;
            }
            // 【帧率修复 + 高刷适配】节流时基必须用 Stopwatch（Environment.TickCount64 的分辨率约 15.6ms，
            //   用它做 "<16ms" 判断会稳定地跳一拍变成 ~31ms ≈32fps）；间隔则取自当前显示器刷新率。
            long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_lastDragMoveTs != 0 &&
                (nowTs - _lastDragMoveTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < _dragThrottleMs)
            {
                _dragPendingPos = target;
                _dragPendingValid = true;
                e.Handled = true;
                return;
            }
            _lastDragMoveTs = nowTs;
            _dragPendingValid = false;
            ApplyDragFrame(target);
            e.Handled = true;
        }
        catch { EndDrag(); }
    }

    void Card_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_dragActive && (_dragPointer == null || ReferenceEquals(e.Pointer, _dragPointer)))
        {
            EndDrag();
            try { e.Handled = true; } catch { }
        }
    }

    void Card_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_dragActive) return;
        if (_dragPointer != null && !ReferenceEquals(e.Pointer, _dragPointer)) return;
        EndDrag();
    }

    // ===================== 果冻效果 =====================

    /// <summary>拖动开始：停掉回弹定时器并把形变复位（避免上次回弹没结束就再次起拖）。</summary>
    void ResetJellyForDrag()
    {
        _jellyTimer?.Stop();
        _jelly.Reset();
        _jellyLastTs = 0;
        // 【修复"按下瞬间瞬移"的真正元凶】上一次回弹还没收敛就再次按下时，
        // EndJellySizing() 会把窗口位置强制写回**上一次拖动留下的锚点** `_jellyAnchorPx`，
        // 于是按下瞬间窗口被整块搬走（诊断日志：按下 15ms 内 left 1017→511 / 1017→0，光标一动没动）。
        // 这里先把锚点贴到当前实际位置，还原尺寸/缩放时位置就不再变化。
        if (_jellySizing) _jellyAnchorPx = Position;
        EndJellySizing();   // 上次回弹未收敛就被再次按下：先把尺寸/位置还原，避免基准错乱
    }

    /// <summary>关闭果冻效果（或切走液态玻璃）时立即复位，避免停在半形变状态。</summary>
    void ResetJelly()
    {
        _jellyTimer?.Stop();
        _jelly.Reset();
        _jellyLastTs = 0;
        EndJellySizing();
    }

    /// <summary>
    /// 拖动开始：记录基准尺寸/位置，并冻结内容尺寸。
    /// 为什么必须冻结内容：窗口变大后若内容仍按新宽度重新布局，文字会重新换行，再叠加 RenderTransform 就是双重变形。
    /// </summary>
    void BeginJellySizing()
    {
        if (!_jellyEnabled) return;
        // 上一次回弹未收敛时，EndJellySizing 会把模式还原成自动 → 这里重新切回 Manual，
        // 否则 SizeToContent 会忽略下面写的 Width/Height，窗口尺寸就跟不上形变了。
        if (SizeToContent != SizeToContent.Manual) SizeToContent = SizeToContent.Manual;
        double w = _card.Bounds.Width, h = _card.Bounds.Height;
        if (w < 4 || h < 4)
        {
            var cs = ClientSize;
            w = cs.Width;
            h = cs.Height;
        }
        if (w < 4 || h < 4) return;
        _jellyBaseDip = new Size(w, h);
        _jellyAnchorPx = Position;
        _jellyAppliedSx = 1;
        _jellyAppliedSy = 1;
        _jellyAppliedPos = _jellyAnchorPx;
        _jellyAppliedPosValid = true;
        _jellySizing = true;
        // 形变会让窗口尺寸越出 Min/MaxWidth → 临时放宽，否则窗口被钳制而内容照样缩放 → 裁边
        _jellyPreMinWidth = MinWidth;
        _jellyPreMaxWidth = MaxWidth;
        MinWidth = 0;
        MaxWidth = double.PositiveInfinity;
        // 内容居中：缩放原点（中心）与窗口中心重合，中心锚定公式才成立
        _jellyPreHAlign = _card.HorizontalAlignment;
        _jellyPreVAlign = _card.VerticalAlignment;
        _card.HorizontalAlignment = HorizontalAlignment.Center;
        _card.VerticalAlignment = VerticalAlignment.Center;
        _card.Width = w;
        _card.Height = h;
        _jellyScale.ScaleX = 1;
        _jellyScale.ScaleY = 1;
    }

    /// <summary>形变结束：窗口尺寸/位置/SizeToContent/内容尺寸全部回到基准，保证最终窗口矩形与形变前完全一致。</summary>
    void EndJellySizing()
    {
        if (!_jellySizing) return;
        _jellySizing = false;
        _jellyScale.ScaleX = 1;
        _jellyScale.ScaleY = 1;
        // 还原宽度限制必须早于写回尺寸（MaxWidth 会钳制 Width 赋值）
        MinWidth = _jellyPreMinWidth;
        MaxWidth = _jellyPreMaxWidth;
        _card.HorizontalAlignment = _jellyPreHAlign;
        _card.VerticalAlignment = _jellyPreVAlign;
        _card.Width = double.NaN;    // 解冻：交回 SizeToContent 自动测量
        _card.Height = double.NaN;
        try
        {
            Width = double.NaN;      // 窗口也要回到"由内容决定尺寸"，否则会永久卡在基准尺寸
            Height = double.NaN;
            if (SizeToContent != _preDragSizeMode) SizeToContent = _preDragSizeMode;
            if (Position != _jellyAnchorPx) Position = _jellyAnchorPx;
            _jellyAppliedPos = _jellyAnchorPx;
            _jellyAppliedPosValid = true;
        }
        catch { }
        RefreshEdgeGeometryOnResize();   // 尺寸刚恢复：贴边隐藏位按真实尺寸重算一次
        ScheduleEdgeEval();              // 回弹期间被跳过的贴边评估在这里补上
        PingRenderKeepAlive();
    }

    /// <summary>拖动帧提交点：把基准锚点更新到本帧目标位，再按当前形变落窗口尺寸/位置/缩放。</summary>
    void ApplyJellyFrame(PixelPoint anchorPx)
    {
        _jellyAnchorPx = anchorPx;
        ApplyJellyScale();
    }

    void ApplyJellyScale()
    {
        if (!_jellySizing)
        {
            // 不在形变状态：只保证内容变换回到 1:1，不动窗口尺寸/位置
            if (Math.Abs(_jellyScale.ScaleX - 1) < 1e-5 && Math.Abs(_jellyScale.ScaleY - 1) < 1e-5) return;
            _jellyScale.ScaleX = 1;
            _jellyScale.ScaleY = 1;
            return;
        }
        // 【量化到 0.01 台阶】窗口尺寸一变，液态玻璃采样缓冲就要重建；逐帧改尺寸会每帧重建 → 掉帧/拖影。
        double sx = Math.Max(0.90, Math.Round(_jelly.ScaleX, 2));
        double sy = Math.Max(0.90, Math.Round(_jelly.ScaleY, 2));
        if (Math.Abs(sx - _jellyAppliedSx) > 1e-6 || Math.Abs(sy - _jellyAppliedSy) > 1e-6)
        {
            _jellyAppliedSx = sx;
            _jellyAppliedSy = sy;
            // 基准是 DIP，窗口 Width/Height 也是 DIP → 直接相乘，无需物理像素换算
            Width = Math.Max(1, _jellyBaseDip.Width * sx);
            Height = Math.Max(1, _jellyBaseDip.Height * sy);
        }
        // 内容缩放写"真实量化值"：内容最终尺寸 = 基准 × 量化比例 = 窗口尺寸 → 不裁边也不露白
        _jellyScale.ScaleX = sx;
        _jellyScale.ScaleY = sy;
        ApplyJellyAnchorPosition();
    }

    /// <summary>
    /// 中心锚定：窗口左上角按 (新尺寸-基准尺寸)/2 反向补偿，让卡片视觉中心固定在拖动落点上
    /// （否则窗口只在右下方"长大"，形变看起来像整块往右下漂移）。
    /// </summary>
    void ApplyJellyAnchorPosition()
    {
        double sc = RenderScaling <= 0 ? 1.0 : RenderScaling;
        int dx = (int)Math.Round((_jellyBaseDip.Width * _jellyAppliedSx - _jellyBaseDip.Width) * sc / 2.0);
        int dy = (int)Math.Round((_jellyBaseDip.Height * _jellyAppliedSy - _jellyBaseDip.Height) * sc / 2.0);
        var pos = new PixelPoint(_jellyAnchorPx.X - dx, _jellyAnchorPx.Y - dy);
        if (_jellyAppliedPosValid && pos == _jellyAppliedPos) return;   // 同值不写，避免无谓的平台 Move
        _jellyAppliedPos = pos;
        _jellyAppliedPosValid = true;
        try { Position = pos; } catch { }
    }

    /// <summary>拖动中：只把指针坐标交给共享数学累积速度与目标形变（不写 UI 变换）。</summary>
    void SampleJellyDrag(int screenX, int screenY)
    {
        if (!_jellyEnabled) return;
        // 【起拖抑制（修复"按下瞬间瞬移"）】按下后的极短位移内不产生形变：
        //   原先鼠标/手指刚动几像素就按速度把窗口拉长 20~30px，叠加中心锚定会让窗口左上角
        //   瞬间上移 40px 以上（诊断日志：top 409→365、h 520→546），观感就是按下即瞬移。
        //   等真正拖起来（累计位移 ≥10px）再启用果冻，起拖阶段位置严格等于「按下窗口位 + 光标位移」。
        if (Math.Abs(screenX - _dragStartScreenPx.X) + Math.Abs(screenY - _dragStartScreenPx.Y) < 10)
        {
            _jellyLastTs = System.Diagnostics.Stopwatch.GetTimestamp();   // 重置时间基准，避免一次性大 dt 造成首帧大形变
            return;
        }
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double dtMs = _jellyLastTs != 0
            ? (now - _jellyLastTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency
            : 0;
        _jelly.OnDrag(screenX, screenY, dtMs);
        _jellyLastTs = now;
    }

    /// <summary>松手：交给欠阻尼弹簧回弹。</summary>
    void StartJellySpring()
    {
        if (!_jellyEnabled) { ResetJelly(); return; }
        // 本来就几乎没形变：不启动定时器，直接还原窗口尺寸/位置
        if (!_jelly.BeginRelease()) { ApplyJellyScale(); EndJellySizing(); return; }
        _jellyTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(1000.0 / 144.0), DispatcherPriority.Render,
            (_, _) => StepJellySpring());
        _jellyTimer.Start();
    }

    void StepJellySpring()
    {
        if (!_jelly.Step(1.0 / 144.0))
        {
            ApplyJellyScale();
            _jellyTimer?.Stop();
            EndJellySizing();   // 收敛：窗口尺寸/位置/SizeToContent 一并还原
            return;
        }
        ApplyJellyScale();
    }

    void EndDrag()
    {
        if (!_dragActive) return;
        _dragActive = false;
        _suppressTopmostRefresh = false;
        // 形变中：先把基准锚点钉到最终落点（回弹期间窗口位置 = 锚点 + 中心补偿）
        if (_jellySizing && _dragPendingValid) { _jellyAnchorPx = _dragPendingPos; _dragPendingValid = false; }
        StartJellySpring();   // 果冻：松手后由欠阻尼弹簧回弹到 1（收敛后还原窗口尺寸/位置）
        try { _dragPointer?.Capture(null); } catch { }
        _dragPointer = null;
        StopGlassVSync();   // 位移帧同步：拖动结束即停渲染帧节拍，此后不会再有节拍回调插入
        PingRenderKeepAlive();   // 松手：让落位与收尾绘制走完再睡
        if (_glassCommitPending) { _glassCommitPending = false; _glass.Commit(); }   // 未提交的采样帧直接落地
        try
        {
            if (_dragPendingValid) { Position = _dragPendingPos; _dragPendingValid = false; }
            // 形变未收敛时不得恢复 Manual 尺寸模式：交给 EndJellySizing 统一还原，避免回弹途中尺寸跳变
            if (!_jellySizing && SizeToContent != _preDragSizeMode) SizeToContent = _preDragSizeMode;
            // 拖动结束：把"过渡动画基准位"同步成用户实际放置位，
            // 避免它长期停留在"上一次隐藏/显示过渡前"的旧位置（见 CancelHideShow 的根因说明）。
            _hideAnimBasePos = _jellySizing ? _jellyAnchorPx : Position;
            ApplyWindowLayer();
            // 立即按最终位置重抓一帧（不占 UI 线程：抓帧在后台）；避免松手瞬间残留旧位置背景。
            if (IsCapturedBackdropMat(_snap.Material) && EffectiveVisible) _ = RefreshGlassBackdropAsync();
            // 【修复：从贴边隐藏态拖出后位置不落库】拖动是用户明确的位置意图，必须先清掉"隐藏/动画"标记再上报：
            //  否则 ReportPosition 会因 _edgeHiddenAv 直接返回 → 新位置不落库 → 下次重启窗口跳回旧位置
            //  （用户所见"位置被重置"）。清标记后 ScheduleEdgeEval 会按松手位置重新判定贴边/不贴边。
            if (_edgeHiddenAv || _edgeAnimating)
            {
                _edgeAnimating = false;
                _edgeHiddenAv = false;
                StopEdgeSlideTimer();
                try { _edgeEvalCts?.Cancel(); } catch { }
                try { _edgeSlideOutDelayCts?.Cancel(); } catch { }
                _edgeSlideOutPending = false;
            }
            ReportPosition(force: true);
            ScheduleEdgeEval();
        }
        catch { }
    }

    /// <summary>
    /// 【拖动不出屏（多屏版）】clamp 到"所有显示器可用区域的并集包围盒"，而不是当前所在那台显示器的工作区
    /// ——旧写法会把窗口夹在当前屏边缘，永远拖不到另一台显示器。
    /// 可用区域按层级取：置顶窗口在任务栏之上，用显示器物理边界（含任务栏条带），可拖到屏幕物理边缘；
    /// 置底窗口在任务栏之下，仍用工作区，否则底部会被任务栏永久遮住。
    /// 内部分界线是否允许贴边隐藏由 <see cref="IsEdgeFacingAnotherScreen"/> 单独判定。
    /// </summary>
    PixelPoint ClampDragTargetToScreen(PixelPoint target)
    {
        try
        {
            var screens = Screens;
            var current = screens?.ScreenFromWindow(this);
            if (screens == null || current == null) return target;
            RefreshDragFrameInterval(current.Bounds);   // 跨屏拖动：切到不同刷新率的屏幕时随屏调整提交间隔
            if (!TryGetWindowDeviceSize(out int w, out int h)) return target;
            // 【置顶可压任务栏】置顶窗口的 z 序在任务栏之上，可用整个显示器物理区域
            bool allowOverTaskbar = _snap.Layer == 1;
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
    /// 该边是否"朝向另一台显示器"（显示器之间的内部分界线）：是 → 不触发贴边隐藏，
    /// 否则跨屏拖动会被误判为贴边而沿分界线滑出（表现为卡在边缘/闪到另一块屏）。
    /// 用显示器物理边界（Bounds）判定，1px 容差；要求另一台屏在该方向的投影与窗口有重叠。
    /// </summary>
    bool IsEdgeFacingAnotherScreen(string side, PixelRect wa, PixelPoint pos, int w, int h)
    {
        try
        {
            var all = Screens?.All;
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
    void RefreshDragFrameInterval(PixelRect bounds)
    {
        if (_dragScreenBounds == bounds) return;
        _dragScreenBounds = bounds;
        _dragThrottleMs = FloatScheduleDisplayRefresh.GetDragThrottleMs(Hwnd);
    }

    /// <summary>
    /// 上报窗口位置给插件（插件据此持久化到设置，下次启动/重启时恢复）。
    /// 【修复：重启时位置被重置（根因二）】窗口刚 Show / 首次布局（SizeToContent 测量）期间位置存在瞬态值
    ///  （HWND 刚创建的默认级联位、内容测量后的重定位），若此时上报会把存档位置覆盖成垃圾值
    ///  → 下次重启窗口跳到错误位置。故显示后先静默一小段"稳定期"再开始上报；
    ///  用户主动拖动（force=true）不受此限制，始终上报。
    /// </summary>
    void ReportPosition(bool force = false)
    {
        try
        {
            if (_edgeAnimating || _edgeHiddenAv || _hideAnimActive) return;   // 隐藏态/动画中位置不是用户位置
            if (!force && !_positionReportArmed) return;   // 稳定期内不落库，避免瞬态位置污染存档
            // 形变中窗口位置带中心补偿偏移 → 上报"基准锚点"（回弹收敛后窗口就停在该位置）
            var p = _jellySizing ? _jellyAnchorPx : Position;
            _pipe.Send(FloatScheduleIpcMsgType.Position, new FloatSchedulePositionPayload { X = p.X, Y = p.Y });
        }
        catch { }
    }

    // 【修复：重启时位置被重置】位置上报稳定期：窗口显示后等待布局稳定再开始上报（并在到点后补报一次，
    //  以便把系统对"越界存档位置"的钳制结果落库）。
    const int PositionReportSettleMs = 1000;
    bool _positionReportArmed;
    DispatcherTimer? _positionArmTimer;

    void ArmPositionReportingAfterSettle()
    {
        if (_positionReportArmed) return;
        try
        {
            _positionArmTimer ??= new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(PositionReportSettleMs)
            };
            _positionArmTimer.Tick -= PositionArmTimer_Tick;
            _positionArmTimer.Tick += PositionArmTimer_Tick;
            if (!_positionArmTimer.IsEnabled) _positionArmTimer.Start();
        }
        catch { }
    }

    void PositionArmTimer_Tick(object? sender, EventArgs e)
    {
        try { _positionArmTimer?.Stop(); } catch { }
        _positionReportArmed = true;
        // 到点后补报一次当前（已稳定）位置：覆盖"稳定期内被系统钳制/纠正"的情况
        ReportPosition(force: true);
    }

    // ===================== 贴边自动隐藏（状态机对齐主项目） =====================

    const int EdgeHideThreshold = 1;
    const int EdgeHideVisibleStrip = 6;
    const int EdgeHideAnimMs = 200;
    const int EdgeHideEvalDelayMs = 250;

    bool _edgeDockedAv;
    bool _edgeHiddenAv;
    bool _edgeAnimating;
    string? _edgeSideAv;
    PixelPoint _edgeDockedPosAv;
    PixelPoint _edgeHiddenPosAv;
    CancellationTokenSource? _edgeEvalCts;
    DispatcherTimer? _edgeSlideTimer;
    PixelPoint _edgeAnimFrom;
    PixelPoint _edgeAnimTarget;
    bool _edgeAnimWillHide;
    long _edgeAnimStartTicks;
    int _edgeHoverTicks;
    bool _edgeHoverLastIn;
    CancellationTokenSource? _edgeSlideOutDelayCts;
    bool _edgeSlideOutPending;

    void OnPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (_dragActive) return;
        // 形变中（松手回弹）每帧位置都带中心补偿偏移：既不是用户位置，也不能拿去评估贴边
        if (_jellySizing) return;
        // 过渡动画驱动的位置变化不上报：动画期间窗口会滑到屏幕顶端之外，上报会被插件当成用户位置持久化
        if (EffectiveVisible && IsVisible && !_edgeAnimating && !_edgeHiddenAv && !_hideAnimActive)
            ReportPosition();
        ScheduleEdgeEval();
    }

    void ScheduleEdgeEval()
    {
        if (!_snap.EdgeHide) return;
        if (_edgeAnimating) return;
        try { _edgeEvalCts?.Cancel(); } catch { }
        _edgeEvalCts = new CancellationTokenSource();
        _ = EdgeEvalDelayedAsync(_edgeEvalCts.Token);
    }

    async Task EdgeEvalDelayedAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(EdgeHideEvalDelayMs, ct);
            if (!ct.IsCancellationRequested) EvaluateEdgeDock();
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    bool TryGetWindowDeviceSize(out int w, out int h)
    {
        w = h = 0;
        try
        {
            var tl = _card.PointToScreen(new Point(0, 0));
            var br = _card.PointToScreen(new Point(_card.Bounds.Width, _card.Bounds.Height));
            w = br.X - tl.X;
            h = br.Y - tl.Y;
            return w > 0 && h > 0;
        }
        catch { return false; }
    }

    void EvaluateEdgeDock()
    {
        if (!IsVisible || !_snap.EdgeHide || _edgeAnimating || _hideAnimActive) return;   // 过渡动画中不评估贴边（避免动画期间窗口被挪动）
        if (_jellySizing) return;   // 形变中的尺寸/位置不是最终值：EndJellySizing 会重新调度一次评估
        try
        {
            // 工作区用缓存兜底：窗口已离屏（贴边隐藏）时 ScreenFromWindow 为 null，不能因此放弃评估
            var waResolved = ResolveEdgeWorkArea();
            if (waResolved is not { } wa) return;
            if (!TryGetWindowDeviceSize(out int w, out int h)) return;
            var pos = Position;
            if (_edgeHiddenAv && pos == _edgeHiddenPosAv) return;

            int dLeft = pos.X - wa.X;
            int dRight = (wa.X + wa.Width) - (pos.X + w);
            int dTop = pos.Y - wa.Y;
            int dBottom = (wa.Y + wa.Height) - (pos.Y + h);
            // 多屏：与另一台显示器相邻的内部分界线不算贴边（否则跨屏时会被误判贴边而滑出隐藏）。
            string? side = null;
            int best = EdgeHideThreshold;
            if (dLeft < best && !IsEdgeFacingAnotherScreen("left", wa, pos, w, h)) { best = dLeft; side = "left"; }
            if (dRight < best && !IsEdgeFacingAnotherScreen("right", wa, pos, w, h)) { best = dRight; side = "right"; }
            if (dTop < best && !IsEdgeFacingAnotherScreen("top", wa, pos, w, h)) { best = dTop; side = "top"; }
            if (dBottom < best && !IsEdgeFacingAnotherScreen("bottom", wa, pos, w, h)) { best = dBottom; side = "bottom"; }

            if (side == null)
            {
                if (_edgeDockedAv)
                {
                    _edgeDockedAv = false;
                    _edgeHiddenAv = false;
                    _edgeSideAv = null;
                    _edgeHoverTicks = 0;
                    _edgeHoverLastIn = false;
                }
                try { _edgeSlideOutDelayCts?.Cancel(); } catch { }
                _edgeSlideOutPending = false;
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
                _edgeHoverTicks = 0;
                _edgeHoverLastIn = true;
            }

            if (!TryComputeEdgeHiddenPos(side, _edgeDockedPosAv, w, h, wa, out var hidden))
                return;
            _edgeHiddenPosAv = hidden;
            _edgeLastSizeW = w;
            _edgeLastSizeH = h;
            // 【自愈】隐藏态下窗口必须正好停在"按当前尺寸算出的隐藏位"：尺寸变化后旧位置会让窗口
            //   整块移出屏幕（连 6px 可见条都没有），这里立即纠正，使状态无需等下一次滑出就恢复正确。
            if (_edgeHiddenAv && pos != hidden)
            {
                try { Position = hidden; } catch { }
            }
            if (!_edgeHiddenAv && !_edgeSlideOutPending)
                ScheduleEdgeSlideOut();
        }
        catch { }
    }

    /// <summary>
    /// 计算"滑出隐藏位"：沿贴靠边移出，只保留 <see cref="EdgeHideVisibleStrip"/> 像素可见条。
    /// 【必须按当前窗口尺寸算】left/top 的隐藏位含"减尺寸"项（边缘 - 宽/高 + 可见条），
    /// 尺寸变化后旧隐藏位不再成立 —— 尺寸变小时窗口连可见条一起被推出屏幕（见 RefreshEdgeGeometryOnResize）。
    /// </summary>
    static bool TryComputeEdgeHiddenPos(string side, PixelPoint docked, int w, int h, PixelRect wa, out PixelPoint pos)
    {
        int hx = docked.X, hy = docked.Y;
        switch (side)
        {
            case "left": hx = wa.X - w + EdgeHideVisibleStrip; break;
            case "right": hx = wa.X + wa.Width - EdgeHideVisibleStrip; break;
            case "top": hy = wa.Y - h + EdgeHideVisibleStrip; break;
            case "bottom": hy = wa.Y + wa.Height - EdgeHideVisibleStrip; break;
            default: pos = docked; return false;
        }
        pos = new PixelPoint(hx, hy);
        return true;
    }

    // 贴边状态下最近一次已知的窗口设备像素尺寸（用于尺寸变化检测）
    int _edgeLastSizeW, _edgeLastSizeH;
    // 贴边时记录下来的屏幕工作区（隐藏位计算的权威来源，见 ResolveEdgeWorkArea）
    PixelRect? _edgeWorkArea;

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
    PixelRect? ResolveEdgeWorkArea()
    {
        try
        {
            var screen = Screens?.ScreenFromWindow(this);
            if (screen != null)
            {
                _edgeWorkArea = _snap.Layer == 1 ? screen.Bounds : screen.WorkingArea;
                return _edgeWorkArea;
            }
        }
        catch { }
        return _edgeWorkArea;
    }

    /// <summary>
    /// 【修复：内容变矮/变窄后贴边隐藏的窗口整块跑出屏幕】
    ///   贴边隐藏位是按"当时的窗口尺寸"算出来的，而悬浮窗是 SizeToContent：内容一变化（上课后课间行消失、
    ///   课表行数变化、从有课切到无课占位等）窗口宽高就会变。旧隐藏位对旧尺寸成立：
    ///     · 贴上边隐藏时 隐藏Y = 工作区上边 - 高度 + 6px → 高度变矮 → 窗口底边跑到屏幕上方 → 完全不可见；
    ///     · 贴左边隐藏时 隐藏X = 工作区左边 - 宽度 + 6px → 宽度变窄 → 窗口右边跑到屏幕左侧 → 完全不可见。
    ///   故布局（尺寸）变化时按新尺寸重算隐藏位；处于隐藏态则直接把窗口移到新隐藏位（可见条保持 6px）。
    /// </summary>
    void RefreshEdgeGeometryOnResize()
    {
        try
        {
            if (!_edgeDockedAv || _dragActive) return;      // 未贴边 / 拖拽中：与隐藏位无关
            // 形变中窗口尺寸是被缩放出来的中间态，不能当成用户尺寸记进隐藏位缓存
            if (_jellySizing) return;
            if (_hideAnimActive) return;                    // 过渡动画期间窗口位置由动画独占驱动
            if (!TryGetWindowDeviceSize(out int w, out int h)) return;
            if (w == _edgeLastSizeW && h == _edgeLastSizeH) return;   // 尺寸没变 → 零开销返回（避免布局回调循环）
            // 【关键修复】只有应用成功才提交尺寸缓存：否则一旦某次应用失败（如窗口已离屏、算不出隐藏位），
            //   缓存却已更新 → 此后永远判定"尺寸没变" → 再也不会重试，窗口永久停在屏幕外。
            if (!ApplyEdgeHiddenPos(w, h)) return;
            _edgeLastSizeW = w;
            _edgeLastSizeH = h;
        }
        catch { }
    }

    /// <summary>按给定尺寸重算并应用隐藏位：隐藏态立即落位；滑出动画中则同步动画目标（旧目标只对旧尺寸成立）。
    /// 返回是否成功算出了隐藏位（false = 算不出，调用方不得提交尺寸缓存，以便后续重试）。</summary>
    bool ApplyEdgeHiddenPos(int w, int h)
    {
        if (_edgeSideAv is not { } side) return false;
        // 工作区用缓存兜底：窗口已离屏时 ScreenFromWindow 为 null（正是需要重算的场景）
        var waResolved = ResolveEdgeWorkArea();
        if (waResolved is not { } work) return false;
        if (!TryComputeEdgeHiddenPos(side, _edgeDockedPosAv, w, h, work, out var hidden)) return false;
        _edgeHiddenPosAv = hidden;
        // 隐藏滑出/入场动画进行中不得直接写 Position（位置归动画独占，否则两处逐帧争抢 → 抽动）
        if (_edgeHiddenAv && !_edgeAnimating)
        {
            try { Position = hidden; } catch { }
        }
        else if (_edgeAnimating && _edgeAnimWillHide)
        {
            _edgeAnimTarget = hidden;
        }
        return true;
    }

    /// <summary>
    /// 【置顶/置底切换】按新层级的定位基准重新锚定窗口位置（插件下发层级变化时调用）。
    /// 置顶以显示器物理边界定位、置底以工作区定位，两条基准矩形在任务栏所在边相差一条任务栏厚度，于是：
    ///   · 置底 → 置顶：停靠位/隐藏位仍贴着工作区底边 → 距新基准（物理底边）差一条任务栏，
    ///     贴边评估会判定"已不贴边"而解除停靠，窗口从此不再自动隐藏；
    ///   · 置顶 → 置底：窗口（隐藏态下只剩 6px 可见条）落进任务栏条带 → 被任务栏永久遮住，光标也够不着可见条。
    /// 故切换后把停靠位重新贴到同一条边上，并保持"隐藏/显示"状态不变（写死位置、不播滑移动画）；
    /// 旧基准下的隐藏位与挂起的滑出计划一并作废。未贴边时把窗口夹回新基准范围。
    /// </summary>
    void ReanchorEdgeOnLayerChange()
    {
        if (_dragActive) return;   // 拖动中位置归拖动所有，松手后由 EndDrag 重新评估
        if (_edgeDockedAv && _edgeSideAv is { } side
            && TryGetWindowDeviceSize(out int w, out int h)
            && ResolveEdgeWorkArea() is { } rect)
        {
            try { _edgeEvalCts?.Cancel(); } catch { }
            try { _edgeSlideOutDelayCts?.Cancel(); } catch { }
            _edgeSlideOutPending = false;
            StopEdgeSlideTimer();   // 滑移中途中止：下面直接落到新位置，不再逐帧补间
            _edgeAnimating = false;

            var docked = _edgeDockedPosAv;
            switch (side)
            {
                case "left": docked = new PixelPoint(rect.X, docked.Y); break;
                case "right": docked = new PixelPoint(rect.X + rect.Width - w, docked.Y); break;
                case "top": docked = new PixelPoint(docked.X, rect.Y); break;
                case "bottom": docked = new PixelPoint(docked.X, rect.Y + rect.Height - h); break;
            }
            if (!TryComputeEdgeHiddenPos(side, docked, w, h, rect, out var hidden)) return;
            _edgeDockedPosAv = docked;
            _edgeHiddenPosAv = hidden;
            _edgeLastSizeW = w;
            _edgeLastSizeH = h;
            _edgeHoverTicks = 0;
            _edgeHoverLastIn = !_edgeHiddenAv;
            if (_hideAnimActive && _hideAnimBasePos is not null)
            {
                // 隐藏/显示过渡按"基准位 + 位移量"逐帧落位：基准换成新停靠位、位移量按新基准重算，
                //  否则动画结束复位到旧基准，窗口又回到任务栏条带里。
                _hideAnimBasePos = docked;
                _hideAnimDelta = new Vector(0, rect.Y - h - HideShowDistanceExtra - docked.Y);
            }
            else
            {
                try { Position = _edgeHiddenAv ? hidden : docked; } catch { }
                PingRenderKeepAlive();
                if (!_edgeHiddenAv) ScheduleEdgeSlideOut();   // 保持原有"贴边后再延迟滑出"的节奏
            }
            // 停靠位已变：隐藏态下 ReportPosition 会跳过，这里直接把新用户位置回报给插件，避免重启后按旧位置落位
            try
            {
                _pipe.Send(FloatScheduleIpcMsgType.Position,
                    new FloatSchedulePositionPayload { X = docked.X, Y = docked.Y });
            }
            catch { }
            return;
        }

        // 未贴边：夹回新基准（置顶窗口压在任务栏条带上时，切到置底会被任务栏遮住下半截）
        var clamped = ClampDragTargetToScreen(Position);
        if (clamped != Position)
        {
            Position = clamped;
            PingRenderKeepAlive();
        }
    }

    void ScheduleEdgeSlideOut()
    {
        if (!_snap.EdgeHide) return;
        if (_dragActive) return;
        try { _edgeSlideOutDelayCts?.Cancel(); } catch { }
        _edgeSlideOutDelayCts = new CancellationTokenSource();
        _edgeSlideOutPending = true;
        _ = EdgeSlideOutDelayedAsync(_edgeSlideOutDelayCts.Token);
    }

    async Task EdgeSlideOutDelayedAsync(CancellationToken ct)
    {
        int delayMs = GetEdgeHideDelayMs();
        try
        {
            if (delayMs > 0) await Task.Delay(delayMs, ct);
            else if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { return; }
        catch { return; }
        _edgeSlideOutPending = false;
        if (!_snap.EdgeHide || !IsVisible) return;
        if (!_edgeDockedAv || _edgeHiddenAv || _edgeAnimating || _dragActive || _hideAnimActive) return;
        EdgeSlideTo(_edgeHiddenPosAv, willBeHidden: true);
    }

    int GetEdgeHideDelayMs()
    {
        try { return (int)Math.Round(Math.Clamp(_snap.EdgeHideDelay, 0.0, 60.0) * 1000.0); }
        catch { return 3000; }
    }

    void EdgeSlideTo(PixelPoint target, bool willBeHidden)
    {
        StopEdgeSlideTimer();
        _edgeAnimating = true;
        var from = Position;
        if (from == target)
        {
            _edgeAnimating = false;
            _edgeHiddenAv = willBeHidden;
            return;
        }
        _edgeAnimFrom = from;
        _edgeAnimTarget = target;
        _edgeAnimWillHide = willBeHidden;
        _edgeAnimStartTicks = Environment.TickCount64;
        _edgeSlideTimer ??= new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(1) };
        _edgeSlideTimer.Tick -= EdgeSlideTimer_Tick;
        _edgeSlideTimer.Tick += EdgeSlideTimer_Tick;
        _edgeSlideTimer.Start();
    }

    void EdgeSlideTimer_Tick(object? sender, EventArgs e)
    {
        try
        {
            double t = (Environment.TickCount64 - _edgeAnimStartTicks) / (double)EdgeHideAnimMs;
            if (t >= 1.0)
            {
                StopEdgeSlideTimer();
                Position = _edgeAnimTarget;
                _edgeHiddenAv = _edgeAnimWillHide;
                _edgeHoverTicks = 0;
                _edgeHoverLastIn = !_edgeAnimWillHide;
                _edgeAnimating = false;
                return;
            }
            double eased = 1 - Math.Pow(1 - t, 3);
            var ep = new PixelPoint(
                (int)Math.Round(_edgeAnimFrom.X + (_edgeAnimTarget.X - _edgeAnimFrom.X) * eased),
                (int)Math.Round(_edgeAnimFrom.Y + (_edgeAnimTarget.Y - _edgeAnimFrom.Y) * eased));
            Position = ep;
            PingRenderKeepAlive();   // 贴边滑移：位置在变
        }
        catch
        {
            try { StopEdgeSlideTimer(); Position = _edgeAnimTarget; _edgeHiddenAv = _edgeAnimWillHide; } catch { }
            _edgeAnimating = false;
        }
    }

    void StopEdgeSlideTimer()
    {
        try { if (_edgeSlideTimer != null && _edgeSlideTimer.IsEnabled) _edgeSlideTimer.Stop(); } catch { }
    }

    void DisableEdgeHide()
    {
        try { _edgeEvalCts?.Cancel(); } catch { }
        StopEdgeSlideTimer();
        try { _edgeSlideOutDelayCts?.Cancel(); } catch { }
        _edgeSlideOutPending = false;
        try
        {
            if (_edgeDockedAv && IsVisible)
            {
                if (_edgeHiddenAv || _edgeAnimating) Position = _edgeDockedPosAv;
                ReportPosition(force: true);
            }
        }
        catch { }
        _edgeDockedAv = false;
        _edgeHiddenAv = false;
        _edgeAnimating = false;
        _edgeSideAv = null;
        _edgeHoverTicks = 0;
        _edgeHoverLastIn = false;
        // 尺寸缓存归零：下次重新贴边时强制按当时尺寸重算隐藏位（避免沿用上一次贴边的尺寸基线）
        _edgeLastSizeW = 0;
        _edgeLastSizeH = 0;
        _edgeWorkArea = null;   // 工作区缓存同理：下次重新贴边时按当时的屏幕实时采集
    }

    bool IsPointerInEdgeStrip()
    {
        if (!IsVisible) return false;
        try
        {
            if (!FloatScheduleNative.GetCursorPos(out var pt)) return false;
            var screen = Screens?.ScreenFromWindow(this);
            if (screen == null) return false;
            // 置顶窗口在任务栏之上：可见区域按显示器物理边界算，否则贴到屏幕底边的可见条
            // 会落在工作区之外被判成"指针不在可见条内"，滑出后永远滑不回来。
            var wa = _snap.Layer == 1 ? screen.Bounds : screen.WorkingArea;
            if (!TryGetWindowDeviceSize(out int w, out int h)) return false;
            var pos = Position;
            int x1 = Math.Max(pos.X, wa.X), y1 = Math.Max(pos.Y, wa.Y);
            int x2 = Math.Min(pos.X + w, wa.X + wa.Width), y2 = Math.Min(pos.Y + h, wa.Y + wa.Height);
            if (x2 <= x1 || y2 <= y1) return false;
            return pt.X >= x1 && pt.X < x2 && pt.Y >= y1 && pt.Y < y2;
        }
        catch { return false; }
    }

    void UpdateEdgeHover()
    {
        if (!_snap.EdgeHide || !IsVisible) return;
        if (!_edgeDockedAv || _edgeAnimating || _hideAnimActive) return;
        try
        {
            bool inStrip = IsPointerInEdgeStrip();
            if (inStrip == _edgeHoverLastIn) _edgeHoverTicks++;
            else { _edgeHoverLastIn = inStrip; _edgeHoverTicks = 1; }
            if (_edgeHoverTicks < 2) return;
            if (_edgeHiddenAv && inStrip)
            {
                EdgeSlideTo(_edgeDockedPosAv, willBeHidden: false);
                return;
            }
            if (!_edgeHiddenAv && !_edgeSlideOutPending)
                ScheduleEdgeSlideOut();
        }
        catch { }
    }

    // ===================== 悬停淡化（50ms 轮询 + 步进过渡，不引 Avalonia.Animation 降低代际差异面） =====================

    const int FadeStableThresholdTicks = 3;
    const double FadeTargetFaded = 0.05;
    const double FadeTargetNormal = 1.0;

    DispatcherTimer? _hoverTimer;
    int _fadeStableCount;
    bool _fadeLastObserved;
    bool _lastFadedApplied;
    DispatcherTimer? _fadeAnimTimer;
    double _fadeAnimFrom, _fadeAnimTo;
    long _fadeAnimStartTicks;
    int _preventCaptureRecheckTick;

    void StartOrStopHoverTimer()
    {
        try
        {
            _hoverTimer ??= new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(50) };
            _hoverTimer.Tick -= HoverTimer_Tick;
            _hoverTimer.Tick += HoverTimer_Tick;
            if (!_hoverTimer.IsEnabled) _hoverTimer.Start();
        }
        catch { }
    }

    void HoverTimer_Tick(object? sender, EventArgs e)
    {
        ApplyHoverFade();
        UpdateEdgeHover();
        // 【修复：贴边隐藏位随尺寸自愈（关键）】50ms 常驻兜底重算隐藏位。
        //   为什么不能只靠 LayoutUpdated / Resized：实测"下课(高393)→上课(矮362)"变矮时，
        //   尺寸监听在"平台窗口真正改变尺寸"之前就拿到了旧尺寸（早退出、未重算），此后不再触发，
        //   隐藏位永久停在 −387 → 窗口底边 −25 → 整块移出屏幕（可见条也消失）。
        //   这里每 50ms 比对一次尺寸，尺寸真的变了就必定在下一拍纠正（未贴边时零开销早退）。
        RefreshEdgeGeometryOnResize();
        // 防截图周期重设兜底（50ms×100=5s，对齐主进程 UpdateProgress 内兜底语义）
        _preventCaptureRecheckTick = (_preventCaptureRecheckTick + 1) % 100;
        if (_preventCaptureRecheckTick == 0) ApplyPreventCapture();
    }

    bool IsPointerInWindow()
    {
        try
        {
            if (!IsVisible) return false;
            if (!FloatScheduleNative.GetCursorPos(out var pt)) return false;
            if (!_card.IsEffectivelyVisible) return false;
            var tl = _card.PointToScreen(new Point(0, 0));
            var br = _card.PointToScreen(new Point(_card.Bounds.Width, _card.Bounds.Height));
            return tl.X <= pt.X && pt.X < br.X && tl.Y <= pt.Y && pt.Y < br.Y;
        }
        catch { return false; }
    }

    void ApplyHoverFade(bool force = false)
    {
        try
        {
            bool observed;
            if (!_snap.HoverFade) observed = false;
            else observed = IsPointerInWindow() ^ _snap.HoverFadeReverse;

            bool shouldApply = true;
            bool masterDisabled = !_snap.HoverFade;
            if (!force && !masterDisabled)
            {
                if (observed == _fadeLastObserved) _fadeStableCount = Math.Min(_fadeStableCount + 1, FadeStableThresholdTicks + 1);
                else { _fadeLastObserved = observed; _fadeStableCount = 1; }
                if (_fadeStableCount < FadeStableThresholdTicks) shouldApply = false;
            }
            else { _fadeLastObserved = observed; _fadeStableCount = FadeStableThresholdTicks; }

            bool faded = observed;
            bool targetChanged = faded != _lastFadedApplied;
            if (!force && !masterDisabled && (!shouldApply || !targetChanged)) return;

            double targetValue = faded ? FadeTargetFaded : FadeTargetNormal;
            if (masterDisabled || force)
            {
                StopFadeAnim();
                Opacity = targetValue;
                _lastFadedApplied = faded;
                return;
            }
            _lastFadedApplied = faded;
            StartFadeAnim(targetValue);
        }
        catch { }
    }

    void StartFadeAnim(double to)
    {
        _fadeAnimFrom = Opacity;
        if (Math.Abs(_fadeAnimFrom - to) < 1e-6) { Opacity = to; return; }
        _fadeAnimTo = to;
        _fadeAnimStartTicks = Environment.TickCount64;
        _fadeAnimTimer ??= new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _fadeAnimTimer.Tick -= FadeAnim_Tick;
        _fadeAnimTimer.Tick += FadeAnim_Tick;
        _fadeAnimTimer.Start();
    }

    void FadeAnim_Tick(object? sender, EventArgs e)
    {
        try
        {
            const int durationMs = 250;
            double t = (Environment.TickCount64 - _fadeAnimStartTicks) / (double)durationMs;
            if (t >= 1.0) { StopFadeAnim(); Opacity = _fadeAnimTo; return; }
            double eased = 1 - Math.Pow(1 - t, 3);
            Opacity = _fadeAnimFrom + (_fadeAnimTo - _fadeAnimFrom) * eased;
            PingRenderKeepAlive();   // 悬停淡化：窗口透明度在变
        }
        catch { StopFadeAnim(); try { Opacity = _fadeAnimTo; } catch { } }
    }

    void StopFadeAnim()
    {
        try { if (_fadeAnimTimer != null && _fadeAnimTimer.IsEnabled) _fadeAnimTimer.Stop(); } catch { }
    }

    // ===================== 本地推进（抗宿主异常的核心机制） =====================
    //  背景：独立进程的价值是"不受 ClassIsland 卡顿/崩溃影响"。但数据来自宿主推送，
    //   宿主 Task 级崩溃 / UI 线程卡死 / 进程退出都会让推送停止 —— 若子进程只会"冻结最后一帧"，
    //   就会出现换课不切、课间行不出现、高亮不动、进度停住等现象（即"被宿主异常波及"）。
    //  机制：常驻 500ms 推进器。宿主推送新鲜（<StaleThresholdMs）时完全由推送驱动；
    //   一旦推送停更，立即改为按本地时钟自主重算"当前课索引 / 当前课间 / 进度"，
    //   并在状态发生变化时用共享渲染器重渲染 —— 于是课表能继续正确切换，直至宿主恢复后自动交回。
    //  说明：该机制同时覆盖"跟随启停=关 时宿主退出后的冻结续走"，故不再需要单独的冻结模式。
    const long StaleThresholdMs = 6000;   // 宿主每 5s 至少一次全量推送，超过 6s 视为停更
    long _modelUtcMs;                     // 最近一次收到宿主 Model 的本地时刻
    int _localClassIndex = int.MinValue;  // 本地推进已应用的高亮行索引（int.MinValue=尚未应用）
    double _localBreakStart = -1;         // 本地推进已应用的课间起始秒（-1=当前无课间）
    DispatcherTimer? _localDriveTimer;

    void StartLocalDrive()
    {
        if (_localDriveTimer != null) return;
        _localDriveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _localDriveTimer.Tick += (_, _) => TickLocalDrive();
        _localDriveTimer.Start();
    }

    /// <summary>按本地时钟推算"ClassIsland 当前时间"（当日秒）：以最近模型里的锚点 + 本地流逝时间。</summary>
    double ComputeLocalNowSec()
    {
        var a = _lastModel?.Anchor;
        if (a == null) return -1;
        double elapsed = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - a.SentUtcMs) / 1000.0;
        return a.NowSecOfDay + elapsed;
    }

    void TickLocalDrive()
    {
        try
        {
            var m = _lastModel;
            if (m == null) return;
            // 【明日课表不走进度条】本地推进只适用于当天课表（"当前课"语义只对当天成立）：
            //  否则宿主推送停更后，这里会拿"今天的时钟"去匹配明天的课程行 → 明天课表凭空出现当前课高亮与
            //  随时间推进的进度条（与今天课表一样），因此明日课表一律冻结为纯列表展示。
            if (m.ShowTomorrow) return;
            // 推送新鲜 → 交回宿主驱动（避免双源冲突：Progress 消息由插件每 500ms 推送）
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _modelUtcMs < StaleThresholdMs) return;

            double nowSec = ComputeLocalNowSec();
            if (nowSec < 0) return;

            // 1) 定位当前课（左闭右开：边界点归下一段）
            int classIdx = -1;
            for (int i = 0; i < m.Rows.Count; i++)
            {
                var r = m.Rows[i];
                if (r.EndSec > r.StartSec && nowSec >= r.StartSec && nowSec < r.EndSec) { classIdx = i; break; }
            }

            // 2) 定位当前课间
            FloatScheduleBreakModel? curBreak = null;
            foreach (var b in m.AllBreaks)
            {
                if (b.EndSec > b.StartSec && nowSec >= b.StartSec && nowSec < b.EndSec) { curBreak = b; break; }
            }

            // 3) 进度比例
            double classRatio = 0, breakRatio = 0;
            if (classIdx >= 0)
            {
                var r = m.Rows[classIdx];
                classRatio = Math.Clamp((nowSec - r.StartSec) / (r.EndSec - r.StartSec), 0.0, 1.0);
            }
            if (curBreak != null)
                breakRatio = Math.Clamp((nowSec - curBreak.StartSec) / (curBreak.EndSec - curBreak.StartSec), 0.0, 1.0);

            double breakStartKey = curBreak?.StartSec ?? -1;
            bool stateChanged = classIdx != _localClassIndex || Math.Abs(breakStartKey - _localBreakStart) > 0.001;
            _localClassIndex = classIdx;
            _localBreakStart = breakStartKey;

            if (stateChanged)
            {
                // 状态变化（换课 / 课间开始结束）→ 用本地重算结果重渲染整表
                var local = BuildLocalModel(m, classIdx, curBreak, classRatio, breakRatio);
                RenderModel(local);
            }
            else
            {
                ApplyProgress(classRatio, breakRatio);
            }
        }
        catch { /* 本地推进异常不影响窗口其他能力 */ }
    }

    /// <summary>基于最近一次宿主模型，用本地时间重算出的"当前状态模型"（仅覆盖随状态变化的字段）。</summary>
    static FloatScheduleRenderModel BuildLocalModel(
        FloatScheduleRenderModel src, int classIdx, FloatScheduleBreakModel? curBreak,
        double classRatio, double breakRatio)
    {
        var m = new FloatScheduleRenderModel
        {
            FontSize = src.FontSize,
            FontFamilySource = src.FontFamilySource,
            AccentArgb = src.AccentArgb,
            CardBackgroundArgb = src.CardBackgroundArgb,
            BorderArgb = src.BorderArgb,
            TextArgb = src.TextArgb,
            SubTextArgb = src.SubTextArgb,
            HighlightArgb = src.HighlightArgb,
            BreakRowBackgroundArgb = src.BreakRowBackgroundArgb,
            SeparatorArgb = src.SeparatorArgb,
            ShowTomorrow = src.ShowTomorrow,
            PlaceholderText = src.PlaceholderText,
            Rows = src.Rows,
            CurrentClassIndex = classIdx,
            Break = curBreak,
            ClassProgressRatio = classRatio,
            BreakProgressRatio = breakRatio,
            Anchor = src.Anchor,
        };
        m.SeparatorAfterClassIndex.AddRange(src.SeparatorAfterClassIndex);
        m.AllBreaks.AddRange(src.AllBreaks);
        return m;
    }

    /// <summary>仅重渲染内容（不刷新"数据新鲜度"时间戳，供本地推进使用）。</summary>
    void RenderModel(FloatScheduleRenderModel model)
    {
        // 【空窗期结束】渲染模型到达：立刻收回转圈占位块（材质/内容会整块替换卡片的 Child）
        StopLoadingPlaceholder();
        FloatScheduleRenderer.ApplyCardStyle(_card, model);
        var (root, refs) = FloatScheduleRenderer.Build(model);
        // 高级外观：材质/圆角/边距（卡片级，与进程内同源）。
        // Issue #14：Win10 云母/亚克力不请求系统材质背板 → osBackdrop:false + backdropLayer 走现有画刷链路。
        // 内容内边距内移（材质层铺满整卡，避免非半透明材质出现空心边框）
        FloatScheduleMaterialApplier.Apply(_card, _snap.Material, _snap.MaterialIntensity, _snap.CornerRadius,
            model.CardBackgroundArgb, _snap.CustomBackgroundPath, root,
            osBackdrop: FloatScheduleMaterialApplier.SupportsSystemBackdrop(_snap.Material)
                        && !FloatScheduleMaterialApplier.NeedsDesktopCapture(_snap.Material),
            contentPadding: new Thickness(_snap.MarginLeft, _snap.MarginTop, _snap.MarginRight, _snap.MarginBottom),
            backdropLayer: GlassBackdropLayer(), backdropIsRefracted: _glass.HasContent && _snap.Material == 3);
        FloatScheduleMaterialApplier.ApplyBorder(_card,
            _snap.BorderEnabled && _snap.Material != 3 && _snap.Material != 4,
            _snap.BorderPreset, _snap.BorderColorEnabled, _snap.BorderColor);
        _refs = refs;
        FloatScheduleRenderer.ApplyProgressRatio(refs.ClassProgressHost, refs.ClassProgressIndicator, model.ClassProgressRatio);
        FloatScheduleRenderer.ApplyProgressRatio(refs.BreakProgressHost, refs.BreakProgressIndicator, model.BreakProgressRatio);
        _lastClassRatio = model.ClassProgressRatio;
        _lastBreakRatio = model.BreakProgressRatio;
        PingRenderKeepAlive();   // 内容已重建（画面变化）
    }
}
