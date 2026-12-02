// 时间表悬浮窗"高级外观"材质应用器（独立进程模式共享层）。
// 约束：只允许 using System / Avalonia；不引用 ClassIsland.*/PluginSettings/ThemeHelper——
// 以便同一份源码同时编入主项目（进程内渲染）与 AdvancedTimeIslandFloatSchedule 子进程。
// 输入全部为插件侧解析后的终态参数（材质枚举 int / 强度 / 圆角 / tint ARGB / 图片路径 / 内容控件）。
//
// 【三条独立管线】依据微软 / 苹果一手规格，把云母、亚克力、液态玻璃拆成三条独立管线，
// 不再是"同一图层栈只换强度系数"（那样必然表现为"同效果的不同强度"）：
//   1 云母    ：优先复用 ClassIsland 宿主同款 CompositionMaterial.Avalonia（MicaMaterial）；
//               库不可用时退回系统原生背板（Win11 DWM Mica；Win10 无云母 → 双层原生亚克力）
//   2 亚克力  ：优先 CompositionMaterial.Avalonia（AcrylicMaterial，Win11 host backdrop 笔刷 + 着色/噪声层）；
//               库不可用时退回系统原生背板（Win11 DWM Desktop Acrylic / Win10 窗口级亚克力），卡片零自绘层
//   3 液态玻璃：Apple 取向"透镜折射而非模糊"——背景保持清晰 + 极低 tint + 强 1px 镜面 rim
//               + 顶部镜面高光带 + 边缘透镜内发光 + 暖冷错位色散（真实窗口刻意不做系统模糊）
using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// 把卡片 Border 的背景层按所选材质装配：
/// 0 半透明(纯色) / 1 云母 / 2 亚克力 / 3 液态玻璃 / 4 古卷(竹简代码纹理) / 5 自定义图片。
/// content 为渲染器产出的内容控件，本方法负责把它挂到卡片下。
/// </summary>
public static class FloatScheduleMaterialApplier
{
    /// <summary>系统是否提供云母背板（仅 Windows 11 build ≥ 22000；Win10 无云母）。</summary>
    public static bool MicaSupported { get; } =
        OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build >= 22000;

    /// <summary>
    /// 材质在"系统侧"的实际实现：云母在无云母的系统（Win10）上回退为亚克力（2）。
    /// 实际绘制由 <see cref="FloatScheduleNativeBackdrop"/> 直接调用系统 API 完成
    /// （Win11：DWM 系统背板；Win10：窗口级亚克力 + 卡片级系统亚克力），不使用自绘背景。
    /// </summary>
    public static int ResolveOsMaterial(int material) =>
        material == 1 && !MicaSupported ? 2 : material;

    /// <summary>该材质是否需要系统合成背板（云母 / 亚克力；云母在 Win10 由亚克力回退承接）。</summary>
    public static bool SupportsSystemBackdrop(int material) => material == 1 || material == 2;

    /// <summary>
    /// 背景透卡模糊半径（px）——各材质的核心物理差异之一，供编辑器预览按其模糊自绘背景：
    /// 云母中轻（壁纸轻模糊，取向为"壁纸着色"而非"透视模糊"）、亚克力中等（背景可辨）、液态玻璃≈0（保持清晰，Apple 取向为折射而非模糊）。
    /// </summary>
    public static double BackdropBlurFor(int material, double intensity)
    {
        double it = Math.Clamp(intensity, 0, 1);
        return material switch
        {
            1 => 8.0 + 10.0 * it,    // 云母 8~18（壁纸轻模糊）
            2 => 8.0 + 14.0 * it,    // 亚克力 8~22
            3 => 0.0,                // 液态玻璃：不做模糊（鸿蒙风格只有边缘折射，中部直接透明）
            _ => 0.0,
        };
    }

