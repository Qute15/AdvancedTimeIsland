// Avalonia 11.3 专用的"WinUI 合成材质宿主"：用与 ClassIsland / CompositionMaterial.Avalonia 相同的思路，
// 把材质画进窗口的 Windows.UI.Composition 视觉树（而不是 DWM 系统背板）：
//   ① 取出 Avalonia 11.3 Win32 后端的合成器（WinImpl._glSurface → WinUiCompositedWindowSurface._window
//      → _target / _shared / _visual），在 swapchain 视觉下方插入一个"材质容器视觉"；
//   ② 容器里放一层 SpriteVisual：系统 backdrop 笔刷 + 模糊/饱和度（云母优先壁纸笔刷；
//      模糊配方 / 笔刷创建全部复用 Avalonia 自己的 WinUiCompositionUtils，与它的会话材质同一套 recipe）；
//   ③ 着色层（TintColor × TintOpacity）同样画在合成视觉里（SpriteVisual + 纯色笔刷），与模糊背板同属
//      一张 Windows.UI.Composition 视觉树：这样内容重建 / 交换链重提交时背景不会缺一帧着色（不再闪烁），
//      也避开 11.3 互操作里 CreateColorBrush() 返回裸指针（void*）的问题（改用 CreateColorBrushWithColor）；
//   ④ 材质容器按卡片矩形裁圆角（ICompositor5.CreateRoundedRectangleGeometry +
//      ICompositor6.CreateGeometricClipWithGeometry），并随窗口布局实时跟随；
//   ⑤ Win11 下同时持有 DWMWA_USE_HOSTBACKDROPBRUSH（与 CompositionMaterial.Avalonia 的 HostBackdropPolicy 同款），
//      否则 host backdrop 笔刷只会采到窗口自身内容而不是桌面。
// 全部通过反射访问 Avalonia 11.3 的内部/原生互操作类型（这些类型不是 public API），任何一步失败即返回 false，
// 由调用方回退到系统原生背板（DWM 系统背板 / Win10 窗口级亚克力）。
using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>Avalonia 11.3 上的 WinUI 合成材质宿主（云母 / 亚克力）。</summary>
public static class FloatScheduleWinUi11MaterialHost
{
    static Session? _session;

    // 支持状态：0=未探测 / 1=支持 / -1=永久不支持（非 Windows 或非 Avalonia 11.3）。
    // 【不能一次性 readonly 缓存失败】：本宿主做 QI 依赖 MicroCom.Runtime，而该程序集要等 Avalonia
    //   自己的 WinRT 合成路径跑起来才会被加载。悬浮窗建得越早（启动提速后第一帧就建窗），首次探测越可能
    //   在它被加载之前发生——若把那次失败当永久结论，就会"一启动就回退系统 DWM"（还要等重启才恢复）。
    //   故：永久性原因（平台/版本）直接记 -1，加载时序类原因按 0.5s 限频重试。
    static int _supportState;
    static long _lastProbeTickMs;

    /// <summary>最近一次失败原因（诊断用：宿主日志会带上它）。</summary>
    public static string? LastError { get; internal set; }

    /// <summary>运行中判定不可用（窗口合成器拿不到 / 反射成员缺失）→ 本进程内不再尝试，回退系统原生背板。</summary>
    public static bool Unavailable { get; private set; }

    /// <summary>标记不可用并通知调用方重渲染一次（回退到 DWM 系统背板 / Win10 窗口级亚克力）。</summary>
    public static void MarkUnavailable()
    {
        Unavailable = true;
        CancelPendingRetry();
        Detach();
        try { OnUnavailable?.Invoke(); } catch { }
    }

    /// <summary>不可用时触发（调用方重渲染 → 窗口侧重新应用系统原生背板）。</summary>
    public static Action? OnUnavailable { get; set; }

    /// <summary>合成器就绪时触发（调用方重渲染 → 立刻挂上材质，不必等下一次模型推送）。</summary>
    public static Action? OnRetry { get; set; }

    static TopLevel? _pendingTopLevel;
    static EventHandler? _pendingHandler;
    static int _attachFailures;
    static int _staleRecoveries;

    /// <summary>
    /// 窗口首帧之前合成器还没创建：挂到 <see cref="Layoutable.LayoutUpdated"/> 上，就绪后立刻回调
    /// <see cref="OnRetry"/> 触发一次重渲染，让亚克力 / 云母在启动时"第一帧就出来"而不是等下一次数据推送。
    /// </summary>
    public static void RetryWhenReady(TopLevel topLevel)
    {
        if (!CanUse(1) && !CanUse(2)) return;
        // 旧窗口上的等待必须作废：窗口重建（EnsureWindow）后旧的 topLevel 已不再产生布局回调，
        //   若继续把 _pendingTopLevel 当成"已有等待"，新窗口就永远注册不上 → 材质永远挂不上 → 回退 DWM。
        if (_pendingTopLevel != null && !ReferenceEquals(_pendingTopLevel, topLevel)) CancelPendingRetry();
        if (_pendingTopLevel != null) return;
        void Clear()
        {
            if (_pendingHandler != null) topLevel.LayoutUpdated -= _pendingHandler;
            _pendingHandler = null;
            _pendingTopLevel = null;
        }
        EventHandler handler = null!;
        handler = (_, _) =>
        {
            if (!ReferenceEquals(_pendingTopLevel, topLevel) || !IsWindowReady(topLevel)) return;
            Clear();
            try { OnRetry?.Invoke(); } catch { }
        };
        _pendingTopLevel = topLevel;
        _pendingHandler = handler;
        topLevel.LayoutUpdated += handler;
    }

