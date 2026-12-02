// 复用 ClassIsland 的材质实现（与宿主主界面同一套）：CompositionMaterial.Avalonia。
// 宿主 MainWindowBackgroundMaterialControl 的做法是：
//   CompositionMaterialControl（Decrarator：Padding / CornerRadius / FallbackBrush）+ Materials.AcrylicMaterial / MicaMaterial，
//   TintColor 取主题卡片色、TintOpacity 取"背景不透明度"；Win11 下该库自动打开 DWMWA_USE_HOSTBACKDROPBRUSH，
//   把 Windows.UI.Composition 的 host-backdrop 笔刷注入窗口合成树（系统模糊 + 饱和度 recipe），
//   着色 / 噪声等叠加层由该库在 Avalonia 层绘制。
// 约束：该库只有 net8.0 且内部按 Avalonia 私有 ABI 工作（1.1.2 针对 Avalonia 12.1.4），
//   因此这里**全部反射加载**：库不存在 / ABI 不匹配 / 创建失败 / 原生材质未激活，一律返回 null，
//   由调用方回退到上一级实现（Win11 DWM 系统背板 / Win10 窗口级亚克力）。
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// 以反射方式使用 CompositionMaterial.Avalonia 构建与 ClassIsland 完全一致的云母 / 亚克力材质控件。
/// </summary>
public static class FloatScheduleCompositionMaterialHost
{
    /// <summary>运行中判定该库在本机不可用（原生材质未激活）→ 本进程内不再尝试。</summary>
    public static bool Unavailable { get; set; }

    /// <summary>运行时发现原生材质未激活时触发（调用方据此重渲染以回退上一级实现）。</summary>
    public static Action? OnUnavailable { get; set; }

    /// <summary>原生材质丢失但还没到"判死"次数时触发（调用方重渲染 → 重建材质控件，优先挽救而不是直接回退）。</summary>
    public static Action? OnRetry { get; set; }

    static int _rebuilds;

    /// <summary>最近一次不可用原因（诊断用）。</summary>
    public static string? LastError { get; private set; }

    static bool _probed;
    static int _probeAttempts;
    static Type? _controlType;
    static Type? _acrylicType;
    static Type? _micaType;

    /// <summary>当前是否可用于指定材质（1 云母 / 2 亚克力）。</summary>
    public static bool CanUse(int material)
    {
        if (material != 1 && material != 2) return false;
        if (Unavailable) return false;
        return Probe();
    }

    static bool Probe()
    {
        if (_probed) return _controlType != null;
        // 宿主环境里该库可能被加载到**另一个 AssemblyLoadContext**（ClassIsland 自己的主界面在用），
        // 插件自己的 ALC 里 Assembly.Load 会直接 FileNotFound —— net10（ClassIsland 2.1 / Misha）
        // 上就会因此一路回退到系统 DWM。这里先扫"已加载程序集"，再尝试按名加载、最后按路径加载。
        if (++_probeAttempts > 20) _probed = true;
        try
        {
            var asm = FindAssembly();
            if (asm == null) return false;
            _controlType = asm.GetType("CompositionMaterial.Avalonia.CompositionMaterialControl", false);
            _acrylicType = asm.GetType("CompositionMaterial.Avalonia.Materials.AcrylicMaterial", false);
            _micaType = asm.GetType("CompositionMaterial.Avalonia.Materials.MicaMaterial", false);
            if (_controlType != null && _acrylicType != null && _micaType != null)
            {
                _probed = true;
                return true;
            }
            LastError = "库已加载但缺少材质类型（版本不匹配）";
        }
        catch (Exception ex) { LastError = "Probe: " + ex.Message; }
        return false;
    }