    /// <summary>
    /// 把材质应用到卡片 Border（就地修改 Background/Child）。
    /// osBackdrop=true 表示当前宿主是"透明窗口 + 可拿到系统材质背板"（真实悬浮窗进程内/子进程），
    ///   云母 走窗口级系统云母背板（Win11 DWM Mica），卡片零自绘层；
    ///   Win10 无云母 → 双重亚克力（窗口级系统亚克力 + 卡片级系统亚克力，不新增自定义层）；
    ///   亚克力 走系统桌面亚克力（Win11 DWM Desktop Acrylic / Win10 窗口级亚克力），卡片零自绘层；
    ///   系统背板的实际调用见 <see cref="FloatScheduleNativeBackdrop"/>。
    /// osBackdrop=false 表示不透明宿主（编辑器预览）——系统材质采不到背后画面，改走自绘玻璃图层。
    /// 液态玻璃无论何种宿主都走自绘"折射"管线（真实窗口刻意不启用系统模糊，Apple 取向）。
    /// backdropLayer 为调用方（编辑器）提供的"背景透卡"控件（承载被模糊的示例背景），仅 osBackdrop=false 时使用。
    /// </summary>
    public static void Apply(Border card, int material, double intensity, double corner, uint tintArgb, string? imagePath, Control content, bool osBackdrop = false, Thickness contentPadding = default, Control? backdropLayer = null, bool backdropIsRefracted = false)
    {
        var cr = new CornerRadius(Math.Max(0, corner));
        var tint = FloatScheduleRenderer.FromArgb(tintArgb);
        card.CornerRadius = cr;
        // 材质层必须铺满整卡（含原 Padding 区域），否则 card.Background=null 时会出现「1px 描边 + 透明空隙 + 内容」的空心框。
        // 做法：card.Padding 归零；内容内边距改由内层容器承载。
        card.Padding = new Thickness(0);
        // 非云母/亚克力时释放复用的材质控件缓存（旧控件随可视树替换自然卸载）。
        if (material != 1 && material != 2) ResetCompositionMaterialCache();
        // 非云母/亚克力（或非真实窗口）时卸载 11.3 合成材质视觉，避免材质残留在窗口里。
        if (osBackdrop && material != 1 && material != 2)
        {
            FloatScheduleWinUi11MaterialHost.Detach();
            ResetMaterialAttached();
        }
        // 云母 / 亚克力每次重绘都重新判定"是否真的挂上"，窗口侧据此决定要不要补 DWM 背板。
        else if (osBackdrop)
        {
            ResetMaterialAttached();
            if (_startupRenders < int.MaxValue) _startupRenders++;
        }
        Control inner = content;
        if (contentPadding.Left > 0 || contentPadding.Top > 0 || contentPadding.Right > 0 || contentPadding.Bottom > 0)
            inner = new Border { Padding = contentPadding, Child = content };

        switch (material)
        {
            case 1: // 云母（Avalonia 11.3 走合成材质宿主；12.x 复用 CI 的 CompositionMaterial；都不可用走系统原生背板）
                // 用全透明画刷而不是 null：null 的 Border 不参与命中测试，空白区域会直接把指针漏给窗口，
                // 导致「按在没有文字的地方拖不动」以及悬停进出失效；透明画刷不影响材质透出。
                card.Background = Brushes.Transparent;
                card.Child = !osBackdrop
                    ? BuildMica(inner, cr, tint, intensity, PrepareBackdrop(backdropLayer, 1, intensity))
                    : BuildWinUi11Material(card, inner, 1, tint, intensity, cr)
                      ?? BuildCompositionMaterial(inner, cr, 1, tint, intensity)
                      ?? (MicaSupported
                          ? BuildOsNativeBackdrop(inner)                          // Win11：DWM 云母，卡片零自绘层
                          : BuildOsDoubleAcrylic(inner, cr, tint, intensity));    // Win10：双层原生亚克力
                break;
            case 2: // 亚克力（Avalonia 11.3 合成材质宿主 → CI 的库 → 系统原生材质）
                card.Background = Brushes.Transparent;
                card.Child = osBackdrop
                    ? BuildWinUi11Material(card, inner, 2, tint, intensity, cr)
                      ?? BuildCompositionMaterial(inner, cr, 2, tint, intensity)
                      ?? BuildOsNativeBackdrop(inner)   // Win11 DWM 桌面亚克力 / Win10 窗口级亚克力
                    : BuildAcrylic(inner, cr, tint, intensity, PrepareBackdrop(backdropLayer, 2, intensity));
                break;
            case 3: // 液态玻璃（Apple 折射取向，始终自绘）
                card.Background = Brushes.Transparent;
                card.Child = BuildLiquidGlass(inner, cr, tint, intensity, PrepareBackdrop(backdropLayer, 3, intensity), backdropIsRefracted);
                break;
            case 4: // 古卷（竹简）
                card.Background = BuildBambooBrush();
                card.Child = BuildBamboo(inner, cr);
                break;
            case 5: // 自定义图片
                var img = TryImageBrush(imagePath);
                if (img != null) { card.Background = img; card.Child = inner; }
                else { card.Background = new SolidColorBrush(tint); card.Child = inner; } // 无效路径回退半透明
                break;
            default: // 0 半透明
                card.Background = new SolidColorBrush(tint);
                card.Child = inner;
                break;
        }
    }