    static void CancelPendingRetry()
    {
        if (_pendingTopLevel != null && _pendingHandler != null)
        {
            try { _pendingTopLevel.LayoutUpdated -= _pendingHandler; } catch { }
        }
        _pendingHandler = null;
        _pendingTopLevel = null;
    }

    /// <summary>当前 Avalonia 是否为可复刻的 11.3.x（12.x 请走 CompositionMaterial.Avalonia）。</summary>
    public static bool IsSupported => SupportedNow();

    /// <summary>当前是否可尝试（系统 + Avalonia 版本 + 反射成员齐备）。</summary>
    public static bool Available => SupportedNow() && !Unavailable;

    /// <summary>该材质是否应走本宿主（1 云母 / 2 亚克力）。</summary>
    public static bool CanUse(int material) => Available && (material == 1 || material == 2);

    /// <summary>
    /// 窗口的 WinUI 合成器是否已就绪（首帧渲染后才创建 WinUiCompositedWindow）。
    /// 未就绪时调用方应"本次回退、稍后重试"，不要标记为不可用。
    /// </summary>
    public static bool IsWindowReady(TopLevel topLevel) => SupportedNow() && !Unavailable && Session.IsReady(topLevel);

    /// <summary>
    /// 支持性尚无定论（未探测 / 探测因加载时序失败但可重试）。
    /// 窗口侧据此在"还没探出结果"时先别套系统背板，避免一启动就闪出 DWM 再被材质顶掉。
    /// </summary>
    public static bool SupportPending => Volatile.Read(ref _supportState) == 0;

