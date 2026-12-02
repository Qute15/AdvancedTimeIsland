// 时间表悬浮窗"独立进程模式"宿主侧服务（运行于 ClassIsland 进程内）。
// 职责：
//  1. 命名管道服务器（固定名，插件侧为 Server）：子进程为 Client，"跟随启停=关"时幸存的子进程
//     可在 ClassIsland 重启后自动重连（adopt），恢复数据推送；
//  2. 子进程生命周期：启动（含随机进程名副本）、意外退出限频重启、强制重启、模式关闭/插件退出时终止；
//  3. 数据推送：缓存最新 settings/model/visible，连接建立时以 Init 一次性补发，之后增量推送；
//  4. 状态机：Off/Starting/Connected/Frozen/Failed，供设置页状态文本展示；失败自动回退进程内渲染。
// 仅 Windows 生效；非 Windows 平台 ShouldUseIndependent() 恒为 false（设置页整组禁用）。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdvancedTimeIsland.Models;
using AdvancedTimeIsland.Shared.FloatingSchedule;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AdvancedTimeIsland.Services;

public class FloatScheduleHostProcessService : IHostedService, IDisposable
{
    public enum ChildStatus { Off, Starting, Connected, Frozen, Failed }

    /// <summary>
    /// 随本插件包分发的子进程 exe 所编译对应的 Avalonia 大版本（与 AdvancedTimeIsland.csproj /
    /// 子进程 csproj 的 AvaloniaVersion 一一对应）。Avalonia 跨代二进制不兼容，独立进程必须与宿主精确配对：
    /// 用它和宿主运行时实际加载的 Avalonia 大版本比对，即可提前判定"插件包装错了"。
    /// </summary>
#if NET10_0_OR_GREATER
    private const int ExpectedChildAvaloniaMajor = 12;   // net10.0 包 → Avalonia 12.x（ClassIsland 2.1.x / FA3）
#else
    private const int ExpectedChildAvaloniaMajor = 11;   // net8.0 包  → Avalonia 11.x（ClassIsland 2.0.x / FA2）
#endif

    /// <summary>宿主进程当前实际加载的 Avalonia 大版本（0 = 取不到，调用方应跳过校验）。</summary>
    private static int GetHostAvaloniaMajor()
    {
        try { return typeof(Avalonia.Application).Assembly.GetName().Version?.Major ?? 0; }
        catch { return 0; }
    }