    // 给调用方提供的背景透卡按材质设置模糊半径（三材质差异的核心之一）；半径为 0 时不加 Effect（省一次 Skia 模糊）。
    static Control? PrepareBackdrop(Control? backdrop, int material, double intensity)
    {
        if (backdrop == null) return null;
        double r = BackdropBlurFor(material, intensity);
        if (r > 0.4) backdrop.Effect = new BlurEffect { Radius = r };
        return backdrop;
    }

    // ===== 真实悬浮窗：系统合成材质路径（透明窗口 + 系统材质背板）=====
    // 材质本身完全由系统合成器绘制（Win11：DWM 系统背板；Win10：窗口级亚克力，见 FloatScheduleNativeBackdrop），
    // 因此卡片侧**不叠加任何自绘层**：不着色膜、不亮度膜、不噪点、不加描边。
    // 注意：卡片仍保留 Transparent 背景（命中测试需要），内容直接铺在上面。
    private static Control BuildOsNativeBackdrop(Control content) => content;

    // Win10 无云母 → "双重亚克力"：窗口级系统亚克力（AccentPolicy，见 FloatScheduleNativeBackdrop）
    //   + 卡片级系统亚克力（Avalonia 原生 ExperimentalAcrylicBorder）叠加出更接近云母的不透明度。
    //   仅这两层原生亚克力，不额外添加高光 / 噪点 / 描边等自定义层。
    private static Control BuildOsDoubleAcrylic(Control content, CornerRadius cr, Color tint, double intensity)
    {
        double it = Math.Clamp(intensity, 0, 1);
        var mat = new ExperimentalAcrylicMaterial
        {
            TintColor = tint,
            TintOpacity = 0.26 + 0.26 * it,
            MaterialOpacity = 0.42 + 0.24 * it,
        };
        var grid = new Grid();
        grid.Children.Add(new ExperimentalAcrylicBorder { CornerRadius = cr, Material = mat });
        grid.Children.Add(content);
        return grid;
    }

    // Avalonia 11.3：把云母 / 亚克力画进窗口的 WinUI 合成视觉树（与 CI 同思路，见 FloatScheduleWinUi11MaterialHost）。
    // 模糊背板与着色层都在合成视觉里绘制，卡片侧不再叠加任何自绘层。
    // 拿不到窗口 / 合成器时返回 null，由调用方回退下一级。
    static Control? BuildWinUi11Material(Border card, Control content, int material, Color tint, double intensity, CornerRadius cr)
    {
        if (!FloatScheduleWinUi11MaterialHost.CanUse(material)) return null;
        var top = TopLevel.GetTopLevel(card);
        if (top == null) return null;   // 窗口尚未就绪：本次先回退（不标记不可用，下一次渲染再试）
        // 首帧之前 WinUiCompositedWindow 还没创建：注册一次性重试，合成器一就绪立刻重渲染并挂上材质，
        // 避免启动后要等下一次数据推送（约 1 秒）才看到亚克力 / 云母。
        if (!FloatScheduleWinUi11MaterialHost.IsWindowReady(top))
        {
            FloatScheduleWinUi11MaterialHost.RetryWhenReady(top);
            return null;
        }
        double it = Math.Clamp(intensity, 0, 1);
        if (!FloatScheduleWinUi11MaterialHost.TryAttach(top, card, material, cr.TopLeft, tint, it))
            return null;   // 失败由宿主自己重试/判死，这里只回退本次绘制（窗口侧会补 DWM 背板）
        _winUi11Attached = true;
        // 着色层优先由合成视觉绘制（与模糊背板同在 Windows.UI.Composition 视觉树里）：内容重建时交换链
        //   不会提交"没有着色"的一帧，也就不会背景周期性闪烁。
        //   只有在合成着色层创建失败（TintInComposition=false）时才由 Avalonia 补一层，避免只剩模糊背板发灰。
        if (FloatScheduleWinUi11MaterialHost.TintInComposition) return content;
        return WrapAvaloniaTint(content, material, tint, it, cr);
    }

