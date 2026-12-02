// 悬浮窗"系统材质背板"应用器（共享层：主项目进程内渲染 + 独立进程子进程共用同一份源码）。
// 目标：云母 / 亚克力一律交给系统合成器绘制，卡片侧不再叠加任何自绘层（着色膜 / 亮度膜 / 噪点 / 描边）。
//
// 依据微软官方文档与系统 API：
//   Win11（build ≥ 22000）DWM 系统背板 —— DWM_SYSTEMBACKDROP_TYPE：
//     DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE(38), ...)
//       DWMSBT_MAINWINDOW(2)      = Mica（云母，长驻窗口背板）
//       DWMSBT_TRANSIENTWINDOW(3) = Desktop Acrylic（桌面亚克力，短暂窗口背板）
//       DWMSBT_NONE(1)            = 关闭
//     DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE(20), ...)    深浅主题变体
//     DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE(33), ...)   圆角
//   文档：https://learn.microsoft.com/windows/win32/api/dwmapi/ne-dwmapi-dwm_systembackdrop_type
//
//   Win10（无系统背板 API）—— SetWindowCompositionAttribute + ACCENT_ENABLE_ACRYLICBLURBEHIND：
//     窗口级亚克力（桌面模糊 + GradientColor 着色），云母 = 窗口亚克力 + 卡片级系统亚克力（双层亚克力）。
//     GradientColor 的内存排列是 ABGR（0xAABBGGRR），每通道字节序与 ARGB 相反，必须转换。
using System;
using System.Runtime.InteropServices;

namespace AdvancedTimeIsland.Shared.FloatingSchedule;

/// <summary>
/// 把窗口材质（云母 / 亚克力）直接交给系统合成器：
/// Win11 走 DWM 系统背板，Win10 走窗口级亚克力（AccentPolicy），全程不叠加自定义图层。
/// </summary>
public static class FloatScheduleNativeBackdrop
{
    /// <summary>未应用（调用方回退到 Avalonia 自带透明级别 / 桌面层捕获画刷链路）。</summary>
    public const int ResultNone = 0;
    /// <summary>已应用 Win11 DWM 系统背板。</summary>
    public const int ResultDwm = 1;

    /// <summary>
    /// 系统是否提供 DWM 系统背板（云母 / 桌面亚克力，仅 Win11 build ≥ 22000）。
    /// 【唯一能力真相源】MicaSupported / ResolveOsMaterial / NeedsDesktopCapture 均复用此处。
    /// </summary>
    public static bool DwmBackdropSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    /// <summary>当前系统是否具备原生材质背板能力（= DWM 系统背板；Win10 的窗口级亚克力已弃用）。</summary>
    public static bool SupportsThisSystem => DwmBackdropSupported;

    // ===== DWM 属性 / 取值 =====
    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    const int DWMWA_USE_HOSTBACKDROPBRUSH = 37;

    const int DWMSBT_NONE = 1;
    const int DWMSBT_MAINWINDOW = 2;
    const int DWMSBT_TRANSIENTWINDOW = 3;

    const int DWMWCP_DONOTROUND = 1;
    const int DWMWCP_ROUND = 2;
    const int DWMWCP_ROUNDSMALL = 3;

    /// <summary>
    /// 开启 / 关闭 DWMWA_USE_HOSTBACKDROPBRUSH（Win11）。
    /// 合成材质宿主使用 host backdrop 笔刷时必须开启，否则笔刷只会采到窗口自身内容而不是桌面（与
    /// CompositionMaterial.Avalonia 的 HostBackdropPolicy 同一做法）。
    /// </summary>
    public static void SetHostBackdropBrush(IntPtr hwnd, bool enable)
    {
        if (hwnd == IntPtr.Zero || !DwmBackdropSupported) return;
        int value = enable ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_HOSTBACKDROPBRUSH, ref value, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// 应用系统材质背板。
    /// material：0/其它=关闭系统背板，1=云母，2=亚克力。
    /// tintArgb：0xAARRGGBB 主题卡片色（Win10 着色用，RGB 已随深浅主题）。
    /// cornerRadius：卡片 DIP 圆角（Win11 映射到系统圆角档位）。
    /// 返回 <see cref="ResultNone"/> 时调用方应回退到 Avalonia 自带的透明级别。
    /// </summary>
    // 【保留"申请系统背板"的原始语义】本方法只负责"向系统申请材质背板"，不含策略判断：
    //   Win11 → DWM 系统背板；Win10 → 无系统背板能力，返回 ResultNone。
    //   "Win10 改走桌面层捕获"的策略由调用侧用 NeedsDesktopCapture 判定并短路（见主服务 / 子进程），
    //   不把策略下沉到这层 API 封装里。
    public static int Apply(IntPtr hwnd, int material, bool dark, uint tintArgb, double intensity, double cornerRadius)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows()) return ResultNone;
        if (DwmBackdropSupported) return ApplyDwm(hwnd, material, dark, cornerRadius);
        return ResultNone;   // Win10：无 DWM 系统背板；调用侧应已走 NeedsDesktopCapture 分支
    }

    // Win11：DWM 系统背板。云母=DWM Mica，亚克力=DWM 桌面亚克力，同一次调用顺带设置深浅主题与圆角。
    static int ApplyDwm(IntPtr hwnd, int material, bool dark, double cornerRadius)
    {
        if (material != 1 && material != 2)
        {
            // 非云母/亚克力材质：明确关闭系统背板（兼容"从云母切到半透明"的运行中切换）。
            int none = DWMSBT_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref none, sizeof(int));
            return ResultDwm;
        }

        int darkValue = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkValue, sizeof(int));

        int backdrop = material == 1 ? DWMSBT_MAINWINDOW : DWMSBT_TRANSIENTWINDOW;
        // 官方文档标注最低 22621；22000 早期版本可能返回非 0（失败）→ 交回 Avalonia 兜底。
        if (DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int)) != 0)
            return ResultNone;

        // 系统圆角只有三档（不圆 / 小圆角 / 标准圆角），按卡片圆角就近映射。
        int corner = cornerRadius <= 0.5 ? DWMWCP_DONOTROUND
            : cornerRadius <= 4 ? DWMWCP_ROUNDSMALL
            : DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        return ResultDwm;
    }

}