    // ===================== 子进程 .NET 运行时预检（自包含宿主适配）=====================
    //  背景：子进程是 framework-dependent（<SelfContained>false</SelfContained>），
    //  hostfxr 必须能在"机器全局 dotnet root"里找到 shared\Microsoft.NETCore.App\<版本>。
    //  自包含部署的 ClassIsland 把运行时平铺在自身程序目录（含 coreclr.dll），那不是合法的 dotnet root 布局，
    //  子进程无法复用 → 独立进程模式在这类机器（如无全局 .NET 的 Win8.1）上根本起不来。
    //  判定策略（宁可放行、不要误伤）：
    //   1) 宿主自身就是框架依赖（程序目录无 coreclr.dll）→ 说明机器上必有全局运行时 → 直接放行；
    //   2) 宿主是自包含 → 才去查找全局 dotnet root（环境变量 / 官方安装目录 / PATH）中的
    //      Microsoft.NETCore.App，主版本 >= 子进程要求即放行（子进程 RollForward=LatestMajor，可用更高版本）；
    //   3) 任何异常/取不到信息 → 放行（避免把本可用的机器误判为不可用，仅回退到旧行为）。
    private static bool HostIsSelfContained()
    {
        try { return File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll")); }
        catch { return false; }
    }

#if NET10_0_OR_GREATER
    /// <summary>子进程 TFM 要求的最低 .NET 运行时主版本（net10.0 包 → 10）。</summary>
    private const int ChildRequiredRuntimeMajor = 10;
#else
    /// <summary>子进程 TFM 要求的最低 .NET 运行时主版本（net8.0 包 → 8）。</summary>
    private const int ChildRequiredRuntimeMajor = 8;
#endif

    /// <summary>
    /// 用户主动"重启"时放行一次预检：运行时可能装在非标准目录（预检枚举不到），
    /// 让用户显式重试仍能走真实 spawn（失败也只是回到原有超时/重试行为），避免预检误伤。
    /// </summary>
    private int _skipRuntimePreflightOnce;

    private bool TakeSkipRuntimePreflight() => Interlocked.Exchange(ref _skipRuntimePreflightOnce, 0) != 0;

    /// <summary>
    /// 预检：机器上是否存在可供 framework-dependent 子进程使用的**全局** .NET 运行时。
    /// 返回 false 时通过 <paramref name="issue"/> 给出可直接展示给用户的原因。
    /// </summary>
    private static bool HasUsableChildRuntime(out string issue)
    {
        issue = "";
        try
        {
            // 宿主是框架依赖 → 全局运行时必然存在（子进程与宿主用同一套解析规则）
            if (!HostIsSelfContained()) return true;

            foreach (var root in EnumerateDotnetRoots())
            {
                var shared = Path.Combine(root, "shared", "Microsoft.NETCore.App");
                if (!Directory.Exists(shared)) continue;
                foreach (var dir in Directory.EnumerateDirectories(shared))
                {
                    var name = Path.GetFileName(dir);
                    var dot = name.IndexOf('.');
                    if (dot <= 0) continue;
                    if (int.TryParse(name.AsSpan(0, dot), out var major) && major >= ChildRequiredRuntimeMajor)
                        return true;
                }
            }

            issue = $"机器上未找到 .NET {ChildRequiredRuntimeMajor}+ 运行时（ClassIsland 为自包含部署时，"
                    + "独立子进程无法借用其自带运行时）：请安装 .NET "
                    + $"{ChildRequiredRuntimeMajor} 或更高版本运行时后重试独立进程模式";
            return false;
        }
        catch (Exception ex)
        {
            // 预检本身异常 → 放行（不误伤有运行库的机器）
            issue = "预检异常（已放行）：" + ex.Message;
            return true;
        }
    }

    /// <summary>枚举可能的全局 dotnet 安装根目录（环境变量 → 官方默认安装位置 → PATH 中的 dotnet.exe）。</summary>
    private static IEnumerable<string> EnumerateDotnetRoots()
    {
        foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_ROOT(x64)", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64" })
        {
            var v = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(v)) yield return v;
        }

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "dotnet");
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(pf86)) yield return Path.Combine(pf86, "dotnet");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local)) yield return Path.Combine(local, "Microsoft", "dotnet");

        // PATH 中存在 dotnet.exe 的目录（便携/自定义安装）
        foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (p.Length == 0) continue;
            var ok = false;
            try { ok = File.Exists(Path.Combine(p, "dotnet.exe")); } catch { }
            if (ok) yield return p;
        }
    }

    // 子进程 stderr 环形缓存（诊断用，只保留前 2KB）：启动阶段失败时用于给出真实原因。
    private readonly StringBuilder _childStderr = new();
    private const int ChildStderrMaxChars = 2000;

    /// <summary>取子进程 stderr 的简短摘要（供状态文本展示；过长则截断）。无内容返回 null。</summary>
    private string? TakeChildStderrSummary()
    {
        string s;
        lock (_childStderr) s = _childStderr.ToString().Trim();
        if (s.Length == 0) return null;
        // 压成单行并截断，避免设置页状态文本被多行堆栈撑开
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        return s.Length > 300 ? s[..300] + "…" : s;
    }

    /// <summary>供设置页读取状态（DI 单例，构造时写入）。</summary>
    public static FloatScheduleHostProcessService? Instance { get; private set; }

    private readonly PluginSettings _settings;
    private readonly ILogger<FloatScheduleHostProcessService> _logger;

    private readonly object _stateLock = new();
    private readonly object _writeLock = new();

    private NamedPipeServerStream? _pipeServer;
    private StreamWriter? _writer;
    private CancellationTokenSource? _cts;
    // 【诊断修复 6】_childProcess / _stopRequested 会被启动线程、ThreadPool(Exited)、UI 线程交叉读写，
    // 加 volatile 保证可见性，避免"旧值判定"导致的重复重启/状态抖动。
    private volatile Process? _childProcess;
    private volatile bool _stopRequested;       // 主动停止（关闭模式/插件退出），抑制 Exited 自动重启
    private volatile bool _pipeConnected;
    private volatile int _childPid = -1;   // Ready 回报的真实 PID（adopt 场景没有 Process 句柄）

    // 缓存：连接建立（含 adopt 重连）时以 Init 一次性补发，保证子进程永远能拿到最新数据
    private FloatScheduleWindowSettings? _cachedSettings;
    private FloatScheduleRenderModel? _cachedModel;
    private bool _cachedVisible = true;

    // 失败判定/限频重启：3 次/30s
    private readonly Queue<long> _startTicks = new();
    private const int MaxStartAttempts = 3;
    private static readonly TimeSpan StartAttemptWindow = TimeSpan.FromSeconds(30);
    private const int ReadyTimeoutMs = 20000;

    private string? _failReason;

    public event Action? Connected;
    public event Action<int, int>? PositionReported;
    /// <summary>子进程回报的卡片尺寸（DIP，宽/高）：插件据此记忆"退出时的窗口大小"。</summary>
    public event Action<double, double>? SizeReported;
    public event Action? StatusChanged;
    /// <summary>用户在子进程托盘图标点了"退出"（上层据此关闭悬浮时间表相关设置）。</summary>
    public event Action? ExitRequestedByUser;
    /// <summary>子进程托盘菜单命令（动作名见 FloatScheduleTrayCommand；上层据此打开设置页/切层级/复位/重启）。</summary>
    public event Action<string>? CommandRequested;

    public FloatScheduleHostProcessService(PluginSettings settings, ILogger<FloatScheduleHostProcessService> logger)
    {
        _settings = settings;
        _logger = logger;
        Instance = this;
    }

    // ===================== 对外状态 =====================

    public ChildStatus Status { get; private set; } = ChildStatus.Off;
    public bool IsChildConnected => _pipeConnected;

    /// <summary>独立进程模式是否应生效：开关开 + Windows + 未失败。子进程未连接时 FloatingScheduleService 仍走进程内渲染。</summary>
    public bool ShouldUseIndependent() =>
        _settings.FloatingScheduleIndependentProcess && OperatingSystem.IsWindows() && Status != ChildStatus.Failed;

    public string StatusText
    {
        get
        {
            if (!_settings.FloatingScheduleIndependentProcess) return "未启用";
            if (!OperatingSystem.IsWindows()) return "仅 Windows 支持";
            return Status switch
            {
                ChildStatus.Starting => "启动中...",
                ChildStatus.Connected => "已连接" + FormatConnectedPidSuffix(),
                ChildStatus.Frozen => "冻结中（ClassIsland 已退出，本地继续走进度）",
                ChildStatus.Failed => "失败：" + (_failReason ?? "未知原因") + "（已回退进程内渲染）",
                _ => "未启用",
            };
        }
    }

    /// <summary>连接状态的 PID 后缀：优先用子进程 Ready 握手上报的 PID（adopt 场景没有 Process 句柄），
    ///  其次用本服务跟踪的进程句柄；两者都拿不到时不显示 PID
    ///  （避免出现 "已连接 (PID -1)" 这类无意义文案）。</summary>
    private string FormatConnectedPidSuffix()
    {
        int pid = _childPid;
        if (pid <= 0)
        {
            var p = _childProcess;
            try { if (p != null && !p.HasExited) pid = p.Id; } catch { pid = -1; }
        }
        return pid > 0 ? $" (PID {pid})" : "";
    }

    private void SetStatus(ChildStatus s, string? failReason = null)
    {
        ChildStatus old;
        lock (_stateLock)
        {
            old = Status;
            if (Status == s && (failReason == null || _failReason == failReason)) return;
            Status = s;
            if (failReason != null) _failReason = failReason;
            if (s != ChildStatus.Failed) _failReason = null;
        }
        // 状态变迁日志：便于现场核对"重启期间状态是否单调（Off→Starting→Connected）"、定位抖动来源
        _logger.LogDebug("FloatSchedule 子进程状态: {Old} -> {New}{Reason}",
            old, s, failReason == null ? "" : "（" + failReason + "）");
        try { StatusChanged?.Invoke(); } catch { }
    }

    // ===================== 生命周期 =====================
    // 【启动必须不依赖 StartAsync 被调用】0=尚未启动，1=已启动；StartAsync 与 EnsureStartedFallback 竞争，
    //  只有先到者真正执行 StartCore。原因见 EnsureStartedFallback 注释（Win8.1 上实测的宿主启动中断）。
    private int _startInvoked;

    /// <summary>宿主启动流程是否已调用过 StartAsync（含兜底启动），供启动兜底判定是否仍需救援。</summary>
    public bool IsStarted => Volatile.Read(ref _startInvoked) == 1;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _startInvoked, 1) == 1) return Task.CompletedTask;
        StartCore(cancellationToken);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 启动兜底：ClassIsland 用 Generic Host 启动，<c>Host.StartAsync()</c> 按 IHostedService 注册顺序依次 await，
    /// <b>任一服务抛异常即中止后续启动</b>（实测 2026-09，Windows 8.1 + ClassIsland 2.1.0.1：MediaIsland 依赖的
    /// Windows.Media.Control 在 Win8.1 上不存在）→ 注册在其后的本服务 StartAsync 永不执行：管道服务器不监听、
    /// 子进程不启动、独立程序更新提示也不会发出，且日志中无任何本插件报错。
    /// 由 Plugin.Initialize 延迟调用本方法补齐启动；幂等（宿主已正常启动则直接返回）。
    /// 必须早于 FloatingScheduleService 的兜底（管道监听先就绪，见 Plugin 中的调用顺序）。
    /// </summary>
    public void EnsureStartedFallback()
    {
        if (Interlocked.Exchange(ref _startInvoked, 1) == 1) return;
        _logger.LogWarning("宿主未启动本服务（Host.StartAsync 可能被其它插件的 IHostedService 异常中断），改用兜底启动悬浮窗独立进程服务");
        StartCore(CancellationToken.None);
    }

    private void StartCore(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // 【启动速度】插件包内 exe 的 28MB SHA256 改到后台线程计算，不再占用宿主 Host.StartAsync 链。
        //   【修复：adopt 路径下旧子进程永不被淘汰】该指纹仍必须在子进程 Init 前就绪：
        //   走 adopt 时不会 spawn，原先该字段为空 → Init 里 ExeStamp 为空 → 子进程跳过版本自检
        //   → 插件更新后旧构建的子进程永久存活，用户始终看到旧悬浮窗行为。
        //   现在由同一后台任务同时完成"算指纹"和"更新提示"，Init 发送前会 await 该任务（见管道握手处）。
        _packagedStampTask = Task.Run(ComputePackagedStampAndNotify);
        if (ShouldUseIndependent())
        {
            EnsureAcceptLoopRunning();
            _ = EnsureChildAsync();
        }
        // 【健康看门狗】与开关状态无关地常驻：模式可能在运行中才被打开，且它正是"子进程失联后无人拉起"的兜底
        StartHealthWatchdog();
    }

    // ===================== 独立程序（子进程 exe）更新提示 =====================
    //  触发条件：插件包内 AdvancedTimeIslandFloatSchedule.exe 的**内容哈希**与上次提示时记录的不一致。
    //  为什么用内容哈希而不是"长度 + 最后写入时间"：插件包解压/复制会刷新文件写入时间，
    //    用时间戳会"每次启动都判定为已更新"→ 反复弹通知；内容哈希只在二进制真的变了时才变化。
    //  持久化标记保证同一版本只提示一次；发送失败也不重试（避免变成每次启动骚扰）。

    /// <summary>插件包内随包分发的子进程 exe 路径（不存在时返回 null，如不含该 exe 的 WPF 发行包）。</summary>
    private static string? GetPackagedExePath()
    {
        try
        {
            var srcDir = Path.GetDirectoryName(typeof(FloatScheduleHostProcessService).Assembly.Location);
            if (string.IsNullOrEmpty(srcDir)) return null;
            var srcExe = Path.Combine(srcDir, "AdvancedTimeIslandFloatSchedule.exe");
            return File.Exists(srcExe) ? srcExe : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 后台计算插件包内 exe 的内容指纹（供 adopt 路径淘汰旧子进程），顺带做"独立程序已更新"提示。
    /// 返回指纹；exe 不存在或读取失败时返回空串（沿用"空指纹 = 跳过版本自检"的既有语义）。
    /// </summary>
    private string ComputePackagedStampAndNotify()
    {
        try
        {
            // 不含该 exe 的发行包（如 WPF 版）没有独立程序 → 不提示
            var exePath = GetPackagedExePath();
            if (exePath == null) return ChildExeStamp;

            var hash = ComputeFileHash(exePath);
            if (string.IsNullOrEmpty(hash)) return ChildExeStamp;
            SetChildExeStamp(hash);

            if (string.Equals(_settings.FloatingScheduleChildExeHash, hash, StringComparison.Ordinal)) return hash;

            // 先落标记再发通知：通知被系统禁用/失败时，也不在下次启动重复提示
            _settings.FloatingScheduleChildExeHash = hash;
            _logger.LogInformation("FloatSchedule 独立程序已更新，发送系统通知提示");
            ShowChildExeUpdatedToast();
            return hash;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "启动时计算子进程 exe 指纹异常（忽略）");
            return ChildExeStamp;
        }
    }

    private static string? ComputeFileHash(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(fs));
        }
        catch { return null; }
    }

    /// <summary>
    /// 发送"悬浮时间表已更新"的系统通知（走宿主平台通知服务，因此通知身份/图标 = ClassIsland）。
    /// 全程反射解析：宿主版本差异或服务缺失时静默跳过，绝不影响插件其余功能。
    /// Windows 8.x 降级：宿主的 DesktopToastService 依赖 Win10 的 ToastNotificationManagerCompat，
    /// 在 Win8.x 上无法弹出 toast，故改为经典托盘气泡（<see cref="WindowsBalloonNotifier"/>）。
    /// </summary>
    private void ShowChildExeUpdatedToast()
    {
        const string title = "AdvancedTimeIsland 悬浮时间表已更新";
        const string body = "可在插件-独立进程 里管理启用";

        // Windows 8.x（6.x）无桌面 toast 能力 → 降级为气泡通知后直接返回
        if (Environment.OSVersion.Version.Major < 10)
        {
            _logger.LogInformation("当前系统 {Version} 不支持桌面 toast，改以托盘气泡发送悬浮时间表更新提示",
                Environment.OSVersion.Version);
            WindowsBalloonNotifier.Show(title, body);
            return;
        }

        try
        {
            // 宿主平台服务所在程序集：优先按"程序集限定名"解析（该程序集尚未被加载时会顺带加载），
            // 再退化为"在已加载程序集里按全名查找"；两者都拿不到（宿主版本差异）则静默跳过。
            Type? tServices = null;
            try
            {
                tServices = Type.GetType(
                    "ClassIsland.Platforms.Abstraction.PlatformServices, ClassIsland.Platforms.Abstractions",
                    throwOnError: false);
            }
            catch { }
            tServices ??= FindLoadedType("ClassIsland.Platforms.Abstraction.PlatformServices");
            var toast = tServices?
                .GetProperty("DesktopToastService", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?
                .GetValue(null);
            if (toast == null) return;
            var m = toast.GetType().GetMethod("ShowToastAsync",
                new[] { typeof(string), typeof(string), typeof(Action) });
            m?.Invoke(toast, new object?[] { title, body, null });
        }
        catch (Exception ex) { _logger.LogDebug(ex, "发送悬浮时间表更新通知异常（忽略）"); }
    }

    /// <summary>在当前已加载程序集中按全名查找类型（ClassIsland 程序集优先，避免同名类型误命中）。</summary>
    private static Type? FindLoadedType(string typeName)
    {
        try
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var asm in assemblies)
            {
                var name = asm.GetName().Name;
                if (name == "ClassIsland" || name?.StartsWith("ClassIsland", StringComparison.Ordinal) == true)
                {
                    var t = asm.GetType(typeName);
                    if (t != null) return t;
                }
            }
        }
        catch { }
        return null;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // 先停看门狗：退出收尾期间不得再拉起子进程（跟随启停=关 时子进程本应保留冻结显示）
        StopHealthWatchdog();
        // 插件退出（ClassIsland 正常关闭）：跟随启停=开 → 发 shutdown + 兜底 Kill（子进程消失）；
        //                        跟随启停=关 → 只关管道服务器，子进程进入冻结显示。
        // 经闸门串行收尾（与并发中的启动流程不会交错）；限时取闸门，避免退出被长时间阻塞。
        bool gotGate = await _lifecycleGate.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        try
        {
            if (_settings.FloatingScheduleFollowHostLifetime)
            {
                await StopChildUnderGateAsync(kill: true).ConfigureAwait(false);
            }
            else
            {
                _stopRequested = true;   // 抑制 Exited 重启，但不杀子进程（子进程进入冻结显示）
                ClosePipe();
                SetStatus(ChildStatus.Frozen);
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "FloatSchedule StopAsync 收尾异常（忽略）"); }
        finally { if (gotGate) _lifecycleGate.Release(); }

        try { _cts?.Cancel(); } catch { }
        try { _pipeServer?.Dispose(); } catch { }
        _pipeServer = null;
        // 允许宿主重启后再次启动（StartAsync/兜底启动的幂等闸门复位，与 FloatingScheduleService 一致）
        System.Threading.Interlocked.Exchange(ref _startInvoked, 0);
    }

    public void Dispose()
    {
        try
        {
            StopHealthWatchdog();
            _stopRequested = true;
            ClosePipe();
            try { _pipeServer?.Dispose(); } catch { }
            _pipeServer = null;
            try { _childProcess?.Dispose(); } catch { }
            _childProcess = null;
            GC.SuppressFinalize(this);
        }
        catch { }
    }

    // ===================== 对外发送 API（均可从 UI 线程调用，内部加锁异步写） =====================

    public void CacheModel(FloatScheduleRenderModel model)
    {
        lock (_stateLock) _cachedModel = model;
    }

    public void SendModel(FloatScheduleRenderModel model)
    {
        lock (_stateLock) _cachedModel = model;
        WriteLine(FloatScheduleIpc.Encode(FloatScheduleIpcMsgType.Model, model));
    }

    /// <summary>是否已有可供 Init 补发的渲染模型缓存（启动阶段子进程连上后据此跳过重复全量刷新）。</summary>
    public bool HasCachedModel
    {
        get { lock (_stateLock) return _cachedModel != null; }
    }

    public void SendSettings(FloatScheduleWindowSettings settings)
    {
        lock (_stateLock) _cachedSettings = settings;
        WriteLine(FloatScheduleIpc.Encode(FloatScheduleIpcMsgType.Settings, settings));
    }

    public void SendVisible(bool visible)
    {
        bool changed;
        lock (_stateLock) { changed = _cachedVisible != visible; _cachedVisible = visible; }
        if (changed)
            WriteLine(FloatScheduleIpc.Encode(FloatScheduleIpcMsgType.Visible, new FloatScheduleVisiblePayload { Visible = visible }));
    }

    public void SendProgress(double classRatio, double breakRatio)
    {
        WriteLine(FloatScheduleIpc.Encode(FloatScheduleIpcMsgType.Progress,
            new FloatScheduleProgressPayload { ClassRatio = classRatio, BreakRatio = breakRatio }));
    }

    private void WriteLine(string line)
    {
        if (!_pipeConnected) return;   // 断线丢弃（重连后由 Init 补发缓存，无需积压）
        try
        {
            lock (_writeLock)
            {
                _writer?.WriteLine(line);
                _writer?.Flush();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "FloatSchedule 管道写入失败（视为断线，等待子进程重连）");
            MarkDisconnected();
        }
    }

    // ===================== 子进程启动 / 重启 / 停止 =====================

    /// <summary>确保子进程在跑：先等 2s 观察 incoming 连接（adopt 已存活的孤儿子进程），无则启动新进程。
    /// 防重入：多调用源（StartAsync / 设置开关 / Exited 重启）并发时只允许一个启动流程在跑；
    /// 已有存活子进程时直接返回（杜绝"已存在一个悬浮窗进程仍反复启动新进程"）。</summary>
    // =====【治本】进程生命周期串行闸门 =====
    //  启动 / 停止 / 重启 / 模式切换 / 意外退出自动重启 全部经此闸门排队，
    //  保证任意时刻只有一个生命周期事务在执行 —— 从根本上消除 Start 与 Stop 交错、
    //  重复 spawn、状态与进程对象不一致等并发缺陷。UI 侧禁用按钮只是体验优化，不再是正确性依赖。
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    // 重启进行中标记（仅供 UI 展示；正确性由 _lifecycleGate 保证）
    private int _restartInProgressInt;
    // 管道 listener 就绪信号（握手：确保 listener 已开始监听再启动子进程，避免"连不上→反复重试"）
    private volatile TaskCompletionSource<bool>? _listenerReadyTcs;

    public async Task EnsureChildAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try { await EnsureChildUnderGateAsync().ConfigureAwait(false); }
        finally { _lifecycleGate.Release(); }
    }

    // =====【健康看门狗】=====
    //  为什么必须有：adopt 路径（跟随启停=关 时上一代宿主退出后冻结存活的子进程，被新宿主接管）
    //  从不 spawn → _childProcess 恒为 null → 没有 Process.Exited 订阅。该子进程重连后拿到含新指纹的
    //  Init，自检发现已被淘汰 → 以 ExitCodeSelfUpdate 主动退出；插件侧只收到管道断开
    //  （MarkDisconnected → SetStatus(Starting)），ChildExited 永不触发。
    //  而 EnsureChildAsync 仅在"服务启动 / 开关切换 / 进程退出事件"时被调用，没有任何周期性兜底
    //  → 无人再拉起子进程，状态永久停在"启动中..."；此时独立模式仍被视为"已请求"，
    //  进程内悬浮窗也处于禁用状态 → 用户什么都看不到。看门狗正是这条链路的兜底。
    private Timer? _healthWatchdog;
    private long _disconnectedSinceTicks;
    private const int WatchdogIntervalMs = 1000;
    //  必须明显大于子进程自身最坏重连周期（连接超时 3s + 退避 1s ≈ 4s），否则会把"正在重连"误判为故障而强杀。
    private const int WatchdogRecoverMs = 8000;

    private void StartHealthWatchdog()
    {
        _healthWatchdog ??= new Timer(_ => _ = WatchdogTickAsync(), null, WatchdogIntervalMs, WatchdogIntervalMs);
    }

    private void StopHealthWatchdog()
    {
        try { _healthWatchdog?.Dispose(); } catch { }
        _healthWatchdog = null;
    }

    /// <summary>
    /// 看门狗：独立模式生效且非主动停止时，若管道持续未连接超过 <see cref="WatchdogRecoverMs"/>，
    /// 经生命周期闸门重启子进程（会先杀掉"仍存活但已断连"的进程与同名残留，再用当前构建拉起）。
    /// 不介入的情形：主动停止意图、模式关闭、已熔断 Failed（此时上层已回退进程内渲染）、
    /// 以及生命周期事务进行中（启动/重启/停止正在跑，它自己会收敛，抢占只会造成重复 spawn）。
    /// </summary>
    private async Task WatchdogTickAsync()
    {
        try
        {
            if (_stopRequested || !ShouldUseIndependent()) { _disconnectedSinceTicks = 0; return; }
            if (_pipeConnected) { _disconnectedSinceTicks = 0; return; }
            if (IsRestarting || _lifecycleGate.CurrentCount == 0) { _disconnectedSinceTicks = 0; return; }

            var now = Environment.TickCount64;
            if (_disconnectedSinceTicks == 0) { _disconnectedSinceTicks = now; return; }
            if (now - _disconnectedSinceTicks < WatchdogRecoverMs) return;

            _disconnectedSinceTicks = 0;   // 先复位：避免每秒重复介入
            _logger.LogWarning("FloatSchedule 子进程超过 {Sec}s 未连接，看门狗主动拉起（覆盖 adopt 后自退出等无 Exited 事件的场景）",
                WatchdogRecoverMs / 1000);
            await RestartChildAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "FloatSchedule 看门狗异常（忽略，下一拍重试）");
        }
    }

    /// <summary>确保子进程在跑（调用方必须已持有 _lifecycleGate）。
    /// 已有存活子进程 / 管道已连接 → 直接返回；否则确保 listener 就绪后启动。
    /// allowAdoptWait=true 时先等 2s 观察是否有孤儿子进程重连（模式刚开启 / 插件刚启动场景）；
    /// 主动重启时传 false —— 旧进程刚被杀，不存在可 adopt 的实例，白等只会拖慢重启。</summary>
    private async Task EnsureChildUnderGateAsync(bool allowAdoptWait = true)
    {
        if (!ShouldUseIndependent()) return;
        if (_pipeConnected) return;

        // 【自包含宿主适配·预检】子进程是"框架依赖 + 单文件"（见其 csproj）：只能借用宿主目录里的
        //  Avalonia/Skia 托管 DLL，但 .NET 运行时本身必须由 hostfxr 从**机器全局 dotnet root** 解析
        //  （shared\Microsoft.NETCore.App\<版本>）。自包含部署的 ClassIsland 把运行时平铺在自身程序目录，
        //  那不是合法的 dotnet root 布局 → 子进程无法复用，apphost 因缺少框架而失败（WinExe 还会弹出
        //  "需要安装 .NET" 框并**挂住不退出**，既连不上也不退出）。
        //  若不预检，这段期间独立模式已置 IndependentRequested=true → 进程内悬浮窗被禁用，
        //  用户看到的就是"悬浮时间表完全不显示"（直到 spawn 超时 + 重试上限才回退）。
        //  这里提前判定并立即置 Failed：上层 OnIndependentStatusChangedAv 会马上恢复进程内窗口。
        if (!HasUsableChildRuntime(out var runtimeIssue) && !TakeSkipRuntimePreflight())
        {
            _logger.LogWarning("FloatSchedule 独立进程预检未通过（已回退进程内渲染）：{Issue}", runtimeIssue);
            SetStatus(ChildStatus.Failed, runtimeIssue);
            return;
        }

        var alive = _childProcess;
        if (alive != null)
        {
            bool exited = true;
            try { exited = alive.HasExited; } catch { }
            if (!exited) return;
            // 【防僵尸·句柄】已退出：释放 Process 句柄并解除事件订阅后清引用 ——
            //   长时间运行 + 反复启停时若不释放，Process（含内部等待句柄）会持续累积。
            _childProcess = null;
            try { alive.Exited -= ChildExited; } catch { }
            try { alive.Dispose(); } catch { }
        }
        SetStatus(ChildStatus.Starting);

        // 管道监听单例 + 就绪握手（必须早于 spawn，否则子进程首次连接必然失败）
        EnsureAcceptLoopRunning();
        await WaitListenerReadyAsync(2000).ConfigureAwait(false);

        // adopt：仅当存在"同名但未被本服务跟踪"的进程时才等待其重连 ——
        //   典型来源：跟随启停=关 时，上一代宿主退出后冻结存活的子进程（它正每 1s 重连，等新宿主接管）。
        //   子进程重连周期最坏 = 连接超时 3s + 退避 1s = 4s，故给 5s 窗口；
        //   无残留时直接跳过等待，避免给插件首次启动平白增加延迟。
        if (allowAdoptWait && HasOrphanChildProcess())
        {
            _logger.LogInformation("FloatSchedule 检测到未连接的子进程实例，等待其重连（adopt）");
            for (int i = 0; i < 50 && !_pipeConnected; i++)
                await Task.Delay(100).ConfigureAwait(false);
            if (_pipeConnected)
            {
                _logger.LogInformation("FloatSchedule 已接管上一代子进程（adopt 成功）");
                return;
            }
        }

        // 【防僵尸·残留】到这里仍无连接：磁盘上存在的同名进程必是异常残留
        //   （正常孤儿会在上面的 2s 窗口内重连上），清掉再启动 —— 否则新实例会被残留实例的
        //   单实例 Mutex 挡回（退出码 42 往返），或与残留实例并存形成"僵尸悬浮窗"。
        KillOrphanChildren();

        try
        {
            var exePath = ResolveChildExePath();
            if (exePath == null)
            {
                // 区分"包不完整/被隔离"与"运行副本写不出来"：两者都回退进程内渲染，但提示不同
                var reason = GetPackagedExePath() == null
                    ? "子进程文件 AdvancedTimeIslandFloatSchedule.exe 不存在（插件包不完整或被安全软件隔离）"
                    : "无法创建子进程运行副本（可能被安全软件阻止写入），已回退进程内渲染";
                SetStatus(ChildStatus.Failed, reason);
                return;
            }

            // 【修复：包选错被误报为"缺少 Avalonia/Skia 运行库"】启动前先判定宿主 Avalonia 代际是否与本插件
            //   （= 与随包分发的子进程 exe）匹配：两个 TFM 的 exe 文件名完全相同，用户极易把 net8 包装进
            //   Avalonia 12（ClassIsland 2.1.x / FA3）的宿主里；此时子进程加载宿主 Avalonia 必然启动失败，
            //   而子进程历史实现只回一个泛化退出码 43 → 宿主端错误地显示"缺少运行库"，
            //   把用户引向"重装 ClassIsland"这种无效方向。这里直接给出准确结论与安装建议，且不再白等 spawn 超时。
            int hostAvMajor = GetHostAvaloniaMajor();
            if (hostAvMajor > 0 && hostAvMajor != ExpectedChildAvaloniaMajor)
            {
                var reason = $"独立程序与当前 ClassIsland 的 Avalonia 版本不匹配（宿主 Avalonia {hostAvMajor}，"
                             + $"独立程序为 Avalonia {ExpectedChildAvaloniaMajor} 构建）：插件包选错了，请安装 "
                             + $"{(hostAvMajor >= 12 ? "AdvancedTimeIsland-net10.0" : "AdvancedTimeIsland-net8.0-compat")} "
                             + "版本的插件包后重试";
                _logger.LogWarning("FloatSchedule 子进程 Avalonia 代际不匹配：host={Host}, child={Child}",
                    hostAvMajor, ExpectedChildAvaloniaMajor);
                SetStatus(ChildStatus.Failed, reason);
                return;
            }

            var (connected, exitCode) = await SpawnAndAwaitConnectAsync(exePath).ConfigureAwait(false);

            // 单实例命中（42）：存在无法重连上的残留实例（孤儿）→ 按名清理后重试一次
            if (!connected && exitCode == FloatScheduleIpc.ExitCodeAnotherInstance)
            {
                _logger.LogInformation("FloatSchedule 检测到未连接的残留子进程实例（退出码 42），清理后重试一次");
                KillOrphanChildren();
                await Task.Delay(300).ConfigureAwait(false);
                (connected, exitCode) = await SpawnAndAwaitConnectAsync(exePath).ConfigureAwait(false);
            }

            if (!connected)
            {
                string reason = exitCode switch
                {
                    FloatScheduleIpc.ExitCodeMissingRuntime => "ClassIsland 安装目录缺少 Avalonia/Skia 运行库",
                    FloatScheduleIpc.ExitCodeAnotherInstance => "清理残留实例后仍无法建立连接",
                    FloatScheduleIpc.ExitCodeAvaloniaMismatch =>
                        $"独立程序与当前 ClassIsland 的 Avalonia 版本不匹配（宿主 Avalonia {GetHostAvaloniaMajor()}，"
                        + $"独立程序为 Avalonia {ExpectedChildAvaloniaMajor} 构建）：插件包选错了，请安装 "
                        + $"{(GetHostAvaloniaMajor() >= 12 ? "AdvancedTimeIsland-net10.0" : "AdvancedTimeIsland-net8.0-compat")} "
                        + "版本的插件包后重试",
                    FloatScheduleIpc.ExitCodeAvaloniaStartFailed =>
                        "独立程序启动失败（Avalonia 初始化异常）"
                        + (TakeChildStderrSummary() is { } err ? "：" + err : "，请看 ClassIsland 日志"),
                    null => "子进程启动后被系统或安全软件阻止（未建立连接）。请把 AdvancedTimeIslandFloatSchedule.exe 加入杀软白名单，或关闭「独立进程模式」",
                    _ => $"子进程退出（退出码 {exitCode}）：若反复出现，可能是安全软件拦截，请把 AdvancedTimeIslandFloatSchedule.exe 加入白名单，或关闭「独立进程模式」",
                };
                SetStatus(ChildStatus.Failed, reason);
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FloatSchedule 子进程启动异常");
            SetStatus(ChildStatus.Failed, "子进程启动异常: " + ex.Message);
        }
    }

    /// <summary>等待管道 listener 真正开始监听（轮询就绪信号；超时即放弃，由子进程重连兜底）。
    /// 目的：消除"子进程已启动但 listener 尚未建好"→ 首次连接失败 → 子进程退避重试 → 表现为启动慢/反复。
    /// listener 每次（重）建时会把就绪信号重置为未完成，故重建期间等待方会正确继续等。</summary>
    private async Task WaitListenerReadyAsync(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            var tcs = _listenerReadyTcs;
            if (tcs == null) { await Task.Delay(50).ConfigureAwait(false); continue; }
            if (tcs.Task.IsCompletedSuccessfully) return;
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>启动一个子进程并等待其管道连接。返回（是否连接，退出码）。
    /// 注意：这里不做限频记账 —— 记账只用于"意外退出"限频（见 ChildExited），
    /// 若每次 spawn 都记账，用户连点几次"重启"就会把配额用尽而误熔断到 Failed。</summary>
    private async Task<(bool connected, int? exitCode)> SpawnAndAwaitConnectAsync(string exePath)
    {
        // "停止意图"清零放在真正 spawn 之前：保证此前的主动停止意图覆盖到 spawn 为止
        _stopRequested = false;

        // 记录本次运行副本的"版本指纹"（内容哈希）：下发给子进程做自我版本校验，
        //   插件更新后（exe 内容变化）旧子进程据此识别自身已被淘汰并主动退出，由本服务用新构建重启。
        SetChildExeStamp(ComputeFileHash(exePath) ?? "");

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = BuildChildArguments(),
            // 捕获子进程 stderr：启动阶段失败时把原始异常带给用户/日志，
            //   不再只给一个退出码（历史上正是这种信息缺失导致"缺运行库"式误判）。
            RedirectStandardError = true,
        };
        lock (_childStderr) _childStderr.Clear();
        var p = Process.Start(psi);
        if (p == null) return (false, null);
        _childProcess = p;
        p.EnableRaisingEvents = true;
        p.Exited += ChildExited;

        // 异步排空 stderr（必须：RedirectStandardError 下若不读，管道缓冲区满会阻塞子进程写入）
        try
        {
            p.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (_childStderr)
                {
                    if (_childStderr.Length < ChildStderrMaxChars) _childStderr.AppendLine(e.Data);
                }
            };
            p.BeginErrorReadLine();
        }
        catch { }

        // 【防僵尸·内核级保障】跟随启停=开 → 绑定 Job Object：宿主进程无论正常退出、崩溃
        //   还是被任务管理器强杀，内核都会在宿主结束时终止该子进程，杜绝"僵尸悬浮窗"。
        //   跟随启停=关 时不绑定（该设置下子进程本应脱离宿主继续冻结显示，绑定会导致其被误杀）。
        //   注意：绑定关系在进程创建后无法解除，因此该设置变更时上层会重启子进程
        //   （见 FloatingScheduleService.OnSettingsPropertyChanged 的 FollowHostLifetime 分支），
        //   否则"开→关"后冻结存活语义会失效。
        if (_settings.FloatingScheduleFollowHostLifetime)
        {
            try
            {
                if (!FloatScheduleJobObject.TryAssign(p))
                    _logger.LogDebug("FloatSchedule 子进程未加入 Job Object（降级为子进程侧看门狗保障）");
            }
            catch (Exception ex) { _logger.LogDebug(ex, "FloatSchedule Job Object 绑定异常（忽略）"); }
        }

        // 等待管道连接（冷启动首次 JIT Avalonia 可能较慢，给 20s）
        for (int i = 0; i < ReadyTimeoutMs / 100 && !_pipeConnected; i++)
            await Task.Delay(100).ConfigureAwait(false);
        if (_pipeConnected) return (true, null);
        return (false, TryGetExitCode(p));
    }

    // 残留进程探测结果缓存：HasOrphanChildProcess 扫描一次后把命中 PID 记下，
    //  供随后的 KillOrphanChildren 直接使用 —— 避免在启动路径上对系统做两次全量进程枚举（每次含逐进程句柄打开）。
    private List<int> _detectedOrphanPids = new();
    private bool _orphanScanDone;

    private static bool IsChildProcessName(string name) =>
        string.Equals(name, "AdvancedTimeIslandFloatSchedule", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("ati_", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否存在"同名但未被本服务跟踪"的子进程（上一代冻结存活的子进程 / 异常残留）。
    /// 用于决定是否需要进入 adopt 等待：没有残留就无需等待，可直接启动。同时记录 PID 供后续清理复用。</summary>
    private bool HasOrphanChildProcess()
    {
        _detectedOrphanPids = new List<int>();
        _orphanScanDone = true;
        try
        {
            var current = _childProcess;
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (IsChildProcessName(p.ProcessName))
                    {
                        if (current != null)
                        {
                            try { if (p.Id == current.Id) continue; } catch { }
                        }
                        _detectedOrphanPids.Add(p.Id);
                    }
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        catch { }
        return _detectedOrphanPids.Count > 0;
    }

    /// <summary>清理残留子进程（不含当前跟踪进程）。
    /// 优先复用 HasOrphanChildProcess 的扫描结果；未探测过时才退化为按名全量扫描。</summary>
    private void KillOrphanChildren()
    {
        List<int>? pids = null;
        if (_orphanScanDone)
        {
            pids = _detectedOrphanPids;
            _detectedOrphanPids = new List<int>();
            _orphanScanDone = false;
        }

        try
        {
            if (pids != null)
            {
                foreach (var pid in pids)
                {
                    try
                    {
                        using var p = Process.GetProcessById(pid);   // 已退出会抛异常 → 忽略
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(2000);
                    }
                    catch { }
                }
                return;
            }

            var current = _childProcess;
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (IsChildProcessName(p.ProcessName))
                    {
                        if (current != null)
                        {
                            try { if (p.Id == current.Id) continue; } catch { }
                        }
                        try { p.Kill(entireProcessTree: true); p.WaitForExit(2000); } catch { }
                    }
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
        catch { }
    }

    /// <summary>强制重启子进程（设置页按钮 / 随机进程名切换）。
    /// 请求合并：已有重启在执行/排队时直接返回（重启是幂等操作，重复执行只会浪费）。
    /// 关键区别：这里能安全合并，是因为整段 Stop→Start 都在 _lifecycleGate 内串行执行 ——
    /// 正确性由闸门保证，而不是靠"拒绝请求"回避并发。</summary>
    public async Task RestartChildAsync()
    {
        if (Interlocked.CompareExchange(ref _restartInProgressInt, 1, 0) != 0) return;
        try
        {
            await _lifecycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopChildUnderGateAsync(kill: true).ConfigureAwait(false);
                SetStatus(ChildStatus.Off);
                lock (_stateLock) { _startTicks.Clear(); }   // 用户主动重启 = 显式期望恢复，重置意外退出配额
                Interlocked.Exchange(ref _skipRuntimePreflightOnce, 1);   // 用户显式重试 → 放行一次运行时预检
                await EnsureChildUnderGateAsync(allowAdoptWait: false).ConfigureAwait(false);
            }
            finally { _lifecycleGate.Release(); }
        }
        finally { Interlocked.Exchange(ref _restartInProgressInt, 0); }
    }

    /// <summary>是否正在执行"强制重启"（设置页据此临时禁用重启按钮）。</summary>
    public bool IsRestarting => Volatile.Read(ref _restartInProgressInt) != 0;

    /// <summary>
    /// 插件包内独立程序 exe 的**内容指纹**（SHA256），随 Init 下发给子进程做"我是否已被淘汰"的自检。
    /// 用内容哈希而非"长度+写入时间"：同一构建的不同副本（插件目录原文件 vs 临时运行副本）写入时间必然不同，
    /// 用时间戳会把"同版本"误判为"已更新"→ 每次宿主重启都无谓重启子进程，adopt（冻结窗口跨宿主重启存活）失效。
    /// </summary>
    public string ChildExeStamp => Volatile.Read(ref _childExeStamp);

    private string _childExeStamp = "";

    private void SetChildExeStamp(string stamp) => Volatile.Write(ref _childExeStamp, stamp);

    /// <summary>
    /// 启动时在后台计算"插件包内 exe 指纹"的任务；管道 Init 前会 await 它，
    /// 既避免 28MB SHA256 占用宿主启动链，又保证 adopt 路径拿到的 ExeStamp 不为空。
    /// </summary>
    private Task<string> _packagedStampTask = Task.FromResult("");

    /// <summary>独立模式开关关闭：终止子进程并回到 Off（进程内渲染由 FloatingScheduleService 恢复）。</summary>
    public void NotifyModeDisabled()
    {
        lock (_stateLock) { _startTicks.Clear(); }
        SetStatus(ChildStatus.Off);
        _ = Task.Run(async () =>
        {
            await _lifecycleGate.WaitAsync().ConfigureAwait(false);
            try { await StopChildUnderGateAsync(kill: true).ConfigureAwait(false); }
            finally { _lifecycleGate.Release(); }
        });
    }

    /// <summary>停止子进程（调用方必须已持有 _lifecycleGate）。</summary>
    private async Task StopChildUnderGateAsync(bool kill)
    {
        _stopRequested = kill;
        if (_pipeConnected)
        {
            try { WriteLine(FloatScheduleIpc.Encode(FloatScheduleIpcMsgType.Shutdown, null)); } catch { }
            // 给子进程 1.5s 优雅退出窗口
            var p = _childProcess;
            if (p != null && !p.HasExited)
            {
                try { await p.WaitForExitAsync(new CancellationTokenSource(1500).Token); } catch { }
            }
        }
        ClosePipe();
        var proc = _childProcess;
        _childProcess = null;
        if (proc != null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    // 【治本】必须确认旧进程真正退出后再返回：
                    //   否则新进程可能因旧进程尚未释放"单实例 Mutex"而立刻以退出码 42 结束，
                    //   进而走"清理残留 + 重试"往返 —— 表现为重启缓慢、甚至反复启停。
                    using var killCts = new CancellationTokenSource(2000);
                    try { await proc.WaitForExitAsync(killCts.Token).ConfigureAwait(false); } catch { }
                }
                else
                {
                    try { await proc.WaitForExitAsync(new CancellationTokenSource(2000).Token).ConfigureAwait(false); } catch { }
                }
            }
            catch { }
            try { proc.Dispose(); } catch { }
        }
    }

    private void ChildExited(object? sender, EventArgs e)
    {
        // 只处理"当前代"子进程的退出：重启会替换 _childProcess，旧进程的 Exited 由 ThreadPool 异步投递，
        //  若不校验会把新进程误当"意外退出"而重复触发自动重启。
        if (!ReferenceEquals(sender, _childProcess)) return;
        if (_stopRequested) return;
        if (!ShouldUseIndependent()) return;
        var p = _childProcess;
        int? code = p != null ? TryGetExitCode(p) : null;
        if (code == FloatScheduleIpc.ExitCodeAnotherInstance) return;   // adopt 路径在 EnsureChildUnderGateAsync 处理

        // 【计划内重启：子进程自检发现"自己已被新版插件淘汰"】
        //   典型场景：插件更新后，跟随启停=关 时冻结存活的旧子进程被新宿主 adopt；
        //   它比对 Init 下发的 exe 内容指纹与自身指纹不一致 → 主动退出（ExitCodeSelfUpdate）。
        //   与"意外退出"的区别只有两点：语义（计划内）与无需 1s 退避（立刻换新构建）。
        //   仍走同一套限频配额：万一"复制出的新副本损坏/指纹不符"导致子进程反复自退，
        //   3 次/30s 后照常熔断到 Failed 并回退进程内渲染，绝不会演变成无上限的重启风暴。
        bool selfUpdate = code == FloatScheduleIpc.ExitCodeSelfUpdate;
        if (selfUpdate)
            _logger.LogInformation("FloatSchedule 旧子进程已自检到插件更新，立即用新构建重启");

        // 意外退出 → 经闸门限频自动重启（3 次/30s，超限 Failed 回退进程内）
        _ = Task.Run(async () =>
        {
            if (!selfUpdate) await Task.Delay(1000).ConfigureAwait(false);
            if (_stopRequested || !ShouldUseIndependent()) return;
            await _lifecycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (_stateLock)
                {
                    _startTicks.Enqueue(Environment.TickCount64);
                    TrimStartTicks();
                    if (_startTicks.Count > MaxStartAttempts)
                    {
                        SetStatus(ChildStatus.Failed, "子进程反复异常退出，已暂停自动重启");
                        return;
                    }
                }
                await EnsureChildUnderGateAsync(allowAdoptWait: false).ConfigureAwait(false);
            }
            finally { _lifecycleGate.Release(); }
        });
    }

    private int? TryGetExitCode(Process p)
    {
        try { return p.HasExited ? p.ExitCode : (int?)null; }
        catch { return null; }
    }

    private void TrimStartTicks()
    {
        var now = Environment.TickCount64;
        while (_startTicks.Count > 0 && now - _startTicks.Peek() > (long)StartAttemptWindow.TotalMilliseconds)
            _startTicks.Dequeue();
    }

    private string BuildChildArguments()
    {
        var hostDir = "";
        try { hostDir = Path.GetDirectoryName(Environment.ProcessPath) ?? ""; } catch { }
        var sb = new StringBuilder();
        sb.Append("--host-dir \"").Append(hostDir).Append('"');
        sb.Append(" --pipe ").Append(FloatScheduleIpc.PipeName);
        sb.Append(" --parent-pid ").Append(Environment.ProcessId);
        sb.Append(_settings.FloatingScheduleFollowHostLifetime ? " --follow-lifetime 1" : " --follow-lifetime 0");
        sb.Append(_settings.FloatingScheduleSingleInstanceProtection ? " --single-instance 1" : " --single-instance 0");
        // 云母/亚克力背板的圆角裁剪半径只在子进程创建窗口渲染目标时读取一次
        // （Win32PlatformOptions.WinUICompositionBackdropCornerRadius），必须随启动参数下发；
        // 圆角运行中变化时由宿主重启子进程带上新值。
        sb.Append(" --corner-radius ").Append(
            _settings.FloatingScheduleCornerRadius.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        // 下传"期望的 Avalonia 大版本"：子进程据此对自己的宿主导向做二次校验（双保险，见 Program.cs ②b）
        sb.Append(" --avalonia-major ").Append(ExpectedChildAvaloniaMajor);
        return sb.ToString();
    }

    /// <summary>
    /// 解析用于启动的子进程 exe 路径。
    /// 【必须用副本运行 —— 否则会锁死插件目录导致"更新插件"损坏】
    ///   若直接运行插件目录下的 exe，Windows 会锁定该文件；而"跟随启停=关"时子进程会在
    ///   ClassIsland 退出后继续存活，此时更新插件（宿主删除/替换 Plugins\{id} 目录）会因文件
    ///   被占用而失败或只删掉一部分 → 插件目录严重损坏。
    ///   故默认把 exe 复制到 %LOCALAPPDATA%\AdvancedTimeIsland\FloatSchedule\ 下运行：
    ///     - 随机进程名=关：副本沿用原名（任务管理器进程名仍是 AdvancedTimeIslandFloatSchedule）
    ///     - 随机进程名=开：副本随机命名（进程名随机，进一步规避按进程名拦截）
    ///   【降低杀软误报】不再使用 %TEMP% 运行目录：安全软件对"写入临时目录 + 立即执行"这一组合
    ///   的启发式权重极高（典型恶意程序行为），会把悬浮窗子进程判为木马并阻止启动。
    ///   改用 LocalAppData 下的稳定目录（路径可预期、非临时目录），显著降低误报面。
    ///   副本不占用插件目录，插件可被正常更新；旧副本在每次启动前尽量清理。
    ///   若复制本身被安全软件阻止（写文件被拒），**不做原位运行的降级**：直接在插件目录运行会锁定
    ///   AdvancedTimeIslandFloatSchedule.exe，插件更新时宿主删除/替换插件目录会失败（或只删一部分），
    ///   导致插件目录严重损坏。此时返回 null，由调用方置 Failed 并回退进程内渲染（窗口依然可见）。
    /// </summary>
    private string? ResolveChildExePath()
    {
        var srcExe = GetPackagedExePath();
        if (srcExe == null) return null;

        try
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(baseDir)) baseDir = Path.GetTempPath();
            var runDir = Path.Combine(baseDir, "AdvancedTimeIsland", "FloatSchedule");
            try { Directory.CreateDirectory(runDir); } catch { }

            var srcInfo = new FileInfo(srcExe);
            // 随机进程名：优先复用上一次生成且内容仍一致的随机名副本（避免每次启动都新落地一个 exe——
            //  "每次启动新写一个随机名可执行文件并执行"正是杀软启发式里最典型的投放行为）。
            var reuseRandom = _settings.FloatingScheduleRandomProcessName
                ? FindReusableRandomCopy(runDir, srcInfo)
                : null;
            var name = reuseRandom != null
                ? Path.GetFileName(reuseRandom)
                : _settings.FloatingScheduleRandomProcessName
                    ? "ati_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant() + ".exe"
                    : "AdvancedTimeIslandFloatSchedule.exe";
            var dst = Path.Combine(runDir, name);
            CleanupOldExeCopies(runDir, keepPath: dst);

            // 副本已与原件一致（长度 + 写入时间都相同，File.Copy 会保留后者）→ 直接复用，不再重写：
            //  每次启动都"新写一个 exe 再执行"是杀软启发式里典型的投放行为，复用可显著减少触发扫描/拦截。
            var dstInfo = new FileInfo(dst);
            if (dstInfo.Exists && dstInfo.Length == srcInfo.Length
                && dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
                return dst;

            try { if (File.Exists(dst)) File.Delete(dst); } catch { /* 仍被旧子进程占用 → 交由 File.Copy 覆盖判定 */ }
            File.Copy(srcExe, dst, overwrite: true);
            return dst;
        }
        catch (Exception ex)
        {
            // 绝不在插件目录原位运行（会锁死该 exe → 插件更新时目录替换失败 → 插件损坏），
            // 复制失败一律按"无法准备运行副本"处理，由上层回退进程内渲染。
            _logger.LogWarning(ex, "FloatSchedule 创建子进程运行副本失败（可能被安全软件阻止写入）");
            return null;
        }
    }

    /// <summary>在运行目录里找一个内容与插件包原件一致的随机名副本（长度 + 写入时间相同，File.Copy 保留后者）。</summary>
    private static string? FindReusableRandomCopy(string runDir, FileInfo srcInfo)
    {
        try
        {
            foreach (var f in Directory.GetFiles(runDir, "ati_*.exe"))
            {
                var fi = new FileInfo(f);
                if (fi.Length == srcInfo.Length && fi.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
                    return f;
            }
        }
        catch { }
        return null;
    }

    /// <summary>清理运行目录内的旧 exe 副本（被旧子进程占用的、以及本次要复用的 keepPath 跳过）。</summary>
    private void CleanupOldExeCopies(string runDir, string? keepPath = null)
    {
        try
        {
            foreach (var f in Directory.GetFiles(runDir, "*.exe"))
            {
                if (keepPath != null && string.Equals(f, keepPath, StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(f); } catch { /* 占用中 → 跳过 */ }
            }
        }
        catch { }
    }

    // ===================== 管道服务器 =====================

    // 【诊断修复 5】accept 循环单例：原先仅凭 `_pipeServer == null` 判定，而循环在断开后的
    //   500ms 重建延迟期间 `_pipeServer` 已为 null → 期间任何 EnsureChildAsync 都会再起一个循环，
    //   两个循环用同名管道（maxNumberOfServerInstances=1）互相争抢 → 连接时通时断 → 状态反复跳变。
    private int _acceptLoopRunning;
    private void EnsureAcceptLoopRunning()
    {
        var cts = _cts;
        if (cts == null || cts.IsCancellationRequested) return;
        // 先挂一个"未完成"信号：保证调用方即使早于循环启动也能正确等待（循环顶部会重置为新的未完成信号）
        if (_listenerReadyTcs == null)
            _listenerReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _acceptLoopRunning, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await PipeAcceptLoopAsync(cts.Token).ConfigureAwait(false); }
            finally { Interlocked.Exchange(ref _acceptLoopRunning, 0); }
        });
    }

    private async Task PipeAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // 新一轮监听：重置就绪信号（等待方据此正确等待本次重建完成）
            _listenerReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    FloatScheduleIpc.PipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                _pipeServer = server;
                _listenerReadyTcs?.TrySetResult(true);   // 握手：已开始监听，可安全 spawn 子进程
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                var reader = new StreamReader(server, Encoding.UTF8);
                StreamWriter writer;
                lock (_writeLock)
                {
                    writer = new StreamWriter(server, new UTF8Encoding(false)) { AutoFlush = false };
                    _writer = writer;
                }
                _pipeConnected = true;
                SetStatus(ChildStatus.Connected);

                // Init：一次性补发缓存（子进程渲染首帧 + 应用行为快照）
                //   指纹在后台计算，这里等它完成再发 Init：避免 adopt 路径拿到空 ExeStamp 而跳过版本自检。
                try { await _packagedStampTask.ConfigureAwait(false); } catch { }
                FloatScheduleWindowSettings? settings;
                FloatScheduleRenderModel? model;
                bool visible;
                lock (_stateLock)
                {
                    settings = _cachedSettings;
                    model = _cachedModel;
                    visible = _cachedVisible;
                    // 快照可能在指纹算完前就已生成（启动时先缓存设置），发送前用最新指纹补齐。
                    if (settings != null && !string.IsNullOrEmpty(ChildExeStamp))
                        settings.ExeStamp = ChildExeStamp;
                }
                WriteLine(FloatScheduleIpc.Encode(FloatScheduleIpcMsgType.Init,
                    new FloatScheduleInitPayload { Settings = settings, Model = model }));
                // 【修复：窗口存在却不可见】连接建立后**总是**补发一次当前可见性（原先只在"隐藏"时补发）：
                //  子进程自身状态与插件缓存可能不同步 —— 典型如被 adopt 的子进程此前已收到 Visible(false)，
                //  而插件缓存已是 true → 只发"变化"时会永远不再发 true → 该窗口永久隐藏（用户所见"悬浮窗不可见"）。
                WriteLine(FloatScheduleIpc.Encode(FloatScheduleIpcMsgType.Visible,
                    new FloatScheduleVisiblePayload { Visible = visible }));

                try { Connected?.Invoke(); } catch (Exception ex) { _logger.LogDebug(ex, "Connected 事件回调异常（忽略）"); }

                // 读循环：Ready / Position
                string? line;
                while (!ct.IsCancellationRequested && (line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
                {
                    HandleChildLine(line);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "FloatSchedule 管道 accept 循环异常（0.5s 后重建 listener）");
            }
            finally
            {
                MarkDisconnected();
                try { server?.Dispose(); } catch { }
                if (_pipeServer == server) _pipeServer = null;
            }
            if (!ct.IsCancellationRequested)
            {
                // listener 重建间隔：缩短到 150ms（配合就绪握手，让重启/重连更快恢复）
                try { await Task.Delay(150, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private void HandleChildLine(string line)
    {
        if (!FloatScheduleIpc.TryDecode(line, out var type, out var data)) return;
        switch (type)
        {
            case FloatScheduleIpcMsgType.Ready:
                var ready = FloatScheduleIpc.Deserialize<FloatScheduleReadyPayload>(data);
                _childPid = ready?.Pid ?? -1;
                _logger.LogDebug("FloatSchedule 子进程 Ready: {Pid}", _childPid);
                break;
            case FloatScheduleIpcMsgType.Position:
                var pos = FloatScheduleIpc.Deserialize<FloatSchedulePositionPayload>(data);
                if (pos != null)
                {
                    try { PositionReported?.Invoke(pos.X, pos.Y); }
                    catch (Exception ex) { _logger.LogDebug(ex, "PositionReported 回调异常（忽略）"); }
                }
                break;
            case FloatScheduleIpcMsgType.Size:
                var size = FloatScheduleIpc.Deserialize<FloatScheduleSizePayload>(data);
                if (size != null && size.Width > 0 && size.Height > 0)
                {
                    try { SizeReported?.Invoke(size.Width, size.Height); }
                    catch (Exception ex) { _logger.LogDebug(ex, "SizeReported 回调异常（忽略）"); }
                }
                break;
            case FloatScheduleIpcMsgType.Error:
                var err = FloatScheduleIpc.Deserialize<FloatScheduleErrorPayload>(data);
                _logger.LogWarning("FloatSchedule 子进程错误: code={Code} msg={Msg}", err?.Code ?? -1, err?.Message ?? "?");
                break;
            case FloatScheduleIpcMsgType.ExitRequested:
                // 用户从子进程托盘图标选择"退出"：这是主动退出，绝不能被当作"意外退出"自动重启
                //（否则用户会看到悬浮窗关不掉）。先抑制自动重启，再通知上层关闭相关设置。
                _logger.LogInformation("FloatSchedule 用户通过托盘图标请求退出悬浮课表");
                _stopRequested = true;
                try { ExitRequestedByUser?.Invoke(); }
                catch (Exception ex) { _logger.LogDebug(ex, "ExitRequestedByUser 回调异常（忽略）"); }
                break;
            case FloatScheduleIpcMsgType.Command:
                var command = FloatScheduleIpc.Deserialize<FloatScheduleCommandPayload>(data);
                if (!string.IsNullOrEmpty(command?.Action))
                {
                    _logger.LogInformation("FloatSchedule 子进程托盘命令: {Action}", command.Action);
                    try { CommandRequested?.Invoke(command.Action!); }
                    catch (Exception ex) { _logger.LogDebug(ex, "CommandRequested 回调异常（忽略）"); }
                }
                break;
        }
    }

    private void MarkDisconnected()
    {
        if (!_pipeConnected) return;
        _pipeConnected = false;
        lock (_writeLock)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
        // 【诊断修复 1】主动停止/重启路径（_stopRequested=true）不改状态：
        //   此时断开是插件自己杀进程造成的，状态由调用方（RestartChildAsync/NotifyModeDisabled）负责设置，
        //   否则会出现"已连接 → 冻结中 → 启动中 → 已连接"的状态抖动。
        if (_stopRequested) return;
        if (Status != ChildStatus.Connected) return;
        // 【诊断修复 2】不再置 Frozen：Frozen 的语义是"宿主退出、子进程冻结显示"，而插件自己就是宿主，
        //   子进程断开只会是崩溃/被杀，它会 1s 重连（或插件重启它）→ 统一置 Starting 等待恢复。
        //   Frozen 仅由 StopAsync（插件正常退出且跟随启停=关）设置。
        SetStatus(ChildStatus.Starting);
    }

    private void ClosePipe()
    {
        _pipeConnected = false;
        lock (_writeLock)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
        try { _pipeServer?.Dispose(); } catch { }
        _pipeServer = null;
    }
}
