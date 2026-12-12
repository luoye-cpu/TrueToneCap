// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 TrueToneCap contributors
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using TrueToneCap.App.Services;
using TrueToneCap.Core.Services;
using TrueToneCap.Core.Encoding;
using TrueToneCap.Core.Logging;   // LogCategory

namespace TrueToneCap.App;

/// <summary>应用主题模式。</summary>
public enum AppThemeMode
{
    /// <summary>跟随系统。</summary>
    Default,
    /// <summary>浅色（全白）。</summary>
    Light,
    /// <summary>深色（全黑）。</summary>
    Dark,
    /// <summary>OLED 纯黑。</summary>
    OLED
}

public partial class App : Application
{
    private static Mutex? s_mutex;

    // 进程到主窗口的总耗时起点。静态字段初始化先于构造函数体里的 LogService.InitializeFileLog()，
    // 所以日志系统起来之前的那一段也算在内；落点在 OnLaunched 里"主窗口已创建"那条旁边。
    private static readonly long s_startTick = Environment.TickCount64;

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial int MessageBoxW(nint h, string text, string caption, uint type);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);
    // ⚠ 必须显式指定 W 后缀入口点：user32.dll 只导出 RegisterWindowMessageA / W，
    // 没有无后缀版本。默认按方法名解析会失败并抛 EntryPointNotFoundException，
    // 该异常发生在 App 构造函数早期（未处理异常处理器尚未生效）→ WinUI 捕获后
    // FailFast (0xC000027B)，进程以 0xC0000409 退出，表现为"启动即崩溃"。
    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessage(string lpString);
    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SendMessageTimeout(nint hWnd, uint msg, nuint wParam, nint lParam,
        uint fuFlags, uint uTimeout, out nint lpdwResult);
    // 第二个实例被 Shell 拉起时持有前台切换权；广播前把它让出去，否则接收侧的
    // Activate() 会被系统前台锁拒绝（实测：广播 6 ms 内就收到了，前台仍是别的窗）。
    private const int ASFW_ANY = -1;
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int dwProcessId);
    // ⚠ DPI_AWARENESS_CONTEXT 是指针尺寸类型（x64 下 8 字节），不能声明为 int。
    // 用 int 传递时 RCX 高 32 位被零扩展，得到无效上下文句柄。
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessDpiAwarenessContext(nint value);

    private const nuint HWND_BROADCAST = 0xFFFF;
    private const uint SMTO_NORMAL = 0x0000;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    /// <summary>自定义跨进程消息：请求已运行的实例激活其主窗口。
    /// <para>
    /// RegisterWindowMessage 保证不同进程解析出相同的消息 ID。
    /// 用广播代替 <c>FindWindow(null, "TrueToneCap 设置")</c>：后者依赖本地化后的窗口标题，
    /// 界面切换为英文后标题变为 "TrueToneCap Settings"，查找失败 → 单实例激活静默失效。
    /// </para>
    /// </summary>
    internal static uint ActivateMessage { get; private set; }

    // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
    // 程序化强制设置，确保不被 manifest 忽略或系统兼容性覆盖
    private const nint DPI_CONTEXT_PER_MONITOR_AWARE_V2 = -4;

    public App()
    {
        LogService.InitializeFileLog();
        LogService.Info("App", "应用启动开始");

        // ═══ 无头自测模式 (--selftest)，其中含高精度源探针 (--hdr-probe 单跑该探针) ═══
        // 必须放在【最早期】：早于单实例 Mutex、主题初始化、OCR 引擎加载与窗口创建。
        // 否则自测会去抢单实例锁（CI 并发时互相干扰）、并白白加载 67MB 的 ONNX 模型。
        // 用途：让 CI / 发布校验真正跑一遍编码链路，而不是只检查文件是否存在；
        //       探针则走真实 WGC 捕获入口，验"截图拿到的源是否真的高于 8-bit"（判据见 SelfTest.cs）。
        if (SelfTest.TryRunFromCommandLine())
        {
            Environment.Exit(SelfTest.ExitCode);
            return;
        }

        // ═══ P0: 进程级异常兜底 ═══
        // WinUI 的 Application.UnhandledException 只能捕获 XAML 消息循环线程的异常；
        // async void 方法 (SilentCapture/StartSelectionCapture/OnCaptureNow 等)、
        // 线程池线程的未捕获异常会绕过它 → 直接 FailFast (0xC000027B)。
        // 此处注册 AppDomain 级兜底，把所有濒死异常写入 crash.log 后再决定去留。
        try
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                if (ex != null)
                {
                    LogService.Error("App", $"AppDomain 未处理异常 (IsTerminating={e.IsTerminating}): {ex.Message}", ex);
                    WriteCrashLog("AppDomain", ex.ToString());
                }
                else
                {
                    WriteCrashLog("AppDomain", e.ExceptionObject.ToString() ?? "(unknown)");
                }
            };

            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                var agg = e.Exception;
                var ex = agg?.GetBaseException();
                if (agg != null && ex != null)
                {
                    LogService.Error("App", $"未被观察的 Task 异常: {ex.Message}", agg);
                    e.SetObserved();
                }
            };
        }
        catch { } // 注册失败不影响启动

        // ── 强制逐显示器 V2 DPI 感知（必须在任何窗口创建前调用）──
        SetProcessDpiAwarenessContext(DPI_CONTEXT_PER_MONITOR_AWARE_V2);
        LogService.Debug("App", "DPI 感知设置完成");

        // ── 单实例检测 ──
        // 注册激活消息需在可能广播之前完成
        ActivateMessage = RegisterWindowMessage("TrueToneCap_ActivateInstance_v1");
        s_mutex = new Mutex(true, @"Global\TrueToneCap_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            LogService.Info("App", "已有实例运行，激活窗口并退出");
            // 已有实例运行 → 尝试激活已有窗口
            // ⚠ 不能按窗口标题查找：标题随界面语言变化（中文"TrueToneCap 设置"/
            // 英文"TrueToneCap Settings"），切换语言后单实例激活会静默失效。
            // 改为向所有顶级窗口广播自定义消息，由主窗口自报身份。
            try
            {
                BroadcastActivateExistingInstance();
            }
            catch { }
            s_mutex.Dispose();
            Environment.Exit(0);
            return;
        }

        // ── 初始化主题（必须在 InitializeComponent 之前设置 RequestedTheme）──
        var initTheme = LoadThemeFromSettings();
        _currentTheme = initTheme;
        LogService.Info("App", $"主题初始化: {initTheme} → {ResolveEffectiveTheme(initTheme)}");

        // WinUI 3 非打包应用不设置 RequestedTheme 时默认深色，不会自动跟随系统
        // 因此 Default 模式下必须主动检测系统主题并显式设置
        var effectiveTheme = ResolveEffectiveTheme(initTheme);
        RequestedTheme = effectiveTheme is AppThemeMode.Light
            ? ApplicationTheme.Light
            : ApplicationTheme.Dark;

        // ── 着色器预热：后台静默编译缺失的 CSO（最早时机，不阻塞启动）──
        _ = Task.Run(() =>
        {
            try
            {
                var shaderDir = Path.Combine(AppContext.BaseDirectory, "data", "Shaders");
                LogService.Info("App", "着色器预热启动");
                ShaderCompiler.EnsureCompiled(shaderDir, shaderDir);
                LogService.Info("App", "着色器预热完成");
            }
            catch (Exception ex) { LogService.Warn("App", $"着色器预热异常: {ex.Message}"); }
        });

        // ── 初始化 OCR 引擎（纯内嵌 ONNX + Windows，零外部依赖）──
        // ═══ 2026-09-15 修复：必须显式传入模型目录 ═══
        // 原实现调用 Initialize() 不传参，而 MainWindow.xaml.cs:245 会传
        // ResolveModelDir()（发布产物上是 BaseDirectory\data\Models）。
        // MultiOcrService.Initialize 用 _initialized 先置位短路（谁先到谁定），
        // 于是若本处抢先，模型目录就永久定为空字符串 ⇒ ONNX 引擎加载失败，
        // 只剩 Windows OCR 兜底，而用户完全不知情。
        // 两处统一走 ResolveModelDir()，竞态就不再有副作用。
        _ = Task.Run(() =>
        {
            try
            {
                MultiOcrService.Initialize(TrueToneCap.Core.Services.OnnxOcrEngine.ResolveModelDir());
                LogService.Info("App", "OCR 引擎后台初始化");
            }
            catch (Exception ex) { LogService.Warn("App", $"OCR 初始化异常: {ex.Message}"); }
        });

        // ── 初始化 jpegli 编码器（ttc_jpegli.dll 主路径 / cjpegli.exe 回退）──
        _ = Task.Run(() =>
        {
            try { JpegLiNative.Initialize(); LogService.Info("App", "jpegli 编码器初始化"); }
            catch (Exception ex) { LogService.Warn("App", $"jpegli 初始化失败: {ex.Message}"); }

            // ── 无损 deflate 后端：有可选 libdeflate 就用，没有/坏了自动回退内置 zlib-ng ──
            // 探测只做一次（加载 + 自检压缩回读），结果缓存；这里只把结论记一行日志。
            try { DeflateZlib.Initialize(); }
            catch (Exception ex) { LogService.Warn("App", $"deflate 后端探测异常: {ex.Message}"); }

            // ═══ 2026-09-15：本机工具提取失败必须【用户可见】═══
            // NativeLibraryResolver 的提取失败原先只写 Debug.WriteLine —— Release 下完全无声，
            // 而 avifenc / cjxl / cwebp / cjpegli 提取失败会让 AVIF / JPEG XL / WebP / JPEG LI
            // 四种格式全部静默失效：用户选了格式却得到回退产物，且不知道原因。
            // 这里把失败提升到 Warn 日志（LogService 在 UI 日志面板中可见）。
            if (TrueToneCap.Core.Services.NativeLibraryResolver.LastError is { } err)
            {
                LogService.Warn("App",
                    $"⚠️ 本机编码工具提取失败，AVIF/JPEG XL/WebP/JPEG LI 可能不可用: {err}");
            }
        });

        this.InitializeComponent();

        // ── 安全加载 WinUI 主题资源（代码中 try-catch，避免 XAML 期间原生崩溃）──
        // ⚠ 这一段【整段】都必须在 try/catch 里，连读 Resources.MergedDictionaries 也不例外。
        // 2026-10-01 实测：我在这句之后加了一条"两份都没合上就报 Error"的守卫，读
        // `Resources.MergedDictionaries.Count` ⇒ 产品直接起不来，日志停在 NativeResolver 那一行，
        // 托管 UnhandledException 没跑（crash.log 时间戳没动），WER 给出 combase.dll / 8000ffff。
        // 位置就是关键：这一段排在 UnhandledException 注册【之前】，这里抛出的东西没人接。
        // 而这条 0x8000FFFF 与下面那条被 catch 掉的是同一个 COM 失败——它一直都在，
        // "警告消失"不等于"故障修好"，只是换个地方死。真正的修法未找到，见报告 §10-②。
        try
        {
            Resources.MergedDictionaries.Add(new Microsoft.UI.Xaml.Controls.XamlControlsResources());
        }
        catch (Exception ex)
        {
            LogService.Warn("App", $"XamlControlsResources 加载失败 (非致命): {ex.Message}", LogCategory.UI);
        }

        // ── 注册全局异常处理器 ──
        this.UnhandledException += (s, e) =>
        {
            var msg = e.Exception?.Message ?? "";
            CountStartupFailure();

            // WinAppSDK 非打包模式已知非致命警告：主题资源 URI 解析失败
            if (msg.Contains("themeresources.xaml", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("Cannot locate resource", StringComparison.OrdinalIgnoreCase))
            {
                LogService.Warn("App", $"非致命 XAML 资源警告 (已忽略): {msg}", LogCategory.UI);
                e.Handled = true;
                return;
            }

            var fullMsg = $"TrueToneCap 崩溃:\n\n{msg}\n\n{e.Exception?.StackTrace}";
            LogService.Error("App", $"未处理异常: {msg}", e.Exception ?? new Exception(msg));

            // ══ 反复崩溃保护 ══
            // 之前无条件 e.Handled = true，导致进程带着可能已损坏的状态继续运行：
            // 例如渲染线程每帧抛同一异常时，用户只看到 MessageBox 风暴而程序已失去功能。
            // 此处统计失败次数，超过阈值则记录后让进程退出（由 Windows 错误报告接管）。
            if (ShouldAbortOnRepeatedFailure())
            {
                LogService.Error("App",
                    $"短时间内未处理异常已达 {FailureThreshold} 次，进程将退出以避免在损坏状态下继续运行");
                try { MessageBoxW(0, "TrueToneCap 反复发生错误，即将退出。\n\n详情见 %LOCALAPPDATA%\\TrueToneCap\\crash.log", "TrueToneCap 错误", 0x10); }
                catch { }
                Environment.FailFast("TrueToneCap: 反复发生未处理异常", e.Exception ?? new Exception(msg));
            }

            try
            {
                var crashPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TrueToneCap", "crash.log");
                var dir = Path.GetDirectoryName(crashPath);
                if (dir != null && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(crashPath, fullMsg);
            }
            catch { }
            try { MessageBoxW(0, fullMsg, "TrueToneCap 错误", 0x10); } catch { }
            e.Handled = true;
        };
    }

    // ══ 反复崩溃保护 ══
    // 未处理异常可能来自每帧执行的渲染循环：此时"忽略并继续"会让程序在已损坏的
    // 状态下空转（黑屏/静默失败），用户无从判断。故统计时间窗内的失败次数，
    // 达到阈值即主动退出，由系统错误报告留下现场。
    private const int FailureThreshold = 5;
    private static readonly TimeSpan s_failureWindow = TimeSpan.FromSeconds(30);
    private static int s_failureCount;
    private static DateTime s_firstFailureAt;

    private static void CountStartupFailure()
    {
        var now = DateTime.UtcNow;
        if (s_failureCount == 0 || now - s_firstFailureAt > s_failureWindow)
        {
            s_firstFailureAt = now;      // 超出时间窗则重新计数
            s_failureCount = 0;
        }
        Interlocked.Increment(ref s_failureCount);
    }

    private static bool ShouldAbortOnRepeatedFailure() =>
        Volatile.Read(ref s_failureCount) >= FailureThreshold;

    /// <summary>把濒死异常详情追加写入 crash.log（供事后排查）。</summary>
    private static void WriteCrashLog(string source, string detail)
    {
        try
        {
            var crashPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TrueToneCap", "crash.log");
            var dir = Path.GetDirectoryName(crashPath);
            if (dir != null && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}]\n{detail}\n\n";
            File.AppendAllText(crashPath, line);
        }
        catch { }
    }

    /// <summary>向所有顶级窗口广播"激活"消息，由已运行实例的主窗口响应并前置。
    /// 使用 SendMessageTimeout 而非 SendMessage：避免某个无响应的窗口拖住本进程退出。</summary>
    private static void BroadcastActivateExistingInstance()
    {
        if (ActivateMessage == 0) return;
        // 意图：本进程若持有前台权就让出去，否则接收侧的 Activate()/SetForegroundWindow()
        // 会被系统前台锁直接拒绝（实测被拒：广播 6 ms 内就收到了，Restore/Show/
        // MoveInZOrderAtTop/Activate 全跑了，前台仍是别的窗）。
        // ⚠ 14:33 实测这一条【在本 harness 下没成立】：AllowSetForegroundWindow(ASFW_ANY) ok=False。
        //   归因要说准——那是 PowerShell Start-Process 起的第二实例，它本来就不持有前台权，
        //   所以 False 是这条启动路径的性质，【不能】外推到"用户在 Explorer 里双击 exe"那种情形
        //   （那条路此刻是否持有前台权，本机没有读数）。
        //   调用保留（失败无副作用），返回值落盘见下一行之后——别再把"没生效"记成"没验"。
        // 返回值必须落盘，否则"这处改动到底有没有生效"在本机没有任何读数。
        // 注意这是【第二实例】的进程，日志器可能还没起来 ⇒ 落不下来也要能看出来：
        // 下面那条 Broadcast 完成行是同一进程写的，两行都在才算量到。
        var asfwOk = AllowSetForegroundWindow(ASFW_ANY);
        TrueToneCap.App.Services.LogService.Info("App",
            $"AllowSetForegroundWindow(ASFW_ANY) ok={asfwOk}（第二实例，pid={Environment.ProcessId}）");
        SendMessageTimeout((nint)HWND_BROADCAST, ActivateMessage, 0, 0,
            SMTO_ABORTIFHUNG | SMTO_NORMAL, 1500, out _);
    }

    private static AppThemeMode _currentTheme = AppThemeMode.Default;
    public static AppThemeMode CurrentTheme => _currentTheme;

    /// <summary>检测 Windows 系统是否为深色主题。</summary>
    public static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            // AppsUseLightTheme: 1=浅色, 0=深色
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return true; } // 默认深色
    }

    /// <summary>将 Default 模式解析为实际主题（跟随系统）。</summary>
    public static AppThemeMode ResolveEffectiveTheme(AppThemeMode mode)
    {
        if (mode == AppThemeMode.Default)
            return IsSystemDarkTheme() ? AppThemeMode.Dark : AppThemeMode.Light;
        return mode;
    }

    /// <summary>
    /// 切换应用主题（运行时）。
    /// </summary>
    /// <remarks>
    /// WinUI 3 的 <see cref="Application.RequestedTheme"/> 只能在应用启动、
    /// 首个窗口创建之前设置；运行时再赋值会抛异常（本机实测 0x80131515），
    /// 且异常会让调用方后面的窗口同步/设置保存全部跳过。主题切换必须落到
    /// 每个窗口根元素的 <c>FrameworkElement.RequestedTheme</c> 上，见
    /// <c>MainWindow.SyncWindowTheme</c> / <c>MarkdownDocumentWindow</c>。
    /// </remarks>
    public static void ApplyTheme(AppThemeMode mode)
    {
        _currentTheme = mode;
        var effective = ResolveEffectiveTheme(mode);
        LogService.Info("App", $"主题切换: {mode} → {effective}（运行时走窗口 ElementTheme）");
    }

    /// <summary>从 settings.json 加载主题设置（用于构造函数，在 InitializeComponent 前调用）。</summary>
    /// <remarks>注意: 必须与 SettingsService 的保存路径一致，即 AppContext.BaseDirectory。</remarks>
    private static AppThemeMode LoadThemeFromSettings()
    {
        try
        {
            // ⚠️ 必须引用 SettingsService.SettingsPath 这个唯一事实源，不得各自拼路径。
            //    此前本方法注释写着"即 AppContext.BaseDirectory"，代码却拼 LocalApplicationData ——
            //    注释与实现相反，一旦 SettingsService 换路径，主题加载就会静默读不到而回退默认。
            // 同一条口径：位置存不下时整个程序按默认值运行（见 SettingsService.CanPersist），
            // 主题也不例外 —— 读一份"改了也存不回去"的文件，只会让人误以为设置生效了。
            if (!SettingsService.CanPersist) return AppThemeMode.Default;
            var settingsPath = SettingsService.SettingsPath;
            if (File.Exists(settingsPath))
            {
                var json = File.ReadAllText(settingsPath);
                var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("ThemeMode", out var themeProp))
                {
                    return themeProp.GetString() switch
                    {
                        "Light" => AppThemeMode.Light,
                        "Dark" => AppThemeMode.Dark,
                        "OLED" => AppThemeMode.OLED,
                        _ => AppThemeMode.Default,
                    };
                }
            }
        }
        catch { }
        return AppThemeMode.Default;
    }

    /// <summary>
    /// 判断本次进程是否由 MSIX 清单的 startupTask 拉起。
    /// <para>startupTask 激活不会附带 <c>--autostart</c>；只靠命令行会把打包形态误判为普通启动，
    /// 从而 Activate 主窗口（开机弹窗）。AppLifecycle 的原始激活类型是唯一可靠信号。</para>
    /// </summary>
    private static bool IsStartupTaskActivation()
    {
        try
        {
            var activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            bool isStartupTask = activation.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.StartupTask;
            LogService.Debug("App", $"AppLifecycle 激活类型: {activation.Kind}");
            return isStartupTask;
        }
        catch (Exception ex)
        {
            // 未打包/旧系统上取不到激活信息时按普通启动处理，不能因为探测失败把应用藏起来。
            LogService.Warn("App", $"读取 AppLifecycle 激活类型失败，按普通启动处理: {ex.Message}");
            return false;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 2026-12-05：不再无条件把进程设成 High。截图工具空闲时不需要调度特权，
        // 而 High 会让后台编码和前台程序抢核。改为按状态升降（ProcessTuningService）：
        // 可见空闲 Normal、捕获 AboveNormal、托盘隐藏 BelowNormal。
        try
        {
            System.Diagnostics.Process.GetCurrentProcess().PriorityClass =
                System.Diagnostics.ProcessPriorityClass.Normal;
            LogService.Info("App", "进程优先级基线为 Normal（按状态升降见 ProcessTuningService）");
        }
        catch { }
        // 从程序集读取版本（避免每次发布忘记更新硬编码字符串）
        string ver = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        LogService.Info("App", $"TrueToneCap 启动 v{ver}, OS={Environment.OSVersion}, 进程优先级=Normal(动态)");
        LogService.Info("App", $"命令行: {string.Join(" ", Environment.GetCommandLineArgs())}");
        // ── 初始化应用服务（Settings / Capability / Pipeline / WGC / GPU）──
        LogService.Info("App", "初始化应用服务 (DI 容器)...");
        AppServices.Initialize();
        LogService.Info("App", "应用服务初始化完成");

        // ── 使用构造函数中已设置的 _currentTheme（RequestedTheme 已在此之前设置）──
        var initTheme = _currentTheme;

        // ── 解析启动来源 ──
        // 未打包（绿色包）由 HKCU Run 传入 --autostart；打包（MSIX）由清单 startupTask
        // 激活，系统不会附加 --autostart，必须读 AppLifecycle 的原始激活类型。
        // 两条路径都归一到 isAutostart：只创建窗口、不 Activate，由 MainWindow 缩到托盘。
        bool hasAutostartArg = Environment.GetCommandLineArgs().Any(a =>
            a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
        bool isStartupTask = IsStartupTaskActivation();
        bool isAutostart = hasAutostartArg || isStartupTask;
        LogService.Info("App", $"启动来源: --autostart={hasAutostartArg}, StartupTask={isStartupTask}");

        var window = new MainWindow(isAutostart);
        LogService.Info("App", $"主窗口已创建, 自动启动={isAutostart}");
        // 只到"窗口对象构造完"为止：Activate/Resize 之后打就会把首帧显示时间混进来。
        LogService.Info("App", $"启动: 进程到主窗口 {Environment.TickCount64 - s_startTick}ms");

        // ── 显式设置窗口内容主题（Application.RequestedTheme 可能不被所有控件继承）──
        var effective = ResolveEffectiveTheme(initTheme);
        if (window.Content is FrameworkElement fe)
        {
            fe.RequestedTheme = effective switch
            {
                AppThemeMode.Light => ElementTheme.Light,
                AppThemeMode.Dark or AppThemeMode.OLED => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }

        if (!isAutostart)
        {
            try
            {
                window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1260, 840));
            }
            catch { }
            window.Activate();
            // ── --window-probe：逐扇"运行期才建的 XAML 窗"各真建一次（2026-10-21，台账 §70）──
            // 为什么要有这一档：识字/翻译那扇窗的加载失败原先【1836 条断言一条都抓不到】——
            // 它只在真机上、真走到那一步才现形，而且抛在 DispatcherQueue 回调里，
            // 升级成原生 fail-fast 后连托管日志都没有。构造一次只要 50 ms，判据=退出码。
            if (Environment.GetCommandLineArgs().Any(a =>
                    string.Equals(a, "--window-probe", StringComparison.OrdinalIgnoreCase)))
            {
                _ = window.DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(1500);
                    int bad = 0;
                    // 对照臂：裸 Window（不读任何 .xaml）—— 它要是也失败，说明问题在运行时/时机，不在某一扇窗
                    try { var bare = new Microsoft.UI.Xaml.Window(); bare.Close(); }
                    catch (Exception ex)
                    {
                        bad++;
                        LogService.Error("WindowProbe", $"对照臂：裸 Window 构造失败 {ex.GetType().Name} HR=0x{ex.HResult:X8}",
                            ex, LogCategory.UI);
                    }
                    // 被试臂：OCR/翻译预览窗（2026-10-20 实测每次真用必崩的那一扇）
                    try
                    {
                        const int pw = 64, ph = 48;
                        var px = new byte[pw * ph * 4];
                        for (int i = 0; i < px.Length; i += 4) { px[i] = 255; px[i + 1] = 255; px[i + 2] = 255; px[i + 3] = 255; }
                        var ocr = new TrueToneCap.Core.Services.OcrResult { Text = "probe" };
                        ocr.Lines.Add(new TrueToneCap.Core.Services.OcrLine { Text = "probe", X = 2, Y = 2, Width = 30, Height = 16 });
                        var probe = new OcrPreviewWindow(px, pw, ph, ocr,
                            new TrueToneCap.Core.Services.LlmConfig(), false, null);
                        probe.Close();
                        LogService.Info("WindowProbe", "OcrPreviewWindow 构造成功", LogCategory.UI);
                    }
                    catch (Exception ex)
                    {
                        bad++;
                        LogService.Error("WindowProbe", $"OcrPreviewWindow 构造失败 {ex.GetType().Name} HR=0x{ex.HResult:X8} {ex.Message}",
                            ex, LogCategory.UI);
                    }
                    // 被试臂：二维码结果窗（2026-10-26 随"识别二维码"新增）——
                    // 两条载荷刻意覆盖三件事：XAML 加载、逐类别的卡片构建（红牌/黄牌/警告行）、
                    // Application.Current.Resources 取画刷这些"只在真跑时才现形"的路径。
                    try
                    {
                        const int qw = 64, qh = 48;
                        var qx = new byte[qw * qh * 4];
                        for (int i = 0; i < qx.Length; i += 4) { qx[i] = 255; qx[i + 1] = 255; qx[i + 2] = 255; qx[i + 3] = 255; }
                        var report = new TrueToneCap.Core.Services.QrScanReport();
                        report.Payloads.Add(new TrueToneCap.Core.Services.QrPayload
                        {
                            Raw = "https://example.com/probe", Kind = QrPayloadKind.UrlHttp, DisplayText = "https://example.com/probe",
                        });
                        report.Payloads.Add(new TrueToneCap.Core.Services.QrPayload
                        {
                            Raw = "ms-msdt:-id probe", Kind = QrPayloadKind.DangerousScheme,
                            DisplayText = "ms-msdt:-id probe", HasHiddenChars = true,
                        });
                        var qrWin = new QrResultWindow(qx, qw, qh, report);
                        qrWin.Close();
                        LogService.Info("WindowProbe", "QrResultWindow 构造成功", LogCategory.UI);
                    }
                    catch (Exception ex)
                    {
                        bad++;
                        LogService.Error("WindowProbe", $"QrResultWindow 构造失败 {ex.GetType().Name} HR=0x{ex.HResult:X8} {ex.Message}",
                            ex, LogCategory.UI);
                    }
                    LogService.Info("WindowProbe", bad == 0 ? "全部窗口构造通过" : $"★ 构造失败 {bad} 扇", LogCategory.UI);
                    Environment.Exit(bad == 0 ? 0 : 1);
                });
            }
            // ── --overlay-whitelevel-ab：兜底那一路的【呈现面】亮度 A/B（判据与读法见该文件头）──
            // 与 --window-probe 同一形状：必须在 XAML 应用真起来之后才跑得动（被试臂就是一扇 XAML 窗），
            // 而参照臂复用探针那扇 GDI 补丁窗 —— 两台仪器共用一段实现，"参照"才有内容。
            if (Environment.GetCommandLineArgs().Any(a =>
                    string.Equals(a, Services.OverlayWhiteLevelAb.Flag, StringComparison.OrdinalIgnoreCase)))
            {
                _ = window.DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(1200);
                    int rc = await Services.OverlayWhiteLevelAb.RunAsync();
                    Environment.Exit(rc);
                });
            }
            // ── --preview-ui-probe：选区预览窗的静置提示/尺寸徽标有没有真的画上去 ──
            // 这两件是烘进位图的字，UIA 与本地化扫描都看不见；只能从呈现面像素上取证。
            if (Environment.GetCommandLineArgs().Any(a =>
                    string.Equals(a, Services.PreviewUiProbe.Flag, StringComparison.OrdinalIgnoreCase)))
            {
                _ = window.DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(1200);
                    int rc = await Services.PreviewUiProbe.RunAsync();
                    Environment.Exit(rc);
                });
            }
            // ── --capture-freshness-probe：截图真的落后现实多少毫秒（Phase 0 仪表，读法见该文件头）──
            // 这张表决定"让 WGC 两条池常驻"那 479ms 能不能拿；没有它就不许动捕获层的生命周期。
            // 与上面两个探针同一形状：刻度窗的消息泵要靠 UI 线程活着，所以必须等 XAML 真起来、
            // 且整段在 UI 线程 await（探针内部禁 ConfigureAwait(false)）。
            if (Environment.GetCommandLineArgs().Any(a =>
                    string.Equals(a, Services.CaptureFreshnessProbe.Flag, StringComparison.OrdinalIgnoreCase)))
            {
                _ = window.DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(1200);
                    int rc = await Services.CaptureFreshnessProbe.RunAsync();
                    Environment.Exit(rc);
                });
            }
            // ── --frame-handoff-probe：交给消费者的那一块像素会不会被后续帧改写（路线 B 的验收前提）──
            // 四条臂的读法见该文件头；同样必须跑在 UI 线程（自翻色小窗的 WM_TIMER 靠它泵）。
            if (Environment.GetCommandLineArgs().Any(a =>
                    string.Equals(a, Services.FrameHandoffProbe.Flag, StringComparison.OrdinalIgnoreCase)))
            {
                _ = window.DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(1200);
                    int rc = await Services.FrameHandoffProbe.RunAsync();
                    Environment.Exit(rc);
                });
            }
        }
        // 开机启动：托盘图标注册成功才隐藏；注册失败必须显示窗口，
        // 否则进程还在、却没有任务栏/托盘入口，用户只能去任务管理器结束它。
        else if (!window.IsTrayIconRegistered)
        {
            try
            {
                window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1260, 840));
            }
            catch { }
            window.Activate();
            LogService.Warn("App", "开机自启动时托盘图标注册失败，已显示主窗口以避免无入口进程");
        }
        LogService.Info("App", !isAutostart
            ? "窗口已激活"
            : window.IsTrayIconRegistered ? "开机自启动模式，已隐藏到托盘" : "开机自启动模式，托盘不可用，窗口已显示");
    }
}