    /// <summary>探测（可重试）：永久性原因记 -1，加载时序类原因保持 0 以便稍后重探。</summary>
    static bool SupportedNow()
    {
        if (Volatile.Read(ref _supportState) == 1) return true;
        if (Volatile.Read(ref _supportState) == -1) return false;
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastProbeTickMs) < 500) return false;   // 限频：最多每 0.5s 探一次
        Volatile.Write(ref _lastProbeTickMs, now);
        if (!Probe()) return false;
        Volatile.Write(ref _supportState, 1);
        return true;
    }

    /// <summary>
    /// 把材质挂到指定窗口（幂等：同一窗口同材质重复调用只更新跟踪）。
    /// 需要窗口已 Show（合成器与 swapchain 视觉在首帧后存在）。模糊背板与着色层都由本宿主在合成视觉里绘制。
    /// Win10 没有云母（也没有模糊壁纸笔刷）→ 用"双重亚克力"：窗口级亚克力（AccentPolicy，见
    /// <see cref="FloatScheduleNativeBackdrop"/>）+ 卡片级合成亚克力（本宿主），两者叠加出接近云母的不透明度。
    /// </summary>
    public static bool TryAttach(TopLevel topLevel, Control card, int material, double cornerRadius, Color tint, double intensity)
    {
        if (!CanUse(material)) return false;
        try
        {
            if (_session != null && _session.IsFor(topLevel) && _session.Material == material)
            {
                // 只是内容重建（新卡片实例）：复用现有材质视觉，只换矩形跟随目标，避免周期性闪烁。
                _session.Rebind(card, cornerRadius, tint, intensity);
                _attachFailures = 0;
                return true;
            }
            Detach();   // 窗口变更 / 材质变化（云母 ↔ 亚克力）→ 重建
            var s = Session.TryCreate(topLevel, card, material, cornerRadius, tint, intensity);
            if (s == null)
            {
                // 正常情况下第一次就该成功：仅在"合成器刚重建"这类单帧时序问题上补一次（下一帧）。
                // 启动窗口期内容忍更多次（宿主启动时渲染目标 / DPI / 主题可能连续重建几轮），
                // 否则一启动就永久回退系统背板（表现为"启动直接到 dwm"）；窗口期外仍按 3 次判死。
                _attachFailures++;
                if (_attachFailures < MaxAttachFailures) RequestRetryNextFrame();
                else MarkUnavailable();
                return false;
            }
            _session = s;
            _attachFailures = 0;
            _staleRecoveries = 0;
            return true;
        }
        catch (Exception ex)
        {
            LastError = "TryAttach: " + ex.Message;
            Detach();
            _attachFailures++;
            if (_attachFailures < MaxAttachFailures) RequestRetryNextFrame();
            else MarkUnavailable();
            return false;
        }
    }

    /// <summary>挂载失败判死阈值：启动窗口期放宽（宿主启动期间合成器可能连续重建），之后收紧。</summary>
    static int MaxAttachFailures => FloatScheduleMaterialApplier.StartupMaterialPending ? 12 : 3;

    static bool _retryScheduled;

    /// <summary>下一帧再试一次（只补一帧的时序差，不做轮询）。</summary>
    static void RequestRetryNextFrame()
    {
        if (_retryScheduled) return;
        _retryScheduled = true;
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            _retryScheduled = false;
            try { OnRetry?.Invoke(); } catch { }
        }, TimeSpan.FromMilliseconds(16), Avalonia.Threading.DispatcherPriority.Render);
    }

    static void RequestRetrySoon() => RequestRetryNextFrame();

    /// <summary>卸载材质（切换材质 / 窗口关闭 / 回退到系统背板时调用）。</summary>
    public static void Detach()
    {
        CancelPendingRetry();
        var s = _session;
        _session = null;
        try { s?.Dispose(); } catch { }
    }

    /// <summary>
    /// 当前是否真的挂着材质（窗口背景由合成视觉绘制）。窗口侧据此决定要不要退回 DWM 系统背板：
    /// 只有"确实挂上了"才敢跳过系统背板，否则会变成既没材质、也没背板的全透明窗口。
    /// </summary>
    public static bool IsAttached(TopLevel topLevel) =>
        _session != null && !_session.Stale && _session.IsFor(topLevel);

    /// <summary>
    /// 当前会话的着色层是否画在合成视觉里。false（着色笔刷创建失败）时调用方必须自己补一层着色，
    /// 否则卡片只剩模糊背板、观感发灰。
    /// </summary>
    public static bool TintInComposition => _session is { Stale: false } s && s.HasTint;

    /// <summary>
    /// 着色不透明度（CI 的 TintOpacity 语义；Win10 的双层亚克力需要更高的不透明度才像云母）。
    /// 合成视觉与 Avalonia 兜底着色层必须用同一套算法，否则切换路径时颜色会跳变。
    /// </summary>
    public static uint ComputeTintArgb(int material, Color tint, double intensity)
    {
        double it = Math.Clamp(intensity, 0, 1);
        double tintOpacity = material == 1
            ? (FloatScheduleNativeBackdrop.DwmBackdropSupported ? 0.24 + 0.28 * it : 0.34 + 0.30 * it)
            : 0.26 + 0.22 * it;
        return ((uint)Math.Round(Math.Clamp(tintOpacity, 0, 1) * 255) << 24)
            | ((uint)tint.R << 16) | ((uint)tint.G << 8) | tint.B;
    }

    /// <summary>
    /// 会话发现挂载点已失效（窗口重建了 WinUiCompositedWindow / 根视觉换了实例）：
    /// 立刻卸载旧会话并触发一次重渲染，由调用方重新挂载——否则背景会永久变全透明且不会回退。
    /// </summary>
    static void NotifyStale()
    {
        Detach();
        _staleRecoveries++;
        // 启动窗口期内容忍更多次重建（宿主启动时渲染目标 / DPI / 主题可能连续重建），
        //   否则一启动就判死回退 DWM；上限仍存在，避免窗口不停重建时无限重挂造成闪烁。
        var limit = FloatScheduleMaterialApplier.StartupMaterialPending ? 20 : 5;
        if (_staleRecoveries <= limit)
        {
            RequestRetrySoon();
            return;
        }
        // 反复失效（窗口在不停重建）→ 放弃合成材质，回退系统背板，避免一直闪烁 / 全透明
        MarkUnavailable();
    }

    static bool Probe()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) { Volatile.Write(ref _supportState, -1); return false; }
            var win32 = typeof(Avalonia.Win32PlatformOptions).Assembly;
            var ver = win32.GetName().Version;
            // 只复刻 11.3.x：12.x 的私有 ABI 不同，且 12.x 直接复用 CompositionMaterial.Avalonia
            if (ver == null || ver.Major != 11 || ver.Minor != 3) { Volatile.Write(ref _supportState, -1); return false; }
            // MicroCom.Runtime 未加载时这里会失败：属加载时序问题，不记永久不支持，稍后重探。
            return Session.ProbeTypes(win32);
        }
        catch (Exception ex) { LastError = "Probe: " + ex.Message; return false; }
    }

    /// <summary>单窗口材质会话：持有材质容器视觉（模糊背板）、圆角裁剪与布局跟随。</summary>
    sealed class Session : IDisposable
    {
        // ===== 反射类型（Avalonia.Win32 内部互操作类型）=====
        static Type? tCompositor, tCompositor5, tCompositor6, tWallpaperBrush;
        static Type? tContainerVisual, tVisualCollection, tVisual, tVisual2;
        static Type? tCompositionBrush, tTarget, tRoundedGeometry, tGeometry, tClip;
        static Type? tSpriteVisual, tColorBrush, tWinRTColor;
        static Type? tSurface, tWindow, tShared, tUtils;
        static MethodInfo? qI;

        const string Ns = "Avalonia.Win32.WinRT.";

        public static bool ProbeTypes(Assembly win32)
        {
            try
            {
                Type Req(string name) => win32.GetType(Ns + name, true)!;
                tCompositor = Req("ICompositor");
                tCompositor5 = Req("ICompositor5");
                tCompositor6 = Req("ICompositor6");
                tWallpaperBrush = Req("ICompositorWithBlurredWallpaperBackdropBrush");
                tContainerVisual = Req("IContainerVisual");
                tVisualCollection = Req("IVisualCollection");
                tVisual = Req("IVisual");
                tVisual2 = Req("IVisual2");
                tCompositionBrush = Req("ICompositionBrush");
                tSpriteVisual = Req("ISpriteVisual");
                tColorBrush = Req("ICompositionColorBrush");
                tWinRTColor = win32.GetType(Ns + "WinRTColor", false);
                tTarget = Req("ICompositionTarget");
                tRoundedGeometry = Req("ICompositionRoundedRectangleGeometry");
                tGeometry = Req("ICompositionGeometry");
                tClip = Req("ICompositionClip");
                tSurface = win32.GetType(Ns + "Composition.WinUiCompositedWindowSurface", true)!;
                tWindow = win32.GetType(Ns + "Composition.WinUiCompositedWindow", true)!;
                tShared = win32.GetType(Ns + "Composition.WinUiCompositionShared", true)!;
                tUtils = win32.GetType(Ns + "Composition.WinUiCompositionUtils", true)!;

                // MicroComRuntime 在独立的 MicroCom.Runtime 程序集里（Avalonia 的 WinRT 互操作依赖它）：
                // 按"已加载 → 按名字加载"两段查找，避免编译期依赖，也避免猜错程序集名导致整个宿主被判不可用。
                Type? runtimeType = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    runtimeType = asm.GetType("MicroCom.Runtime.MicroComRuntime", false);
                    if (runtimeType != null) break;
                }
                foreach (var asmName in new[] { "MicroCom.Runtime", "Avalonia.MicroCom" })
                {
                    if (runtimeType != null) break;
                    try { runtimeType = Assembly.Load(asmName).GetType("MicroCom.Runtime.MicroComRuntime", false); } catch { }
                }
                qI = runtimeType?
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == "QueryInterface" && m.IsGenericMethodDefinition);
                return qI != null;
            }
            catch (Exception ex) { LastError = "ProbeTypes: " + ex.Message; return false; }
        }

        readonly TopLevel _topLevel;
        Control _card;
        readonly object _syncRoot;
        readonly object _rootChildren;
        readonly object _hostVisual;
        readonly object _hostContainer;
        readonly object _blurVisual;
        readonly object? _baseBrush;
        readonly object? _clip;
        readonly object? _geometry;         // ICompositionGeometry（供 CreateGeometricClipWithGeometry）
        readonly object? _roundedGeometry;  // ICompositionRoundedRectangleGeometry（SetCornerRadius / SetSize）
        readonly IntPtr _hwnd;
        readonly bool _ownsHostBackdrop;
        readonly bool _ownsAccentUnderlay;
        readonly int _material;
        readonly object _surface;
        readonly object _window;
        readonly object _compositor;
        object _swapchain;
        readonly object? _tintVisual;
        object? _tintBrush;
        uint _tintArgb;
        bool _stale;
        PixelRect _lastRect = new(-1, -1, 0, 0);
        double _cornerRadius;
        uint _lastAccentArgb;
        double _lastAccentIntensity = -1;

        Session(TopLevel topLevel, Control card, int material, double cornerRadius, object syncRoot, object rootChildren,
            object hostContainer, object hostVisual, object blurVisual, object? baseBrush,
            object? clip, object? geometry, object? roundedGeometry, IntPtr hwnd, bool ownsHostBackdrop, bool ownsAccentUnderlay,
            object surface, object window, object swapchain, object compositor,
            object? tintVisual, object? tintBrush, uint tintArgb)
        {
            _topLevel = topLevel;
            _card = card;
            _material = material;
            _cornerRadius = cornerRadius;
            _syncRoot = syncRoot;
            _rootChildren = rootChildren;
            _hostContainer = hostContainer;
            _hostVisual = hostVisual;
            _blurVisual = blurVisual;
            _baseBrush = baseBrush;
            _clip = clip;
            _geometry = geometry;
            _roundedGeometry = roundedGeometry;
            _hwnd = hwnd;
            _ownsHostBackdrop = ownsHostBackdrop;
            _ownsAccentUnderlay = ownsAccentUnderlay;
            _surface = surface;
            _window = window;
            _swapchain = swapchain;
            _compositor = compositor;
            _tintVisual = tintVisual;
            _tintBrush = tintBrush;
            _tintArgb = tintArgb;
            _topLevel.LayoutUpdated += OnLayoutUpdated;
            UpdateRect();
        }

        public int Material => _material;

        public bool Stale => _stale;

        /// <summary>着色层是否真的画在合成视觉里（false → 调用方需要在 Avalonia 层补一层着色）。</summary>
        public bool HasTint => _tintVisual != null && _tintBrush != null;

        public bool IsFor(TopLevel topLevel, Control card) => ReferenceEquals(_topLevel, topLevel) && ReferenceEquals(_card, card);

        /// <summary>
        /// 内容重建（每次重渲染都会生成新的卡片控件）时更换矩形跟随目标，**不重建材质视觉**：
        /// 否则每次内容重建都会先拆后建，表现为固定周期闪烁一次。
        /// 顺带同步圆角 / 着色（主题或设置变化时只需更新几何与窗口级着色，不必重建）。
        /// </summary>
        public void Rebind(Control card, double cornerRadius, Color tint, double intensity)
        {
            _card = card;
            if (Math.Abs(cornerRadius - _cornerRadius) > 0.01 && _roundedGeometry != null)
            {
                _cornerRadius = cornerRadius;
                Invoke(_roundedGeometry, tRoundedGeometry!, "SetCornerRadius", new Vector2((float)cornerRadius, (float)cornerRadius));
            }
            if (_ownsAccentUnderlay)
            {
                uint argb = ((uint)255 << 24) | ((uint)tint.R << 16) | ((uint)tint.G << 8) | tint.B;
                // 只在着色/强度真的变了才重设（每次重绘都调用窗口级 API 会造成可见闪烁）
                if (argb != _lastAccentArgb || Math.Abs(intensity - _lastAccentIntensity) > 0.01)
                {
                    _lastAccentArgb = argb;
                    _lastAccentIntensity = intensity;
                    bool dark = (tint.R * 0.299 + tint.G * 0.587 + tint.B * 0.114) / 255.0 < 0.5;
                    FloatScheduleNativeBackdrop.Apply(_hwnd, 1, dark, argb, intensity, 0);
                }
            }
            // 着色层同步（主题 / 强度变化）：只换笔刷颜色，不重建视觉
            UpdateTint(tint, intensity);
            // 内容重建后交换链视觉可能已被换掉：立刻重新插到新交换链下方，避免这一帧材质被遮住（背景闪烁）。
            EnsureMountedBelowSwapchain();
            UpdateRect();
        }

        /// <summary>按当前主题 / 强度刷新合成着色层（值未变则零开销返回）。</summary>
        void UpdateTint(Color tint, double intensity)
        {
            uint argb = ComputeTintArgb(_material, tint, intensity);
            if (argb == _tintArgb && _tintBrush != null) return;
            var old = _tintBrush;
            var brush = CreateSolidBrush(_compositor, argb);
            if (brush == null) return;
            if (_tintVisual != null) Invoke(_tintVisual, tSpriteVisual!, "SetBrush", brush);
            _tintBrush = brush;
            _tintArgb = argb;
            DisposeObj(old);
        }

        public bool IsFor(TopLevel topLevel) => ReferenceEquals(_topLevel, topLevel);

        public static bool IsReady(TopLevel topLevel)
        {
            try
            {
                var platform = topLevel.PlatformImpl;
                if (platform == null) return false;
                var surface = Field(platform, "_glSurface");
                if (surface == null || tSurface == null || !tSurface.IsInstanceOfType(surface)) return false;
                var window = Field(surface, "_window");
                if (window == null) return false;
                // 交换链视觉必须已经就绪（InsertBelow 的锚点），否则这次挂载注定失败。
                return Field(window, "_visual") != null && Field(window, "_target") != null;
            }
            catch (Exception ex) { LastError = "IsReady: " + ex.Message; return false; }
        }

        public static Session? TryCreate(TopLevel topLevel, Control card, int material, double cornerRadius, Color tint, double intensity)
        {
            object? container = null, hostVisual = null, blurVisual = null, baseBrush = null;
            object? clip = null, geometry = null, roundedGeometry = null;
            object? tintVisual = null, tintBrush = null;
            bool ownsHostBackdrop = false;
            bool ownsAccentUnderlay = false;
            uint tintArgb = ComputeTintArgb(material, tint, intensity);
            try
            {
                var platform = topLevel.PlatformImpl;
                if (platform == null) return null;
                var surface = Field(platform, "_glSurface");
                if (surface == null || tSurface == null || !tSurface.IsInstanceOfType(surface)) return null;
                var window = Field(surface, "_window");
                if (window == null || tWindow == null || !tWindow.IsInstanceOfType(window)) return null;
                var target = Field(window, "_target");
                var shared = Field(window, "_shared");
                var swapchainVisual = Field(window, "_visual");
                if (target == null || shared == null || swapchainVisual == null) return null;

                var compositor = Property(shared, tShared!, "Compositor");
                var syncRoot = Property(shared, tShared!, "SyncRoot");
                if (compositor == null || syncRoot == null) return null;

                var rootVisual = Property(target, tTarget!, "Root");
                if (rootVisual == null) return null;
                var rootContainer = QI(rootVisual, tContainerVisual!);
                var rootChildren = Property(rootContainer, tContainerVisual!, "Children");
                if (rootChildren == null) return null;

                // 材质容器（绝对尺寸 + 偏移，由 UpdateRect 跟随卡片矩形）
                container = Invoke(compositor, tCompositor!, "CreateContainerVisual");
                if (container == null) return null;
                hostVisual = QI(container, tVisual!);
                var hostChildren = Property(container, tContainerVisual!, "Children");
                if (hostChildren == null) return null;

                // 模糊背板：云母优先"模糊壁纸"笔刷，亚克力用系统 backdrop + 模糊/饱和度（Avalonia 自身 recipe）
                baseBrush = CreateBackdropBrush(compositor, material);
                if (baseBrush == null) return null;
                blurVisual = InvokeStatic(tUtils!, "CreateBlurVisual", compositor, baseBrush);
                if (blurVisual == null) return null;
                Invoke(blurVisual, tVisual!, "SetIsVisible", 1);
                // 让模糊视觉随容器尺寸铺满（容器尺寸 = 卡片矩形）
                var blurVisual2 = QI(blurVisual, tVisual2!);
                Invoke(blurVisual2, tVisual2!, "SetRelativeSizeAdjustment", new Vector2(1f, 1f));
                Invoke(hostChildren, tVisualCollection!, "InsertAtTop", blurVisual);

                // 着色层也画在合成视觉里（SpriteVisual + 纯色笔刷），彻底脱离 Avalonia 帧：
                //   内容重建时交换链可能提交一帧"没有着色"的画面，表现为背景闪烁。
                // 【最佳努力】着色只是"叠色"，拿不到就跳过（不判整次挂载失败）：模糊背板照常工作，
                //   着色改由 Avalonia 层补（调用方查 TintInComposition 决定要不要自己画）。
                try
                {
                    tintVisual = Invoke(compositor, tCompositor!, "CreateSpriteVisual");
                    if (tintVisual != null)
                    {
                        var tintVisual2 = QI(tintVisual, tVisual2!);
                        Invoke(tintVisual2, tVisual2!, "SetRelativeSizeAdjustment", new Vector2(1f, 1f));
                        Invoke(tintVisual, tVisual!, "SetIsVisible", 1);
                        tintBrush = CreateSolidBrush(compositor, tintArgb);
                        if (tintBrush == null)
                        {
                            DisposeObj(tintVisual);
                            tintVisual = null;
                        }
                        else
                        {
                            Invoke(tintVisual, tSpriteVisual!, "SetBrush", tintBrush);
                            Invoke(hostChildren, tVisualCollection!, "InsertAtTop", tintVisual);
                        }
                    }
                }
                catch (Exception ex)
                {
                    LastError = "着色层失败（不影响背板）：" + ex.Message;
                    DisposeObj(tintBrush);
                    DisposeObj(tintVisual);
                    tintVisual = null;
                    tintBrush = null;
                }

                // 圆角裁剪（几何尺寸在 UpdateRect 里随矩形同步）
                var compositor5 = QI(compositor, tCompositor5!);
                var rounded = Invoke(compositor5, tCompositor5!, "CreateRoundedRectangleGeometry");
                if (rounded != null)
                {
                    roundedGeometry = QI(rounded, tRoundedGeometry!);
                    Invoke(roundedGeometry, tRoundedGeometry!, "SetCornerRadius", new Vector2((float)cornerRadius, (float)cornerRadius));
                    geometry = QI(rounded, tGeometry!);
                    var compositor6 = QI(compositor, tCompositor6!);
                    var clipObj = Invoke(compositor6, tCompositor6!, "CreateGeometricClipWithGeometry", geometry);
                    if (clipObj != null)
                    {
                        clip = QI(clipObj, tClip!);
                        Invoke(hostVisual, tVisual!, "SetClip", clip);
                    }
                }

                var hwnd = topLevel.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                // Win11：持有 DWMWA_USE_HOSTBACKDROPBRUSH，让 host backdrop 笔刷采样桌面
                if (hwnd != IntPtr.Zero && FloatScheduleNativeBackdrop.DwmBackdropSupported)
                {
                    FloatScheduleNativeBackdrop.SetHostBackdropBrush(hwnd, true);
                    ownsHostBackdrop = true;
                }
                // Win10 的"云母"：系统既没有壁纸笔刷也没有云母背板 → 双重亚克力。
                //   第一层 = 窗口级亚克力（AccentPolicy，桌面模糊 + 主题着色）；
                //   第二层 = 卡片级合成亚克力（本宿主，见上方的 blur 视觉）。
                if (hwnd != IntPtr.Zero && material == 1 && !FloatScheduleNativeBackdrop.DwmBackdropSupported
                    && FloatScheduleNativeBackdrop.AccentAcrylicSupported)
                {
                    uint argb = ((uint)255 << 24) | ((uint)tint.R << 16) | ((uint)tint.G << 8) | tint.B;
                    bool dark = (tint.R * 0.299 + tint.G * 0.587 + tint.B * 0.114) / 255.0 < 0.5;
                    ownsAccentUnderlay =
                        FloatScheduleNativeBackdrop.Apply(hwnd, 1, dark, argb, intensity, 0) != FloatScheduleNativeBackdrop.ResultNone;
                }

                var session = new Session(topLevel, card, material, cornerRadius, syncRoot, rootChildren,
                    container, hostVisual, blurVisual, baseBrush, clip, geometry, roundedGeometry, hwnd, ownsHostBackdrop, ownsAccentUnderlay,
                    surface, window, swapchainVisual, compositor, tintVisual, tintBrush, tintArgb);

                lock (syncRoot)
                {
                    Invoke(rootChildren, tVisualCollection!, "InsertBelow", hostVisual, swapchainVisual);
                }
                session.UpdateRect();
                return session;
            }
            catch (Exception ex)
            {
                LastError = "TryCreate: " + ex.Message;
                try { if (ownsHostBackdrop) FloatScheduleNativeBackdrop.SetHostBackdropBrush(topLevel.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero, false); } catch { }
                return null;
            }
        }

        void OnLayoutUpdated(object? sender, EventArgs e)
        {
            if (_stale) return;
            if (IsStale())
            {
                // 窗口重建了合成窗口 / 根视觉换了实例：材质视觉已不在当前根视觉里，
                // 继续 UpdateRect 也没用（背景会永久全透明），立刻卸载并请求重挂载。
                _stale = true;
                NotifyStale();
                return;
            }
            EnsureMountedBelowSwapchain();
            UpdateRect();
        }

        /// <summary>
        /// Avalonia 可能重建交换链视觉（窗口内容提交 / 渲染目标重建），此时旧材质视觉仍挂在旧交换链下方，
        /// 新交换链会被插到最上层 → 材质被遮住一帧（表现为背景周期闪烁）。这里检测并重新插到新交换链下方。
        /// </summary>
        void EnsureMountedBelowSwapchain()
        {
            try
            {
                var cur = Field(_window, "_visual");
                if (cur == null || ReferenceEquals(cur, _swapchain)) return;
                lock (_syncRoot) Invoke(_rootChildren, tVisualCollection!, "InsertBelow", _hostVisual, cur);
                _swapchain = cur;
            }
            catch (Exception ex) { LastError = "EnsureMounted: " + ex.Message; }
        }

        /// <summary>挂载点是否已失效（合成表面 / 合成窗口 / 根视觉的 Children 换了实例）。</summary>
        bool IsStale()
        {
            try
            {
                var platform = _topLevel.PlatformImpl;
                if (platform == null) return true;
                // 只比较"托管侧真实持有的对象"（字段里存的就是同一个包装对象）：
                //   合成表面换了（窗口重建 / 渲染后端切换）或合成窗口换了，材质视觉一定跟着作废。
                // 注意：不能比较 Target.Root / IVisualCollection 这类"每次 getter 都新建包装"的对象，
                //   它们的引用恒不相等，会把正常会话判成失效 → 反复卸载重挂 → 最终误判不可用（材质效果消失）。
                var surface = Field(platform, "_glSurface");
                if (surface == null || !ReferenceEquals(surface, _surface)) return true;
                var window = Field(surface, "_window");
                if (window == null || !ReferenceEquals(window, _window)) return true;
                return false;
            }
            // 反射异常一律当作"没失效"：宁可继续用现有会话（UpdateRect 会自然修正），
            //   也不要因为一次反射抖动就把材质卸掉。
            catch { return false; }
        }

        /// <summary>按卡片在当前窗口内的矩形更新材质容器的偏移 / 尺寸 / 裁剪几何。</summary>
        void UpdateRect()
        {
            try
            {
                if (_topLevel.TryGetPlatformHandle()?.Handle is not { } h || h == IntPtr.Zero) return;
                var scale = _topLevel.RenderScaling <= 0 ? 1 : _topLevel.RenderScaling;
                var pos = _card.TranslatePoint(new Point(0, 0), _topLevel);
                if (pos == null) return;
                var size = _card.Bounds.Size;
                if (size.Width <= 0 || size.Height <= 0) return;
                var rect = new PixelRect(
                    (int)Math.Round(pos.Value.X * scale), (int)Math.Round(pos.Value.Y * scale),
                    Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)));
                if (rect == _lastRect) return;
                _lastRect = rect;

                lock (_syncRoot)
                {
                    // 11.3 的 IVisual.SetOffset 是 Vector3（xyz），SetSize 是 Vector2
                    Invoke(_hostVisual, tVisual!, "SetOffset", new Vector3(rect.X, rect.Y, 0));
                    Invoke(_hostVisual, tVisual!, "SetSize", new Vector2(rect.Width, rect.Height));
                    if (_roundedGeometry != null)
                        Invoke(_roundedGeometry, tRoundedGeometry!, "SetSize", new Vector2(rect.Width, rect.Height));
                }
            }
            catch (Exception ex) { LastError = "UpdateRect: " + ex.Message; }
        }

        public void Dispose()
        {
            try { _topLevel.LayoutUpdated -= OnLayoutUpdated; } catch { }
            try
            {
                lock (_syncRoot)
                {
                    Invoke(_rootChildren, tVisualCollection!, "Remove", _hostVisual);
                    DisposeObj(_clip);
                    DisposeObj(_geometry);
                    DisposeObj(_roundedGeometry);
                    DisposeObj(_baseBrush);
                    DisposeObj(_blurVisual);
                    DisposeObj(_tintBrush);
                    DisposeObj(_tintVisual);
                    DisposeObj(_hostVisual);
                    DisposeObj(_hostContainer);
                }
            }
            catch { }
            if (_ownsHostBackdrop)
            {
                try { FloatScheduleNativeBackdrop.SetHostBackdropBrush(_hwnd, false); } catch { }
            }
            if (_ownsAccentUnderlay)
            {
                // 归还窗口级亚克力（第一层），避免切回其它材质后窗口仍带一层桌面模糊
                try { FloatScheduleNativeBackdrop.Apply(_hwnd, 0, false, 0, 0, 0); } catch { }
            }
        }

        // ===== 反射辅助 =====

        static object? CreateBackdropBrush(object compositor, int material)
        {
            if (material == 1 && FloatScheduleNativeBackdrop.DwmBackdropSupported)
            {
                try
                {
                    var wallpaper = QI(compositor, tWallpaperBrush!);
                    var brush = Invoke(wallpaper, tWallpaperBrush!, "TryCreateBlurredWallpaperBackdropBrush");
                    if (brush != null)
                    {
                        var q = QI(brush, tCompositionBrush!);
                        if (q != null) return q;
                    }
                }
                catch (Exception ex) { LastError = "壁纸笔刷失败：" + ex.Message; }
            }
            // 注意：必须用 Avalonia 自己的单段模糊笔刷（σ=30）。
            // 曾经改成"串联两段高斯模糊"来放大半径，实测会让宿主直接卡死（整卡模糊负载翻倍，合成线程被拖死），已回退。
            var acrylic = InvokeStatic(tUtils!, "CreateAcrylicBlurBackdropBrush", compositor);
            return acrylic == null ? null : QI(acrylic, tCompositionBrush!);
        }

        /// <summary>
        /// 创建纯色笔刷。11.3 互操作里 <c>ICompositor.CreateColorBrush()</c> 返回裸指针（void*），
        /// 只有 <c>CreateColorBrushWithColor(WinRTColor*)</c> 能拿到可用的 ICompositionColorBrush；
        /// WinRTColor 是 A,R,G,B 四字节结构体，用托管内存 + Pointer.Box 传指针参数。
        /// </summary>
        static unsafe object? CreateSolidBrush(object compositor, uint argb)
        {
            if (tWinRTColor == null) { LastError = "缺少类型 WinRTColor"; return null; }
            var mem = Marshal.AllocHGlobal(4);
            try
            {
                var p = (byte*)mem;
                p[0] = (byte)(argb >> 24);   // A
                p[1] = (byte)(argb >> 16);   // R
                p[2] = (byte)(argb >> 8);    // G
                p[3] = (byte)argb;           // B
                var boxed = Pointer.Box(p, tWinRTColor.MakePointerType());
                var brush = Invoke(compositor, tCompositor!, "CreateColorBrushWithColor", boxed);
                return brush == null ? null : QI(brush, tColorBrush!);
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        static object? QI(object? value, Type interfaceType)
        {
            if (value == null || qI == null) return null;
            return qI.MakeGenericMethod(interfaceType).Invoke(null, new[] { value });
        }

        static void DisposeObj(object? value)
        {
            try { (value as IDisposable)?.Dispose(); } catch { }
        }

        static object? Field(object target, string name)
        {
            var t = target.GetType();
            while (t != null)
            {
                var f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (f != null) return f.GetValue(target);
                t = t.BaseType;
            }
            return null;
        }

        static object? Property(object? target, Type type, string name)
        {
            if (target == null) return null;
            var prop = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return prop?.GetValue(target);
        }

        static object? Invoke(object? target, Type type, string name, params object?[] args)
        {
            if (target == null) return null;
            var method = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length);
            if (method == null)
            {
                LastError = $"缺少成员 {type.Name}.{name}/{args.Length}";
                return null;
            }
            return method.Invoke(target, args);
        }

        static object? InvokeStatic(Type type, string name, params object?[] args)
        {
            var method = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length);
            if (method == null)
            {
                LastError = $"缺少静态成员 {type.Name}.{name}/{args.Length}";
                return null;
            }
            return method.Invoke(null, args);
        }
    }
}
