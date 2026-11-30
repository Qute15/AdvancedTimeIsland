// 悬浮窗材质的系统能力分流（共享层：只允许 System / Avalonia）。
//
// Issue #14：Win10 19045 开启"云母/亚克力"后桌面壁纸消失，重启后仍会复现。
// 该症状来自"无重定向位图透明窗 + 系统材质背板"的组合：无论是 Avalonia 的
// Mica/AcrylicBlur TransparencyLevelHint、Win10 的 SetWindowCompositionAttribute
// (ACCENT_ENABLE_ACRYLICBLURBEHIND)，还是合成材质宿主的 host backdrop brush，
// 在 Win10 上都会让 DWM 把桌面区域当成背板画布，壁纸因此被整块盖掉。
// 2.0.7.0 改为窗口级亚克力后问题仍在（见 issue 评论），所以这里彻底避开系统背板。
//
// 策略：只有 Windows 11（build >= 22000）才允许系统云母/亚克力；Win10 上
// 云母/亚克力走与液态玻璃共用的抓屏管线：抓卡片背后的真实桌面像素，
// 由卡片层的 BlurEffect + 着色膜近似云母/亚克力观感，不触碰桌面合成层。
// 用户的材质配置保持不变，Win11 行为不变。
using System;
using Avalonia.Controls;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

public static class FloatingScheduleMaterialCompat
{
    /// <summary>只有 Windows 11（22000+）提供真正的系统云母/桌面亚克力背板。</summary>
    public static bool SupportsSystemBackdrop { get; } =
        OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build >= 22000;

    /// <summary>是否允许 OS 提供材质背板（云母 1 / 亚克力 2）。Win10 一律 false。</summary>
    public static bool UseSystemBackdrop(int material)
        => SupportsSystemBackdrop && (material == 1 || material == 2);

    /// <summary>
    /// 是否需要抓屏背景：液态玻璃始终需要；Win10 的云母/亚克力也需要
    /// （因为不再使用系统背板，只能抓桌面像素自绘近似）。
    /// </summary>
    public static bool NeedsCapturedBackdrop(int material)
        => material == 3 || ((material == 1 || material == 2) && !SupportsSystemBackdrop);

    /// <summary>窗口透明级别提示：Win10 只请求普通透明，绝不请求系统材质。</summary>
    public static WindowTransparencyLevel[] TransparencyHints(int material)
        => UseSystemBackdrop(material)
            ? material == 1
                ? new[] { WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None }
                : new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None }
            : new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None };
}