    /// <summary>合成着色层不可用时的兜底：在 Avalonia 层叠一层着色 Border（与合成视觉同一套不透明度算法）。</summary>
    static Control WrapAvaloniaTint(Control content, int material, Color tint, double intensity, CornerRadius cr)
    {
        uint argb = FloatScheduleWinUi11MaterialHost.ComputeTintArgb(material, tint, intensity);
        var grid = new Grid();
        grid.Children.Add(new Border
        {
            CornerRadius = cr,
            IsHitTestVisible = false,
            Background = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb)),
        });
        grid.Children.Add(content);
        return grid;
    }

    // 复用 ClassIsland 的材质实现（CompositionMaterial.Avalonia）：库不可用 / 创建失败返回 null，
    // 由调用方回退到系统原生材质（Win11 DWM 系统背板 / Win10 窗口级亚克力）。
    // tint 取主题卡片色、TintOpacity 按强度映射（与 CI 的 BackgroundOpacity 语义一致）。
    //
    // 【必须复用材质控件】该库在 OnDetachedFromVisualTree 里 Dispose 掉合成背板，
    //   而悬浮窗每 5s 整表重建一次（FloatingScheduleService 的 5s 硬刷新）、每次重建都会生成全新的内容控件树。
    //   若每次都 new 一个材质控件，旧控件被移出可视树 → 背板被拆 → 新控件要等下一帧才挂上，
    //   表现为"背景（材质层）周期性地闪一下"（net8 走系统 DWM 背板，与内容无关，所以不闪；只有 net10 有问题）。
    //   故：材质控件按（窗口 + 材质 + 圆角）缓存复用，重建时只换它的 Child；着色/强度变化只换 Material 实例。
    static Control? _cmControl;
    static TopLevel? _cmTop;
    static int _cmMaterial = -1;
    static CornerRadius _cmCorner;
    static Color _cmTint;
    static double _cmTintOpacity = double.NaN;
    static double _cmIntensity = double.NaN;

    static Control? BuildCompositionMaterial(Control content, CornerRadius cr, int material, Color tint, double intensity)
    {
        if (!FloatScheduleCompositionMaterialHost.CanUse(material)) return null;
        double it = Math.Clamp(intensity, 0, 1);
        double tintOpacity = material == 1 ? 0.30 + 0.35 * it : 0.34 + 0.24 * it;
        var top = TopLevel.GetTopLevel(content);
        if (_cmControl != null && ReferenceEquals(_cmTop, top) && _cmMaterial == material && _cmCorner.Equals(cr))
        {
            if (!SameMaterialParams(tint, tintOpacity, it))
            {
                var mat = FloatScheduleCompositionMaterialHost.TryCreateMaterial(material, tint, tintOpacity, it);
                if (mat == null || !FloatScheduleCompositionMaterialHost.SetMaterial(_cmControl, mat))
                {
                    ResetCompositionMaterialCache();
                    return null;
                }
                RememberMaterialParams(tint, tintOpacity, it);
            }
            if (FloatScheduleCompositionMaterialHost.SetChild(_cmControl, content))
            {
                _libraryAttached = true;
                return _cmControl;
            }
            ResetCompositionMaterialCache();
        }
        var ctrl = FloatScheduleCompositionMaterialHost.TryCreate(material, cr, tint, tintOpacity, it);
        if (ctrl == null) return null;
        if (!FloatScheduleCompositionMaterialHost.SetChild(ctrl, content)) return null;
        _libraryAttached = true;
        _cmControl = ctrl;
        _cmTop = top;
        _cmMaterial = material;
        _cmCorner = cr;
        RememberMaterialParams(tint, tintOpacity, it);
        return ctrl;
    }

    static bool SameMaterialParams(Color tint, double tintOpacity, double intensity) =>
        _cmTint == tint
        && Math.Abs(_cmTintOpacity - tintOpacity) < 0.005
        && Math.Abs(_cmIntensity - intensity) < 0.005;

    static void RememberMaterialParams(Color tint, double tintOpacity, double intensity)
    {
        _cmTint = tint;
        _cmTintOpacity = tintOpacity;
        _cmIntensity = intensity;
    }

    /// <summary>释放材质控件缓存（切到非云母/亚克力、窗口重建时调用；旧控件随可视树替换自然卸载）。</summary>
    static void ResetCompositionMaterialCache()
    {
        _cmControl = null;
        _cmTop = null;
        _cmMaterial = -1;
        _cmCorner = default;
        _cmTintOpacity = double.NaN;
        _cmIntensity = double.NaN;
    }

    // 最近一次 Apply 里"材质是否真的挂上了窗口"（窗口侧据此决定要不要退回系统 DWM 背板，
    // 避免"没材质又没背板"的全透明窗口）。
    static bool _winUi11Attached;
    static bool _libraryAttached;

    /// <summary>当前窗口背景是否由合成材质接管（云母 / 亚克力确实挂上了）。</summary>
    public static bool MaterialAttached => _winUi11Attached || _libraryAttached;

    static int _startupRenders;

    /// <summary>
    /// 启动早期的"材质待挂载"窗口期（约前 60 次重绘）：合成器要到窗口首帧之后才创建，此时材质还没挂上，
    /// 但也不该马上退回 DWM 背板（否则表现为"一启动就是系统 DWM"）。窗口侧据此在窗口期内保持纯 Transparent，
    /// 把"退回系统背板"延后到窗口期结束仍没挂上材质时才做。
    /// </summary>
    public static bool StartupMaterialPending => _startupRenders < 60;

    /// <summary>材质卸载 / 切换时清零（避免窗口侧继续跳过 DWM 背板）。</summary>
    public static void ResetMaterialAttached()
    {
        _winUi11Attached = false;
        _libraryAttached = false;
    }

    /// <summary>
    /// 该材质是否走 CI 同款 CompositionMaterial（窗口侧据此不再应用 DWM 系统背板 / 窗口级亚克力，
    /// 因为该库自己会在 Win11 打开 DWMWA_USE_HOSTBACKDROPBRUSH 并注入合成笔刷）。
    /// </summary>
    public static bool PrefersCompositionMaterial(int material) =>
        (material == 1 || material == 2) && FloatScheduleCompositionMaterialHost.CanUse(material);

    /// <summary>
    /// 该材质是否由"窗口内合成材质"接管（Avalonia 12.x 的 CompositionMaterial.Avalonia，或 11.3 的合成材质宿主）。
    /// 这两种情况窗口都必须保持纯 Transparent，且不能再应用 DWM 系统背板 / 窗口级亚克力。
    /// </summary>
    public static bool PrefersNativeCompositionMaterial(int material) =>
        PrefersCompositionMaterial(material)
        || FloatScheduleWinUi11MaterialHost.CanUse(material)
        // 11.3 宿主还没探出结论（启动早期 MicroCom.Runtime 尚未加载）时也按"要走合成材质"处理：
        //   否则第一帧就会先套上系统 DWM 背板，随后材质挂上再撤掉，表现为"启动直接到 dwm"。
        || (FloatScheduleWinUi11MaterialHost.SupportPending && (material == 1 || material == 2));

    // ===== 编辑器预览：自绘路径（背景透卡由调用方提供，承载被模糊的示例背景）=====
    // 1 云母（预览）：编辑器为不透明窗口，采不到系统云母背板 → 用示例壁纸（轻模糊）近似"壁纸底"，
    //   再叠着色膜 / 亮度膜 / 柔和内描边，观感对齐真实云母（比"重模糊"更近"壁纸着色、非透视模糊"）。
    private static Control BuildMica(Control content, CornerRadius cr, Color tint, double intensity, Control? backdrop)
    {
        double it = Math.Clamp(intensity, 0, 1);
        var grid = new Grid();
        if (backdrop != null) grid.Children.Add(backdrop);                       // ① 示例壁纸（轻模糊）
        grid.Children.Add(new Border { CornerRadius = cr, Background = Solid(WithAlpha(tint, 0.30 + 0.35 * it)) });   // ② 着色膜
        grid.Children.Add(new Border { CornerRadius = cr, IsHitTestVisible = false, Background = Solid(0x0A, 0xFF, 0xFF, 0xFF) });   // ③ 亮度膜
        grid.Children.Add(Ring(cr, 1, 0x2E, 0xFF, 0xFF, 0xFF));   // ④ 柔和内描边
        grid.Children.Add(content);                                              // ⑤ 内容置顶
        return grid;
    }

    // 2 亚克力：对齐 Win11 官方五层配方——背景 → 模糊 → 亮度/对比层 → tint 覆盖，外加 1px 柔和内描边。
    // （官方配方里的"噪点"层已按用户要求移除：此前用的是 4px 周期点阵，缩放后呈明显规则点阵，观感差。）
    private static Control BuildAcrylic(Control content, CornerRadius cr, Color tint, double intensity, Control? backdrop)
    {
        double it = Math.Clamp(intensity, 0, 1);
        var grid = new Grid();
        if (backdrop != null) grid.Children.Add(backdrop);                       // ① 背景 + 模糊（中等，背景色彩可辨）
        grid.Children.Add(new Border { CornerRadius = cr, Background = Solid(WithAlpha(tint, 0.34 + 0.24 * it)) });   // ② tint 覆盖层
        grid.Children.Add(new Border { CornerRadius = cr, IsHitTestVisible = false, Background = Solid(0x0A, 0xFF, 0xFF, 0xFF) });   // ③ 亮度层（α≈10/255）
        grid.Children.Add(new Border { CornerRadius = cr, IsHitTestVisible = false, Background = BuildNoiseBrush() });   // ④ 噪声层（官方 ~2%，非周期纹理）
        grid.Children.Add(Ring(cr, 1, 0x2E, 0xFF, 0xFF, 0xFF));   // ⑤ 柔和内描边
        grid.Children.Add(content);                                              // ⑥ 内容置顶
        return grid;
    }

    // 3 液态玻璃：Apple 取向"透镜折射而非模糊"——背景清晰 + 极低 tint + 强镜面 rim + 顶部高光 + 边缘透镜 + 暖冷色散。
    // refracted=true 表示 backdrop 已是"真实 SDF 折射 + 色散 + 镜面高光"烘焙好的位图（编辑器预览路径），
    //   此时不再叠近似的透镜环/色散描边，只保留 tint 与顶部镜面高光（真机无背景纹理可采样，仍走近似层）。
    private static Control BuildLiquidGlass(Control content, CornerRadius cr, Color tint, double intensity, Control? backdrop, bool refracted = false)
    {
        double it = Math.Clamp(intensity, 0, 1);
        var grid = new Grid();
        if (backdrop != null) grid.Children.Add(backdrop);                       // ① 背景（真实折射位图 / 清晰背景）
        if (!refracted)
        {
            // 近似路径（尚未拿到折射位图）：保留低透明度的卡片 tint 作为底色。
            grid.Children.Add(new Border { CornerRadius = cr, Background = Solid(WithAlpha(tint, 0.10 + 0.14 * it)) });
        }
        // 真实折射路径不再叠任何 tint/白膜：直接显示折射位图本身（仅保留镜面 rim 与顶部高光）。
        if (!refracted)
        {
            // 无真实折射时（真机悬浮窗）用描边环近似"边缘聚光"；编辑器预览已由折射核心烘焙高光，跳过
            grid.Children.Add(Ring(cr, 3, (byte)(0.16 * 255 * (0.7 + 0.3 * it)), 214, 232, 255));
            grid.Children.Add(Ring(cr, 1.5, (byte)(0.34 * 255 * (0.7 + 0.3 * it)), 226, 240, 255));
            // 暖冷错位色散：1px 内框左上偏暖、右下偏冷（近似玻璃色散）
            grid.Children.Add(new Border
            {
                CornerRadius = cr, IsHitTestVisible = false, Margin = new Thickness(1), BorderThickness = new Thickness(1),
                BorderBrush = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0x20, 0xFF, 0xD2, 0xA8), 0),
                        new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.5),
                        new GradientStop(Color.FromArgb(0x20, 0xB4, 0xDE, 0xFF), 1),
                    }
                }
            });
        }
        grid.Children.Add(Ring(cr, 1, refracted ? (byte)0x2E : (byte)(0x66 + 0x33 * it), 0xFF, 0xFF, 0xFF));   // ⑤ 1px 镜面 rim（折射路径 α=0x2E 对齐 Apple CSS 的 border rgba(255,255,255,0.18)）
        // ⑥ 顶部镜面高光：必须**沿圆角弧线**走，不能用"顶部对齐 + 固定高度 2.5px 的色条"——
        //    条本身高度远小于圆角半径，Border 只能把圆角压成扁椭圆，两端于是露出一段不跟弧线的直线（用户反馈的"白线不契合圆角"）。
        //    改为 1px 边框 + 自上而下快速衰减的白色渐变：高光只落在顶边与左右上圆角，随弧线自然弯折。
        grid.Children.Add(new Border
        {
            CornerRadius = cr,
            IsHitTestVisible = false,
            BorderThickness = new Thickness(1),
            BorderBrush = MakeTopEdgeHighlightBrush(refracted ? 0.30 : 0.6 + 0.4 * it),
        });   // ⑥ 顶部镜面高光（折射路径 α≈0.25 对齐 inset 0 1px 0 rgba(255,255,255,0.25)）
        if (!refracted) // 真折射路径已由折射核心烘焙对角高光，不再叠 sheen
            grid.Children.Add(new Border { CornerRadius = cr, IsHitTestVisible = false, Background = MakeSheenBrush(0.75 + 0.25 * it) });
        grid.Children.Add(content);                                              // ⑧ 内容置顶
        return grid;
    }

    /// <summary>
    /// 装饰边框：按预设设定卡片 BorderBrush/BorderThickness（自定义色优先，否则预设主色）。
    /// </summary>
    public static void ApplyBorder(Border card, bool enabled, int preset, bool colorEnabled, uint color)
    {
        if (!enabled) { card.BorderThickness = new Thickness(0); return; }
        var (thickness, defaultColor) = preset switch
        {
            0 => (8.0, Color.FromRgb(0xB8, 0x86, 0x0B)),   // 画框 暖金
            1 => (10.0, Color.FromRgb(0x6B, 0x4A, 0x2B)),  // 黑板 木框
            2 => (6.0, Color.FromRgb(0xBF, 0xE0, 0xFF)),   // Win7 玻璃蓝白
            3 => (6.0, Color.FromRgb(0x0A, 0x5A, 0xC0)),   // XP 蓝
            4 => (1.0, Color.FromRgb(0x88, 0x88, 0x88)),   // Win10 冷灰
            5 => (1.0, Color.FromArgb(0xAA, 0x9A, 0x9A, 0x9A)), // Win11 半透明细
            6 => (1.5, Color.FromRgb(0xD0, 0xD0, 0xD0)),   // HarmonyOS 细
            _ => (4.0, Color.FromRgb(0xB8, 0x86, 0x0B)),
        };
        card.BorderThickness = new Thickness(thickness);
        card.BorderBrush = new SolidColorBrush(colorEnabled ? FloatScheduleRenderer.FromArgb(color) : defaultColor);
    }

    // ===== 图层工具 =====

    static Color WithAlpha(Color c, double a) => Color.FromArgb((byte)Math.Round(Math.Clamp(a, 0, 1) * 255), c.R, c.G, c.B);
    static SolidColorBrush Solid(byte a, byte r, byte g, byte b) => new(Color.FromArgb(a, r, g, b));
    static SolidColorBrush Solid(Color c) => new(c);

    // Win11 亚克力官方配方里的"噪声层"（官方约 2%）：128×128 程序化随机纹理，固定种子 → 图案稳定不闪。
    // 关键：必须是**非周期**噪声（官方用的是 noise.png 位图）。之前那版是 4px 周期点阵，
    // 在 125%~150% 显示缩放下被放大成肉眼可见的规则网格（用户报的"点阵"就是它），已弃用。
    static IImageBrush? _noiseBrush;
    private static IBrush? BuildNoiseBrush()
    {
        if (_noiseBrush != null) return _noiseBrush;
        const int N = 128;
        var buf = new byte[N * N * 4];       // BGRA(Premul)
        uint s = 0x12345678u;                // 固定种子
        for (int i = 0; i < N * N; i++)
        {
            s = s * 1664525u + 1013904223u;
            uint r = s;
            s = s * 1664525u + 1013904223u;
            byte a = (byte)((s >> 24) & 0x0F);              // α 0~15（峰值 ~6%、平均 ~3%，与官方 ~2% 同量级）
            bool light = (r & 0x10000) != 0;               // 明/暗噪声各半
            int o = i * 4;
            // Premul 约束：RGB ≤ α；亮噪声 RGB=α，暗噪声 RGB=0
            if (light) { buf[o] = a; buf[o + 1] = a; buf[o + 2] = a; }
            buf[o + 3] = a;
        }
        var bmp = new WriteableBitmap(new PixelSize(N, N), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = bmp.Lock()) Marshal.Copy(buf, 0, fb.Address, buf.Length);
        _noiseBrush = new ImageBrush(bmp)
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
            DestinationRect = new RelativeRect(0, 0, N, N, RelativeUnit.Absolute),
        };
        return _noiseBrush;
    }

    // 边缘光用「描边环」而非径向填充：径向渐变默认半径 0.5（内切椭圆），其末段颜色会在
    //   椭圆之外的四角三角区被钳制而把整块填白（此前卡片发灰发白的根因），故一律改用描边环。
    static Border Ring(CornerRadius cr, double thickness, byte a, byte r, byte g, byte b)
        => new()
        {
            CornerRadius = cr,
            IsHitTestVisible = false,
            BorderThickness = new Thickness(thickness),
            BorderBrush = new SolidColorBrush(Color.FromArgb(a, r, g, b)),
        };

    // 顶部镜面高光（贴在 1px 边框上，沿圆角走）：顶边最亮，向下约 18% 高度内快速衰减到全透明，
    // 因此只有顶边与左右上圆角会亮，左右两侧中下段与底边不会出现多余亮线。
    private static LinearGradientBrush MakeTopEdgeHighlightBrush(double strength)
    {
        byte a0 = (byte)Math.Clamp((int)(255 * 0.82 * Math.Clamp(strength, 0, 1)), 0, 255);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(a0, 0xFF, 0xFF, 0xFF), 0),
                new GradientStop(Color.FromArgb((byte)(a0 * 0.55), 0xFF, 0xFF, 0xFF), 0.06),
                new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.18),
            }
        };
    }

    // sheen 对角高光：左上亮白 → 中部透明 → 右下微蓝。
    private static LinearGradientBrush MakeSheenBrush(double strength)
    {
        byte wh = (byte)Math.Clamp((int)(255 * 0.20 * strength), 0, 255);
        byte bl = (byte)Math.Clamp((int)(255 * 0.12 * strength), 0, 255);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(wh, 0xFF, 0xFF, 0xFF), 0),
                new GradientStop(Color.FromArgb(0, 0xFF, 0xFF, 0xFF), 0.5),
                new GradientStop(Color.FromArgb(bl, 150, 195, 255), 1),
            }
        };
    }

    // 古卷竹简：竖向竹条用平铺 DrawingBrush 作卡片背景；此处叠"天头地脚"暗边 + 两道横向编绳（比例行定位）。
    private static Control BuildBamboo(Control content, CornerRadius cr)
    {
        // 5 行：天头(*) 编绳(Auto) 中段(*) 编绳(Auto) 地脚(*)，编绳按 28%/72% 近似分布。
        var ropeGrid = new Grid
        {
            IsHitTestVisible = false,
            RowDefinitions = RowDefinitions.Parse("28*,2,44*,2,26*"),
        };
        var ropeBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x4A, 0x32, 0x14));   // 编绳：降低不透明度避免压字
        var rope1 = new Border { Background = ropeBrush, Height = 2, VerticalAlignment = VerticalAlignment.Stretch };
        Grid.SetRow(rope1, 1);
        var rope2 = new Border { Background = ropeBrush, Height = 2, VerticalAlignment = VerticalAlignment.Stretch };
        Grid.SetRow(rope2, 3);
        ropeGrid.Children.Add(rope1);
        ropeGrid.Children.Add(rope2);

        var grid = new Grid();
        grid.Children.Add(ropeGrid);
        // 天头地脚暗边
        grid.Children.Add(new Border
        {
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Top,
            Height = 14,
            CornerRadius = new CornerRadius(cr.TopLeft, cr.TopRight, 0, 0),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.FromArgb(0x55, 0x5A, 0x40, 0x18), 0), new GradientStop(Color.FromArgb(0x00, 0x5A, 0x40, 0x18), 1) }
            }
        });
        grid.Children.Add(new Border
        {
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Bottom,
            Height = 14,
            CornerRadius = new CornerRadius(0, 0, cr.BottomLeft, cr.BottomRight),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.FromArgb(0x55, 0x5A, 0x40, 0x18), 0), new GradientStop(Color.FromArgb(0x00, 0x5A, 0x40, 0x18), 1) }
            }
        });
        grid.Children.Add(content);
        return grid;
    }

    // 竹条平铺画刷：单片宽 22，竖向竹纹（中间亮、两侧暗的横向渐变）+ 竹片间深色缝。
    private static IBrush BuildBambooBrush()
    {
        var slatW = 22.0;
        var baseGrad = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(slatW, 0, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0xC9, 0xB0, 0x74), 0.0),
                new GradientStop(Color.FromRgb(0xE6, 0xD3, 0xA6), 0.5),
                new GradientStop(Color.FromRgb(0xC9, 0xB0, 0x74), 1.0),
            }
        };
        var dg = new DrawingGroup();
        dg.Children.Add(new GeometryDrawing
        {
            Brush = baseGrad,
            Geometry = new RectangleGeometry(new Rect(0, 0, slatW - 2, 20))
        });
        // 竹片间深色缝（右侧 2px）
        dg.Children.Add(new GeometryDrawing
        {
            Brush = new SolidColorBrush(Color.FromRgb(0x6E, 0x52, 0x24)),
            Geometry = new RectangleGeometry(new Rect(slatW - 2, 0, 2, 20))
        });
        return new DrawingBrush(dg)
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
            DestinationRect = new RelativeRect(0, 0, slatW, 20, RelativeUnit.Absolute),
        };
    }

    private static ImageBrush? TryImageBrush(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!System.IO.File.Exists(path)) return null;
            var bmp = new Avalonia.Media.Imaging.Bitmap(path);
            return new ImageBrush(bmp)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
            };
        }
        catch { return null; }
    }
}
