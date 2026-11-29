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

    static bool _probed;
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
        _probed = true;
        try
        {
            var asm = Assembly.Load("CompositionMaterial.Avalonia");
            _controlType = asm.GetType("CompositionMaterial.Avalonia.CompositionMaterialControl", false);
            _acrylicType = asm.GetType("CompositionMaterial.Avalonia.Materials.AcrylicMaterial", false);
            _micaType = asm.GetType("CompositionMaterial.Avalonia.Materials.MicaMaterial", false);
        }
        catch { }
        return _controlType != null && _acrylicType != null && _micaType != null;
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
        bool checkedOnce = false;
        control.Loaded += (_, _) =>
        {
            if (checkedOnce) return;
            checkedOnce = true;
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    var p = _controlType?.GetProperty("IsNativeMaterialActive");
                    if (p?.GetValue(control) is bool active && !active)
                    {
                        Unavailable = true;
                        try { OnUnavailable?.Invoke(); } catch { }
                    }
                }
                catch { }
            }, DispatcherPriority.Background);
        };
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