    static Assembly? FindAssembly()
    {
        const string name = "CompositionMaterial.Avalonia";
        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase));
        if (loaded != null) return loaded;
        try { return Assembly.Load(name); } catch (Exception ex) { LastError = "Assembly.Load: " + ex.Message; }
        // 插件 ALC 找不到时，再试"插件目录 → 上级目录（宿主目录）"下的同名 DLL
        // （该库随 ClassIsland 一起分发、不是本插件依赖；独立进程渲染时就在宿主的 app 目录里）
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var i = 0; i < 4 && dir != null; i++, dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, name + ".dll");
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
        }
        catch (Exception ex) { LastError = "LoadFrom: " + ex.Message; }
        return null;
    }

    /// <summary>
    /// 创建材质对象（MicaMaterial / AcrylicMaterial）。
    /// 与 <see cref="TryCreate"/> 分开，是为了让调用方**复用**已挂载的材质控件时只替换 Material 实例：
    /// 材质控件一旦离开可视树就会 Dispose 掉合成背板，重建控件必然让背景闪一帧。
    /// </summary>
    public static object? TryCreateMaterial(int material, Color tintColor, double tintOpacity, double intensity)
    {
        if (!CanUse(material)) return null;
        try
        {
            object? materialObj = Activator.CreateInstance(material == 1 ? _micaType! : _acrylicType!);
            if (materialObj == null) return null;
            double it = Math.Clamp(intensity, 0, 1);

            SetProperty(materialObj, "TintColor", tintColor);
            SetProperty(materialObj, "TintOpacity", Math.Clamp(tintOpacity, 0, 1));
            if (material == 1)
            {
                // 云母：宿主用实际主题变体（MicaMaterial.ThemeMode = Auto/Light/Dark）
                bool dark = Luminance(tintColor) < 0.5;
                SetEnumProperty(materialObj, "ThemeMode", dark ? "Dark" : "Light");
            }
            else
            {
                // 亚克力：模糊量与饱和度按强度映射（与 CI 默认值同量级）
                SetProperty(materialObj, "BlurAmount", 12.0 + 28.0 * it);
                SetProperty(materialObj, "Saturation", 1.0 + 0.35 * it);
                SetProperty(materialObj, "NoiseOpacity", 0.02 + 0.02 * it);
            }
            return materialObj;
        }
        catch { return null; }
    }

    /// <summary>替换已复用材质控件的 Material（库内部会走 MaterialChanged，不重建背板）。</summary>
    public static bool SetMaterial(Control control, object material)
    {
        try
        {
            var prop = control.GetType().GetProperty("Material", BindingFlags.Public | BindingFlags.Instance);
            if (prop == null || !prop.CanWrite) return false;
            prop.SetValue(control, material);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 创建材质控件（尚未挂内容，调用方用 <see cref="SetChild"/> 挂上内容）。
    /// tintColor/tintOpacity 与宿主语义一致：tint 取主题卡片色、opacity 取界面"背景不透明度"。
    /// 不可用或创建失败返回 null。
    /// </summary>
    public static Control? TryCreate(int material, CornerRadius cornerRadius, Color tintColor, double tintOpacity, double intensity)
    {
        if (!CanUse(material)) return null;
        try
        {
            var materialObj = TryCreateMaterial(material, tintColor, tintOpacity, intensity);
            if (materialObj == null) return null;

            var control = Activator.CreateInstance(_controlType!) as Control;
            if (control == null) return null;
            SetProperty(control, "Material", materialObj);
            SetProperty(control, "CornerRadius", cornerRadius);
            SetProperty(control, "Padding", default(Thickness));
            // 原生后端不可用时的兜底：主题卡片色半透明（与 CI 的 FallbackBrush 语义一致）
            SetProperty(control, "FallbackBrush", new SolidColorBrush(Color.FromArgb(
                (byte)Math.Round(Math.Clamp(tintOpacity, 0, 1) * 255), tintColor.R, tintColor.G, tintColor.B)));
            WatchNativeState(control);
            return control;
        }
        catch { return null; }
    }

    /// <summary>把内容挂到材质控件（Decrarator.Child）。</summary>
    public static bool SetChild(Control host, Control content)
    {
        try
        {
            var prop = host.GetType().GetProperty("Child", BindingFlags.Public | BindingFlags.Instance);
            if (prop == null || !prop.CanWrite) return false;
            prop.SetValue(host, content);
            return true;
        }
        catch { return false; }
    }

    // 挂到可视树后检查原生后端是否真的激活：未激活（库版本与 Avalonia 私有 ABI 不匹配 / 平台不支持）
    // → 标记不可用并通知调用方重渲染，回退到系统原生背板，避免只剩一块纯色兜底。
    static void WatchNativeState(Control control)
    {
        var checks = 0;
        control.Loaded += (_, _) =>
        {
            if (checks > 0) return;
            // 原生材质在挂到可视树后还要一帧才激活：给几次宽限（共 ~1.2s）再判定"不可用"，
            // 否则 net10 上刚加载就误判，导致一路回退到系统 DWM。
            void Check()
            {
                checks++;
                try
                {
                    var p = _controlType?.GetProperty("IsNativeMaterialActive");
                    if (p?.GetValue(control) is bool active)
                    {
                        if (active) { _rebuilds = 0; return; }
                        if (checks < 4)
                        {
                            DispatcherTimer.RunOnce(Check, TimeSpan.FromMilliseconds(400), DispatcherPriority.Background);
                            return;
                        }
                        if (RecoverOrFallback("IsNativeMaterialActive=false（首次激活失败）")) return;
                        return;
                    }
                    RecoverOrFallback("缺少 IsNativeMaterialActive（库版本过旧）");
                }
                catch (Exception ex) { LastError = "WatchNativeState: " + ex.Message; }
            }
            Dispatcher.UIThread.Post(Check, DispatcherPriority.Background);
        };
        // 激活之后继续巡检：库在窗口重建 / 主题切换 / DPI 变化后可能悄悄丢掉原生材质（表现为背景变全透明）。
        // 先尝试重建材质控件（重渲染）挽救，连续多次仍失活才判定不可用并回退系统原生背板。
        var misses = 0;
        DispatcherTimer? timer = null;
        timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            try
            {
                var p = _controlType?.GetProperty("IsNativeMaterialActive");
                if (p?.GetValue(control) is not bool active) { timer!.Stop(); return; }
                misses = active ? 0 : misses + 1;
                if (misses < 2) return;
                timer!.Stop();
                RecoverOrFallback("IsNativeMaterialActive 运行中变为 false（原生材质丢失）");
            }
            catch { timer!.Stop(); }
        });
        control.DetachedFromVisualTree += (_, _) => timer!.Stop();
    }

    /// <summary>
    /// 原生材质失活的统一处置：先重建材质控件（重渲染）尝试挽救，连续 <see cref="_maxRebuilds"/> 次仍失败
    /// 才判定库不可用并回退系统原生背板——避免"一次抖动就永久降级"，也避免"一直全透明不回退"。
    /// </summary>
    static bool RecoverOrFallback(string reason)
    {
        LastError = reason;
        if (_rebuilds < 2 && OnRetry != null)
        {
            _rebuilds++;
            try { OnRetry(); } catch { }
            return true;
        }
        Unavailable = true;
        try { OnUnavailable?.Invoke(); } catch { }
        return false;
    }

    static void SetProperty(object target, string name, object value)
    {
        var prop = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        if (prop == null || !prop.CanWrite) return;
        var t = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
        object v = value;
        if (t != value.GetType())
        {
            if (t == typeof(double)) v = Convert.ToDouble(value);
            else if (t == typeof(float)) v = Convert.ToSingle(value);
        }
        prop.SetValue(target, v);
    }

    static void SetEnumProperty(object target, string name, string valueName)
    {
        var prop = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        if (prop == null || !prop.CanWrite || !prop.PropertyType.IsEnum) return;
        try { prop.SetValue(target, Enum.Parse(prop.PropertyType, valueName, true)); } catch { }
    }

    static double Luminance(Color c) => (c.R * 0.299 + c.G * 0.587 + c.B * 0.114) / 255.0;
}
