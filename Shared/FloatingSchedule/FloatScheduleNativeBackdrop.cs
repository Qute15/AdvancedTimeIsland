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
    /// <summary>未应用（调用方回退到 Avalonia 自带透明级别）。</summary>
    public const int ResultNone = 0;
    /// <summary>已应用 Win11 DWM 系统背板。</summary>
    public const int ResultDwm = 1;
    /// <summary>已应用 Win10 窗口级亚克力（SetWindowCompositionAttribute）。</summary>
    public const int ResultAccent = 2;

    /// <summary>系统是否提供 DWM 系统背板（云母 / 桌面亚克力，仅 Win11）。</summary>
    public static bool DwmBackdropSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    /// <summary>系统是否支持窗口级亚克力着色策略（Win10 1803+）。</summary>
    public static bool AccentAcrylicSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134);

    /// <summary>当前系统是否具备任一原生材质背板能力（DWM 系统背板 / 窗口级亚克力）。</summary>
    public static bool SupportsThisSystem => DwmBackdropSupported || AccentAcrylicSupported;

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

    // ===== Win10 窗口着色属性 =====
    const int WCA_ACCENT_POLICY = 19;
    const int ACCENT_DISABLED = 0;
    const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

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

    [StructLayout(LayoutKind.Sequential)]
    struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public IntPtr SizeOfData;
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    /// <summary>
    /// 应用系统材质背板。
    /// material：0/其它=关闭系统背板，1=云母，2=亚克力。
    /// tintArgb：0xAARRGGBB 主题卡片色（Win10 着色用，RGB 已随深浅主题）。
    /// cornerRadius：卡片 DIP 圆角（Win11 映射到系统圆角档位）。
    /// 返回 <see cref="ResultNone"/> 时调用方应回退到 Avalonia 自带的透明级别。
    /// </summary>
    public static int Apply(IntPtr hwnd, int material, bool dark, uint tintArgb, double intensity, double cornerRadius)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows()) return ResultNone;
        if (DwmBackdropSupported) return ApplyDwm(hwnd, material, dark, cornerRadius);
        // Issue #14：Win10 上不再调用 SetWindowCompositionAttribute 申请窗口级亚克力。
        // ACCENT_ENABLE_ACRYLICBLURBEHIND 会让 DWM 把无重定向位图透明窗所在桌面区域
        // 当成材质背板画布，壁纸因此整块消失（2.0.7.0 的"双层亚克力"仍会复现）。
        // 此处直接放弃系统背板，让调用方回退到抓屏自绘近似；Win11 路径不受影响。
        return ResultNone;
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

    // Win10：窗口级亚克力（桌面模糊 + 着色）。云母取更高不透明度，配合卡片级系统亚克力构成"双层亚克力"。
    static int ApplyAccent(IntPtr hwnd, int material, uint tintArgb, double intensity)
    {
        if (material != 1 && material != 2)
        {
            SetAccent(hwnd, ACCENT_DISABLED, 0);
            return ResultAccent;
        }

        double it = Math.Clamp(intensity, 0, 1);
        double alpha = material == 1 ? 0.84 + 0.12 * it : 0.58 + 0.20 * it;
        byte a = (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255);
        byte r = (byte)((tintArgb >> 16) & 0xFF);
        byte g = (byte)((tintArgb >> 8) & 0xFF);
        byte b = (byte)(tintArgb & 0xFF);
        uint gradient = ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;   // ABGR
        SetAccent(hwnd, ACCENT_ENABLE_ACRYLICBLURBEHIND, gradient);
        return ResultAccent;
    }

    static void SetAccent(IntPtr hwnd, int state, uint gradient)
    {
        var policy = new AccentPolicy { AccentState = state, AccentFlags = 2, GradientColor = gradient };
        int size = Marshal.SizeOf<AccentPolicy>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new WindowCompositionAttributeData { Attribute = WCA_ACCENT_POLICY, Data = ptr, SizeOfData = new IntPtr(size) };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }
}
