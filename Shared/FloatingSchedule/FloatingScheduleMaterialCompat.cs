// 悬浮窗材质的系统能力分流（共享层：只允许 System / Avalonia）。
//
// Issue #14：Win10 19045 开启"云母"后桌面壁纸消失。根因是窗口把 Mica 写进
// TransparencyLevelHint，Avalonia 在无系统云母的 Win10 上仍可能给
// WS_EX_NOREDIRECTIONBITMAP 透明窗盖一层系统背板，把桌面区域变成灰黑纯色。
//
// 原生 Mica 需要 Windows 11（build 22000+）。Win10 上云母/亚克力一律改为：
//   - 窗口保持普通 Transparent，不请求任何系统背板；
//   - 卡片背景由 FloatScheduleGlassBackdrop 抓桌面原图 + Avalonia BlurEffect 模糊 + 着色膜近似。
// 这样既保留观感，也不会触碰桌面合成层。
using System;
using Avalonia.Controls;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

public static class FloatingScheduleMaterialCompat
{
    /// <summary>Windows 11（22000+）才提供真正的系统云母/亚克力背板。</summary>
    public static bool SupportsSystemBackdrop { get; } =
        OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build >= 22000;

    /// <summary>是否可以让 OS 提供材质背板（云母 1 / 亚克力 2）。</summary>
    public static bool UseSystemBackdrop(int material)
        => SupportsSystemBackdrop && (material == 1 || material == 2);

    /// <summary>是否需要抓屏自绘背景：液态玻璃始终需要；Win10 的云母/亚克力也需要。</summary>
    public static bool NeedsCapturedBackdrop(int material)
        => material == 3 || ((material == 1 || material == 2) && !SupportsSystemBackdrop);

    /// <summary>窗口透明级别提示：Win10 一律只请求普通透明，绝不请求系统材质。</summary>
    public static WindowTransparencyLevel[] TransparencyHints(int material)
        => UseSystemBackdrop(material)
            ? material == 1
                ? new[] { WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None }
                : new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None }
            : new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None };
}
