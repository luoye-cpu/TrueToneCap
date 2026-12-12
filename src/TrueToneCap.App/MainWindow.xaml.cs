// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 TrueToneCap contributors
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using Microsoft.Win32;
using System.Text.Json;
using System.Linq;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Windows.Graphics;
using Microsoft.UI;
using WinRT.Interop;
using TrueToneCap.Core.Capture;
using TrueToneCap.Core.Encoding;
using TrueToneCap.Core.Settings;   // FormatOrder：FormatIndex 的持久化契约表（界面格式表必须逐项等于它）
using TrueToneCap.Core.Processing;
using TrueToneCap.Core.ColorManagement;
using TrueToneCap.Core.Metadata;
using TrueToneCap.Core.Annotation;
using TrueToneCap.App.Services;
using TrueToneCap.Core.Logging;   // LogLevel / LogCategory（定义已移到 Core）
using TrueToneCap.App.Models;
using TrueToneCap.Core.Services;
using Vortice.Direct3D11;
using Vortice.Direct3D;

namespace TrueToneCap.App;

public sealed partial class MainWindow : Window
{
    private AppSettingsData _settings => AppServices.Settings.Current;
    private TrayIconManager? _trayIcon;

    /// <summary>托盘入口是否真的挂上 —— 自动启动时若为 false，必须显示窗口，避免无入口孤儿进程。</summary>
    public bool IsTrayIconRegistered => _trayIcon is { IconRegistered: true };
    // 顺序就是 AppSettingsData.FormatIndex 的持久化契约（见 Core 的 FormatOrder）。
    // 2026-09-26：这里【不再携带标签】—— 标签只有 LocaleManager.GetFormatLabel 一个来源。
    // 过去这张表带一份中文 Label、本地化时又另抄一份 7 项数组，两份都能改、改一份就错位
    // （详见交接 §54.1：7 个可见项里 5 个"点谁都不是谁"）。
    private readonly List<OutputFormat> _formats;
    private volatile int _isCapturing; // 0=idle, 1=busy (防重入, 仅保护捕获阶段)
    // ═══ 2026-11-02（D 流第 6 步）动图录制 ═══
    private volatile int _recordingBusy;      // 0=空闲 1=切换中（热键防重入；与 _isCapturing 分开 —— 录制读 SDR 池不排 s_captureLock，与截图并发安全）
    private AnimationRecorder? _recorder;     // 当前录制会话：toggle 之间持有，完成/失败/新开时 Dispose
    /// <summary>
    /// 当前这一拍截图的日志关联 ID（2026-09-21 接 OpId 时加）。
    /// <para>存成字段而不是只靠 <c>AsyncLocal</c>：热键按下 → 选区 → 用户点保存/OCR/翻译，
    /// 中间隔着好几次彼此独立的 UI 事件回调，执行上下文不会自动跨过它们。
    /// 根上 <c>BeginOp()</c> 记下 ID，后续每个根 <c>ContinueOp(_captureOpId)</c> 续上，
    /// 报障时才能把"这几行属于同一次截图"读出来。</para>
    /// </summary>
    private string? _captureOpId;
    private CancellationTokenSource? _captureCts; // 截图/编码取消令牌
    // ═══ 2026-08-16 P2-6 修复: 记录在途编码任务, 新操作/退出前等待其完成 ═══
    // 旧实现 Cancel+Delay(50) 不保证旧编码写入完成 → 截断文件; 且共享 CTS 会让
    // 标注窗口/OCR 预览的保存与进行中的截图互相 Cancel。
    private Task? _captureTask;
    // ═══ 2026-08-25 发布版修复: 后台持续编码 ═══
    // 旧任务 (如 JXL 24s 编码) 不应阻塞新截图 — 编码在后台持续完成。
    // _pendingEncodeTasks 跟踪所有在途编码任务, 退出时等待全部完成。
    // 各任务独立 CancellationTokenSource (旧任务不被新任务取消)。
    private readonly List<Task> _pendingEncodeTasks = [];
    private readonly object _pendingLock = new();
    /// <summary>无感截图的后台编码队列上限。每个 4K HDR CaptureResult 约 126MB 私有像素，
    /// 慢格式（JXL 等）编码未完成时连按热键会同时压住多份；不设上限会变成“每按一次多一份”。
    /// 2026-12-05：改成可按资源档位调整（省内存 2，均衡/高性能 4），默认 4 与既有行为一致。</summary>
    private static int s_maxPendingEncodeTasks = 4;
    private static int MaxPendingEncodeTasks =>
        Math.Clamp(System.Threading.Volatile.Read(ref s_maxPendingEncodeTasks), 1, 8);
    public static void SetMaxPendingEncodeTasks(int value)
        => System.Threading.Volatile.Write(ref s_maxPendingEncodeTasks, Math.Clamp(value, 1, 8));
    /// <summary>省内存档：托盘隐藏且真正空闲时，在 GC 后把工作集页移到 standby。
    /// 只影响 Working Set，不减少 Private/Commit；仅托盘态启用，避免用户回到窗口时缺页。</summary>
    private static bool s_trimWorkingSetOnTrayIdle;
    private void TrackPendingTask(Task task)
    {
        lock (_pendingLock) _pendingEncodeTasks.Add(task);
        // 任务完成后自动从列表移除 (cleanup, 避免内存泄漏)
        _ = task.ContinueWith(t =>
        {
            lock (_pendingLock) _pendingEncodeTasks.Remove(t);
            ScheduleIdleHeapReturn();   // ← 队列空了就顺手把堆段还给 OS
        }, TaskContinuationOptions.ExecuteSynchronously);
    }

    // ═══ 空闲期把 GC 已回收但没归还的堆段还给系统（2026-09-20 实测）═══
    // 现象：5 张 4K HDR 连拍后私有字节 1475MB → 3157MB，静置 40s 不降，看着像泄漏。
    // 但同一段日志里的托管堆在最后一次回收后从 2232MB 掉回 682MB ⇒ 涨的不是"还被引用的对象"，
    // 而是"GC 收完没 decommit 的已提交段"：工作站 GC 只在内存压力下才主动归还，
    // 而截图工具的日常就是"造 280MB 瞬时分配 → 空闲很久"，永远等不到那次压力回收。
    // 所以主动在空闲点做一次 Aggressive 收集。判据（托管堆 vs 私有字节）写在
    // CapturePipelineService.EncodeHdrFrameAsync 的"内存(起)/内存(终)"两行日志里。
    //
    // ⚠ 三道约束，缺一条就会变成"卡用户下一次截图"：
    //   ① 只在【没有捕获在途 && 没有编码任务在跑】时做；
    //   ② 每轮空闲只做一次（_heapReturnScheduled 自旋门闩）；
    //   ③ 延迟 8s —— 连拍用户的手速远快于此，真正空闲下来才动手。
    //   blocking: true 是有意的：非阻塞时 decommit 还没做完就采样，量不出归还效果；
    //   而此刻已确认没有在途工作，一次全量压缩的百毫秒级停顿落在空闲期。
    private int _heapReturnScheduled;

    private int PendingEncodeCount()
    {
        lock (_pendingLock) return _pendingEncodeTasks.Count;
    }

    private bool IsCaptureBusy()
    {
        if (_isCapturing != 0) return true;   // 字段本身就是 volatile，直接读；套 Volatile.Read 反而触发 CS0420
        lock (_pendingLock) return _pendingEncodeTasks.Count > 0;
    }

    /// <summary>
    /// 回收堆段前的"真的空闲"判据。捕获/编码不忙还不够：用户可能正开着预览/标注/OCR 窗口，
    /// 或刚移动过鼠标 —— 此时 <c>GC.Collect(blocking:true)</c> 会暂停整个进程，卡在用户手上。
    /// </summary>
    private bool IsUserIdleForHeapReturn()
    {
        if (_activeHdrWindow is not null || _activeAnnotationWindow is not null
            || _activeOcrPreview is not null || _activeQrWindow is not null)
            return false;

        var li = new LastInputInfo { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref li)) return true; // 拿不到就读不到"有人操作"，不拦
        uint idleMs = unchecked((uint)Environment.TickCount) - li.dwTime;
        return idleMs >= 5000;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LastInputInfo plii);

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyWorkingSet(nint hProcess);

    private void ScheduleIdleHeapReturn()
    {
        if (Interlocked.CompareExchange(ref _heapReturnScheduled, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                if (IsCaptureBusy()) return;
                if (!IsUserIdleForHeapReturn()) return; // 用户正在操作：别做全进程阻塞式回收

                const long MB = 1024 * 1024;
                long before = GC.GetTotalMemory(forceFullCollection: false);
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true);
                long after = GC.GetTotalMemory(forceFullCollection: false);
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                long wsBefore = self.WorkingSet64;
                bool trimmed = false;
                if (s_trimWorkingSetOnTrayIdle && ProcessTuningService.IsTrayHidden)
                {
                    // 只在托盘隐藏态做：用户看不到窗口，下次恢复最多付一次软缺页；
                    // 可见主窗不 trim，避免切回来时整窗缺页。
                    trimmed = EmptyWorkingSet(self.Handle);
                }
                self.Refresh();
                LogService.Info("内存",
                    $"空闲期归还堆段：托管堆 {before / MB}MB → {after / MB}MB；"
                    + $"私有 {self.PrivateMemorySize64 / MB}MB 工作集 {wsBefore / MB}MB → {self.WorkingSet64 / MB}MB"
                    + (s_trimWorkingSetOnTrayIdle ? $"，工作集收缩={(trimmed ? "已执行" : "跳过/失败")}" : ""));
            }
            catch (Exception ex)
            {
                LogService.Warn("内存", $"空闲期归还失败: {ex.GetType().Name} {ex.Message}");
            }
            finally { Interlocked.Exchange(ref _heapReturnScheduled, 0); }
        });
    }
    private bool _isExiting;           // 托盘退出标志（跳过最小化）
    private Services.HdrCaptureWindow? _activeHdrWindow; // 当前活动 HDR 覆盖窗口（应用退出时强制关闭）
    private AnnotationWindow? _activeAnnotationWindow;   // 当前活动标注窗口（应用退出时强制关闭）
    private OcrPreviewWindow? _activeOcrPreview;         // 当前活动 OCR 预览窗口 (2026-08-16 P3-20 新增)
    private QrResultWindow? _activeQrWindow;             // 当前活动二维码结果窗口 (2026-10-26，随"识别二维码"新增)
    private TextBox? _recordingTarget; // 正在录制的快捷键输入框
    private string _hdrSystemHint = ""; // 系统 HDR 状态基础提示 (DetectAndApplySystemCapabilitiesAsync 写入)
    private bool _hdrHardwareSupported; // 硬件是否支持 HDR (能力检测写入, 供格式联动禁用开关)

    // ═══ 2026-09-17：AVIF 选项「按能力暴露」═══
    // 编码器：HDR 时硬件两项（NVENC / QSV）被隐藏，记住用户原来的选择，关掉 HDR 后恢复，
    // 避免"开一次 HDR 就把用户挑的 NVENC 永久改成 Auto"（SaveSettings 会无条件从 UI 回写）。
    private string? _avifEncoderHiddenByHdr;
    // 防重入：改选会触发 SelectionChanged → UpdateQualityPanel → 再次进入本方法。
    private bool _avifOptionsUpdating;
    // ═══ 2026-09-18：AVIF 实测能力探测的"在途"集合 ═══
    // 探测要真编码若干张样张（可能起 avifenc 子进程），而 UpdateQualityPanel 会被
    // 切格式 / 切编码器 / 切 HDR / 能力检测反复调用 ⇒ 必须保证同 kind 只起飞一次。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<AvifEncoderKind, bool> _capsProbing = new();

    // ═══ 2026-08-25 P1 性能优化: StatusTxt 去抖 ═══
    // 多个编码/捕获路径连续 TryEnqueue 状态更新时合并为最后一次, 减少冗余 UI 调度。
    private int _statusDebounceTick;
    private System.Threading.Timer? _statusDebounceTimer;

    // ═══ 2026-10-29 性能：滑块类设置的保存去抖 ═══
    // 每次 ValueChanged 都走完整落盘（差集序列化 + DPAPI×2 + 写盘）⇒ 拖一次滑块打几十次同步 IO。
    // 合并成"停止拖动 500ms 后一次"；退出路径的 SaveSettings() 仍会兜底最后一次。
    private int _settingsSaveTick;
    private System.Threading.Timer? _settingsSaveTimer;
    private void ScheduleSettingsSave()
    {
        var tick = Interlocked.Increment(ref _settingsSaveTick);
        _settingsSaveTimer?.Dispose();
        _settingsSaveTimer = new System.Threading.Timer(_ =>
        {
            if (Interlocked.CompareExchange(ref _settingsSaveTick, tick, tick) != tick) return;
            DispatcherQueue.TryEnqueue(() => AppServices.Settings.SaveQuiet());
        }, null, 500, Timeout.Infinite);
    }

    private void SetStatus(string text)
    {
        var tick = Interlocked.Increment(ref _statusDebounceTick);
        _statusDebounceTimer?.Dispose();
        _statusDebounceTimer = new System.Threading.Timer(_ =>
        {
            // 过期的定时器回调跳过 (已有更新的状态在等待)
            if (Interlocked.CompareExchange(ref _statusDebounceTick, tick, tick) != tick) return;
            DispatcherQueue.TryEnqueue(() => StatusTxt.Text = text);
        }, null, 50, Timeout.Infinite);
    }

    /// <summary>格式能力描述 (2026-08-08 重构: 统一能力表替代硬编码 switch)。</summary>
    private sealed record FormatCapability(
        OutputFormat Format,
        bool SupportsHdr,       // 编码器原生 HDR 支持 (JPEG LI/WebP 不支持)
        bool SupportsWideGamut, // 能否输出广色域 CICP/ICC (GainMap 见 §45：显式选 BT.2020 时整条增益图搬进 2020)
        bool IccEmbeddable,     // 能否嵌入 ICC 元数据
        // 2026-09-19 清理：原 BitDepths / Chroma 两个数组已删除。二者全仓零读取（纯写不读），
        //   且内容与实测结论冲突：WebP 行写着 ["444","420"]，而有损 WebP 格式定义就是 4:2:0
        //   （同一样张只改色度，产物字节完全相同 —— 交接 §27）。留着会让人以为界面下拉的合法集合
        //   由这张表决定，实际各格式的可用组合在 UpdateAvifOptionAvailability / 各编码路径里。
        string Hint);           // 格式提示文本

    private static readonly Dictionary<OutputFormat, FormatCapability> s_formatCaps = new()
    {
        [OutputFormat.PNG] = new(OutputFormat.PNG,
            SupportsHdr: true, SupportsWideGamut: true, IccEmbeddable: true,
            Hint: "✅ 无损格式，支持 HDR (cICP Rec.2100 PQ) + 广色域 ICC。截图首选。"),
        [OutputFormat.JPEG_GAINMAP] = new(OutputFormat.JPEG_GAINMAP,
            SupportsHdr: true, SupportsWideGamut: true, IccEmbeddable: true,
            Hint: "✅ Ultra HDR (ISO 21496-1)：SDR 查看器显示基础图，HDR 查看器还原完整动态范围。目标色域就是【底图】的色彩空间：Rec.709 或显式 Rec.2020（三件一起搬，底图本身仍是 SDR）。"),
        [OutputFormat.JPEG_LI] = new(OutputFormat.JPEG_LI,
            SupportsHdr: false, SupportsWideGamut: true, IccEmbeddable: true,
            Hint: "✅ 8-bit，容器没有 HDR 通道；质量由 butteraugli 距离控制。默认目标 Rec.709，显式选 Rec.2020 才输出 Rec.2020。"),
        [OutputFormat.JPEG_XL] = new(OutputFormat.JPEG_XL,
            SupportsHdr: true, SupportsWideGamut: true, IccEmbeddable: true,
            Hint: "✅ Modular 模式对截图最优，支持 HDR 与广色域；16-bit 声明真实精度。"),
        [OutputFormat.AVIF] = new(OutputFormat.AVIF,
            SupportsHdr: true, SupportsWideGamut: true, IccEmbeddable: true,
            // ═══ 2026-09-18 更新：位深与色度的实际能力取决于所选编码器，提示必须说清边界 ═══
            // · 色度：软件 420/422/444；硬件（NVENC / QSV）AV1 仅 420。
            // · 位深：软件 ≤16-bit（8/10/12 用 avifenc --depth，16 用 AVIF 1.2 的 12+4 扩展）；
            //   NVENC ≤10-bit（真 10-bit 输入）；QSV 8-bit（NV12 输入）。HDR 至少 10-bit。
            // · 真精度：>8-bit 只在「源为 Float16 + 编码器支持真 10-bit 输入」时保留源精度，
            //   否则是容器级升位深（交接 §4.3）。
            // 2026-11-03：HDR 有两种承载（默认 PQ 容器；可切"增益图档"=SDR 底图 + tmap/ISO 21496-1）。
            // 这句必须说明"默认哪档"——默认变了就是所有老用户产物变了，这类改动不能悄悄发生。
            Hint: "✅ 支持 HDR（默认传统 PQ，可切换为增益图档）与广色域；NVENC 硬件加速仅 4:2:0，软件可 4:4:4、12-bit 与 16-bit（12+4 扩展）。位深与色度按所选编码器生效。"),
        [OutputFormat.WebP] = new(OutputFormat.WebP,
            SupportsHdr: false, SupportsWideGamut: true, IccEmbeddable: true,
            Hint: "⚠ 仅 8-bit，容器没有 HDR 通道；默认目标 Rec.709，显式选 Rec.2020 才输出 Rec.2020。适合简单分享。"),
        [OutputFormat.TIFF] = new(OutputFormat.TIFF,
            SupportsHdr: true, SupportsWideGamut: true, IccEmbeddable: true,
            Hint: "✅ TIFF 无损格式，支持 16-bit HDR + ICC 嵌入。适合存档。"),
    };

    private static FormatCapability GetFormatCap(OutputFormat fmt)
        => s_formatCaps.TryGetValue(fmt, out var c) ? c : new FormatCapability(fmt, false, false, true, "");


    // ── 通过 AppServices 访问共享服务（不再本地持有）──
    private WgcCaptureService? _wgcService => AppServices.Wgc;

    public MainWindow(bool isAutostart = false)
    {
        var swXaml = System.Diagnostics.Stopwatch.StartNew();
        this.InitializeComponent();
        swXaml.Stop();

        // ═══ WCAG 2.1 AA: Apply accessibility properties to all UI controls (2026-11-08) ═══
        ApplyAccessibilityProperties(Content as FrameworkElement);

        // XAML 写死中文的按表翻译要在【可视树真的建起来】之后再扫一次：ApplyLocale() 在构造期跑，
        // 那时页面还没实化，VisualTreeHelper 走不到 ⇒ 在根元素 Loaded 后补扫一次，
        // 避免"英文模式静默半套"（扫不到就是扫不到，不能当已经翻译了）。
        HookLocaleSweep(Content as Microsoft.UI.Xaml.FrameworkElement);

        // ═══ 关键修复: _uiReady 在 InitializeComponent 后立即设为 true ═══
        // 但 ApplySettingsToUI 会短暂设为 false 防止事件处理函数覆盖 _settings
        _uiReady = true;

        // ── 拦截窗口关闭 → 最小化到托盘（WinUI 3 必须用 AppWindow.Closing）──
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        // ── 扩展内容到标题栏（消除深色模式顶部白条）──
        appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        appWindow.Closing += (_, e) =>
        {
            if (_isExiting) return; // 托盘"退出"→正常关闭，不拦截

            // ── 托盘图标没挂上 → 不许隐身：否则进程还在、却没有入口能叫回来 ──
            if (_trayIcon is not { IconRegistered: true })
            {
                e.Cancel = true;
                _isExiting = true;
                DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(200);
                    try { SaveSettings(); } catch { }
                    _trayIcon?.Dispose();
                    AppServices.Shutdown();
                    Environment.Exit(0);
                });
                return;
            }

            // ── 无论是否勾选"最小化到托盘"，都先隐藏窗口 ──
            e.Cancel = true;
            _trayIcon?.MinimizeToTray();

            // 未勾选 → 后台静默退出（不占前台资源）
            if (MinimizeTrayChk.IsChecked != true)
            {
                _isExiting = true;
                // 延迟退出：先让窗口动画完成，再后台保存+清理
                DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(200);         // 等隐藏动画完成
                    try { SaveSettings(); } catch { }
                    _trayIcon?.RemoveIcon();
                    _trayIcon?.Dispose();
                    AppServices.Shutdown();
                    Environment.Exit(0);
                });
            }
        };

        // ── 字体注入：在 Content 加载完成后递归遍历可视化树 ──
        // 使用用户选择的字体（如果已设置），否则使用默认回退链
        string initialFont = FontLoader.GetEffectiveFontFamily(_settings.FontFamily);
        if (this.Content is FrameworkElement fe)
        {
            if (fe.IsLoaded)
                FontHelper.ApplyFontToVisualTree(fe, initialFont);
            else
                fe.Loaded += (_, _) => FontHelper.ApplyFontToVisualTree(fe, initialFont);
        }

        // 项序 = FormatIndex 的持久化契约；增删或换序必须同步 Core 的 FormatOrder
        // （那里有旧表→新表的一次性重映射），否则老配置的裸索引会静默指向别的格式。
        // 2026-09-26：摘掉「JPEG Gain Map (HDR)」，它改成 JPEG LI 面板里的开关（见 GainMapEnabled）。
        _formats =
        [
            OutputFormat.PNG,
            OutputFormat.JPEG_LI,
            OutputFormat.JPEG_XL,
            OutputFormat.AVIF,
            OutputFormat.WebP,
            OutputFormat.TIFF,
        ];

        RebuildFormatCombo();
        var swSettings = System.Diagnostics.Stopwatch.StartNew();
        // 314ms 那一格里到底是谁贵，决定后面往哪打：反序列化还是控件回显。
        // 两格之和必须等于外层那句的总时长（判据守恒），所以口径就是"夹在中间"。
        var swLoad = System.Diagnostics.Stopwatch.StartNew();
        LoadSettings();             // 仅加载配置文件，不做检测
        swLoad.Stop();

        // ═══ 关键修复: ApplySettingsToUI 期间禁止事件覆盖 _settings ═══
        _uiReady = false;
        var swEcho = System.Diagnostics.Stopwatch.StartNew();
        ApplySettingsToUI();        // 将配置反映到 UI
        swEcho.Stop();
        _uiReady = true;
        swSettings.Stop();
        // 构造尾巴（托盘/热键/OCR 注册/本地化）一直没单独计过时：它挂在"进程到主窗口"里，
        // 与上面两格合起来解释那 1.07s。
        var swTail = System.Diagnostics.Stopwatch.StartNew();

        // 同步窗口主题到 UI（启动时 ApplyTheme 已设置 Application.RequestedTheme，
        // 但窗口内容元素 fe.RequestedTheme 需要单独设置才能生效）
        SyncWindowTheme();
        UpdateQualityPanel();

        // ── 应用初始语言：必须排在【任何一句界面文字被取出来】之前 ──
        // 原先它在下面 OCR 初始化之后才跑，于是 :288 那句 SetStatus 取到的是
        // LocaleManager.CapabilityDetect 的【中文那一支】，之后再没人重刷 ⇒
        // 英文模式下状态栏启动那几秒一直是「能力检测中...」（15:23 UIA 实测抓到）。
        // 挪到这里即可：LocaleManager.LanguageChanged 全仓零订阅，早发一次没有副作用。
        // ═══ 2026-11-11 语言自动化："auto"（新默认）= 跟随系统，见 ResolveUiLanguage ═══
        LocaleManager.SetLanguage(ResolveUiLanguage(_settings.Language));

        // 已在 LLM/视觉模式时静默拉一次上游模型列表；语言已就位，状态文案不会停在中文。
        if (_settings.TranslationMode is "LLM" or "Vision" && !string.IsNullOrWhiteSpace(_settings.LlmEndpoint))
            _ = RefreshLlmModelsAsync(_settings.LlmModel);

        SetStatus(LocaleManager.CapabilityDetect);   // 原先直写中文，绕过了表里已有的一条

        _trayIcon = new TrayIconManager(this);
        _trayIcon.OnCaptureHotkey = () => DispatcherQueue.TryEnqueue(() => StartSelectionCapture());
        _trayIcon.OnExitApp = () => _isExiting = true;
        _trayIcon.RegisterCaptureHotkey(_settings.Hotkey);

        // 注册无感截图热键
        HotkeyManager.RegisterNamed(this, "silent", _settings.SilentHotkey,
            () => DispatcherQueue.TryEnqueue(() => SilentCapture()),
            ["Ctrl+Alt+Q", "Alt+Shift+Q"]);

        // 注册录制动图热键（2026-11-02 D 流第 6 步：录制激活）。照 silent 的形状：
        // 回调必须 TryEnqueue（WM_HOTKEY 在窗口过程线程触发）；fallback 挡默认键被占的场面。
        HotkeyManager.RegisterNamed(this, "record", _settings.RecordHotkey,
            () => DispatcherQueue.TryEnqueue(() => ToggleRecording()),
            ["Ctrl+Alt+G", "Alt+Shift+G"]);

        // ── 子类化窗口过程以处理托盘消息 ──
        SubclassWindowForTray(hwnd);

        // 开机自启动：这里【只读不写】。
        // 旧写法是启动时 StartupManager.IsEnabled = _settings.AutoStart —— 那是一次注册表【写】，
        // 而 GetAppPath() 取 Environment.ProcessPath，于是"最后启动过的那个 exe"就成了自启动项：
        //   · AutoStart=false 的任何一个 dev 构建起来一次，就把用户已注册的自启动【删掉】；
        //   · AutoStart=true 时则把它改指到那个构建的输出目录（10-02 实测就是这样被改的）。
        // 写这件事只该发生在用户真的动过那个开关之后 —— 那一条在 SyncStartupAndHotkey() 里，
        // 由「保存设置」触发且失败会显式告知。启动路径只做一致性检查并报警，
        // 且那条报警不参与首帧 ⇒ 与 Toast 注册、日志页订阅一起排到首帧之后（见下）。
        // ── 开机静默启动：直接缩小到托盘，不显示窗口 ──
        // 托盘图标没挂上时必须留在前台，否则开机后就是一个没有任何入口的进程
        if (isAutostart && _trayIcon.IconRegistered)
        {
            _trayIcon.MinimizeToTray();
            // 窗口已隐藏，但仍需运行能力检测（确保后续截图正常）
        }

        // ── 异步延迟检测（不阻塞窗口显示） ──
        DispatcherQueue.TryEnqueue(() =>
        {
            _ = RunCapabilityDetectionAsync();
        });

        // ── WGC/GPU 管线已由 AppServices.Initialize() 在 App 启动时完成 ──
        // 预热由 ApplyResourceMode 按档位触发：只有高性能档在 UI 线程建主屏 SDR 会话；
        // 均衡/省内存保持懒启动，不白占 33MB + 会话对象。

        // ── 注册 Toast 通知 ──
        // 与「开机自启动一致性检查」「日志页订阅」一起推迟到首帧之后（2026-10-30 阶段 2）：
        // 这三件都不参与首帧，也不被第一个用户动作依赖（通知要等用户真截图才发）。
        // ═══ 2026-10-30：原先这里还有一次 `Task.Run(MultiOcrService.Initialize)` ——
        //     App.xaml.cs 的启动段已经启动过同一次初始化（内部 _initialized 短路），
        //     这里那次是纯重复投递，已删。模型目录的解析只保留 App 那一处。═══
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try
            {
                bool registered = StartupManager.IsEnabled;
                if (registered != _settings.AutoStart)
                    LogService.Warn("Startup",
                        $"开机自启动的实际状态（{(registered ? "已注册" : "未注册")}）与设置里的 "
                        + $"AutoStart={_settings.AutoStart} 不一致；本进程不自动改写注册表"
                        + "（否则会随最后启动的那个构建漂移），请在设置页按一次「保存设置」以对齐");
            }
            catch (Exception ex) { LogService.Warn("Startup", $"读取开机自启动状态失败: {ex.Message}"); }

            try
            {
                ToastService.Register();
                // 注入通知位置提供器：应用内浮层需要知道用户选的是四角中的哪一个
                // （SettingsService.Current 是实例属性，静态的 ToastService 拿不到，故用委托解耦）
                ToastService.PositionProvider = () => _settings.ToastPosition;
            }
            catch (Exception ex) { LogService.Warn("MainWindow", $"通知注册失败: {ex.Message}"); }

            SubscribeLogEvents();
        });

        // ═══ _uiReady 在 ApplySettingsToUI 之后已置为 true ═══

        // ── 应用本地化文本 + 显示第一页 ──
        ApplyLocale();
        MainNav.SelectedItem = MainNav.MenuItems[0];
        PageOutput.Visibility = Visibility.Visible;

        // 两条打点放在构造函数末尾：紧挨着 App 打的"主窗口已创建"，可逐行对上；
        // 计时区间已在上面各自截断，不受这段尾巴（托盘、热键、OCR、本地化）影响。
        LogService.Info("MainWindow", $"启动: XAML 初始化 {swXaml.ElapsedMilliseconds}ms");
        LogService.Info("MainWindow", $"启动: 设置加载与回显 {swSettings.ElapsedMilliseconds}ms");
        LogService.Info("MainWindow",
            $"启动: 设置两段 = 反序列化 {swLoad.ElapsedMilliseconds} + 回显 {swEcho.ElapsedMilliseconds}ms");
        LogService.Info("MainWindow", $"启动: 构造尾巴（托盘/热键/OCR/本地化） {swTail.ElapsedMilliseconds}ms");
    }

    private async Task RunCapabilityDetectionAsync()
    {
        try
        {
            await Task.Delay(300);
            await DetectAndApplySystemCapabilitiesAsync();
            DispatcherQueue.TryEnqueue(() => StatusTxt.Text = LocaleManager.Ready);
        }
        catch (Exception ex)
        {
            SetStatus($"⚠ {ex.Message}");
        }
    }

    /// <summary>
    /// 更新 GainMap 卡片的亮度基准提示: 当前系统 SDR 白点 + 行业标准 203 nits +
    /// 对应 Windows 'SDR 内容亮度' 滑块建议值。
    /// 滑块映射 (本机实测 13 点采样, 完美线性): nits = 80 + 4 × 滑块 (0-100 → 80-480 nits,
    /// 每格 4 nits)。经 5→100, 39→236 两次独立采样交叉验证一致。
    /// 203 nits (libultrahdr kSdrWhiteNits, Android/影视生态) → 滑块 31。
    /// 注: 此线性映射为 Windows 11 HDR 滑块常见行为 (80~480 nits), 若个别驱动非线性
    /// 请以应用实时显示的系统 SDR 白点为准微调。
    /// </summary>
    private void UpdateGainMapHint(int sdrWhiteNits)
    {
        if (GainMapHintTxt is null) return;
        const float kIndustryStdNits = 203f; // libultrahdr kSdrWhiteNits
        // 本机实测线性映射: nits = 80 + 4 × 滑块 → 滑块 = (nits - 80) / 4
        int currentSlider = sdrWhiteNits > 80
            ? (int)Math.Round((sdrWhiteNits - 80) / 4.0)
            : 0;
        int targetSlider = (int)Math.Round((kIndustryStdNits - 80) / 4.0); // = 31

        string text = sdrWhiteNits > 0
            ? $"系统 SDR 白点 {sdrWhiteNits} nits（行业标准 {kIndustryStdNits:0} nits）"
            : $"系统 SDR 白点未检测到（暂用设置值，行业标准 {kIndustryStdNits:0} nits）";
        text += $"\nWindows「SDR 内容亮度」滑块约 {currentSlider}，对齐 {kIndustryStdNits:0} nits 需 {targetSlider}";
        if (sdrWhiteNits > 0 && Math.Abs(sdrWhiteNits - kIndustryStdNits) > 20)
        {
            text += $"\n💡 建议把滑块调到 {targetSlider}，重启应用生效";
        }
        GainMapHintTxt.Text = text;
    }

    /// <summary>一次性检测所有系统能力（HDR/ACM/ICC/色彩空间），更新 UI 和设置。</summary>
    private async Task DetectAndApplySystemCapabilitiesAsync()
    {
        var cap = await AppServices.Capability.DetectAllAsync();
        _settings.AcmeDetected = cap.SystemAcm;
        _settings.NvencAvailable = cap.NvencAvailable;
        _settings.QsvAvailable = cap.QsvAvailable;
        _settings.SystemSdrWhiteLevel = cap.DisplayPaperWhiteNits;
        _settings.SystemMaxNits = cap.DisplayMaxNits;

        // 色彩管理自 2026-09-22 起【不再有开关】：默认把像素映射进标准色域（sRGB / BT.2020），
        // 所以下面首运行时既不设也不推导"烘焙开关"。ACM 只保证显示器正确显示，不影响截图输出色域。

        if (_settings.FirstRun)
        {
            _settings.FirstRun = false;
            // HDR 硬件支持时默认开启 HDR 模式（即使 Windows HDR 当前未开启）
            _settings.HdrEnabled = cap.SupportsHdr;
            _settings.ColorSpaceIndex = CapabilityService.DetectBestColorSpace(
                cap.SystemHdr, cap.SupportsHdr, cap.SystemAcm, cap.CustomIcc);
            AppServices.Settings.SaveQuiet();
        }
        // ═══ 2026-10-27 用户口径："HDR 下默认应该开启 HDR 输出" ═══
        // 上面那一支只在首运行生效。首运行落在 SDR 屏（或 EDID 没读出来）的用户换了 HDR 屏之后，
        // 盘上的 false 会永久保留 —— 本机实机日志就是这形态：HDR当前启用=True、HDR硬件支持=True，
        // 而 settings.json 里 HdrEnabled=false，"默认开"再也回不来。
        // 只补"用户从没亲手拨过"的那一类：HdrUserToggled 一旦置真就永久尊重用户选择（含"关"）。
        else if (HdrOutputDefault.ShouldAutoEnable(cap.SupportsHdr, _settings.HdrEnabled, _settings.HdrUserToggled))
        {
            _settings.HdrEnabled = true;
            LogService.Info("Capability",
                "检测到 HDR 显示器，且用户从未手动切换过 HDR 开关 ⇒ 按默认开启 HDR 输出"
                + "（拨过一次之后本规则永久失效，关着就一直是关）");
            AppServices.Settings.SaveQuiet();
        }

        // 更新 UI
        DispatcherQueue.TryEnqueue(() =>
        {
            _hdrHardwareSupported = cap.SupportsHdr;
            // 无论 HDR 当前是否开启，只要硬件支持就允许用户切换 (格式联动在 UpdateQualityPanel)
            SetHdrSwitchSilently(_settings.HdrEnabled);

            string hdrText;
            if (cap.SupportsHdr)
            {
                hdrText = cap.SystemHdr
                    ? Trf("✅ HDR 已启用（{0}-bit）", cap.DisplayBitDepth)
                    : LocaleManager.Tr("⚠ HDR 硬件支持但未开启（Windows 显示设置中未开启 HDR）");
            }
            else
            {
                hdrText = LocaleManager.Tr("⚠ 此显示器不支持 HDR");
            }
            var acmText = cap.SystemAcm ? LocaleManager.Tr(" | ACM 已启用（系统管理显示器色彩）") : "";
            // 显示系统 SDR 白点 (GainMap 亮度基准) — 帮助用户匹配第三方查看器
            string sdrWhiteText = cap.DisplayPaperWhiteNits > 0
                ? Trf(" | SDR 白点 {0} nits", cap.DisplayPaperWhiteNits)
                : "";
            // 显示 HDR 峰值亮度 (GainMap headroom 依据, DXGI MaxLuminance)
            string maxNitsText = cap.DisplayMaxNits > 0 && cap.SupportsHdr
                ? Trf(" | 峰值 {0} nits", cap.DisplayMaxNits)
                : "";
            HdrHintTxt.Text = hdrText + acmText + sdrWhiteText + maxNitsText;
            _hdrSystemHint = hdrText + acmText + sdrWhiteText + maxNitsText; // 供格式 HDR 联动拼接

            // GainMap 亮度基准提示 (SDR 白点 + 行业标准 203 + Windows 滑块建议)
            UpdateGainMapHint(cap.DisplayPaperWhiteNits);

            // 色彩管理不可关 ⇒ 这里只报"会做什么"，不再有开关与"是否可用"的置灰逻辑。
            if (cap.SystemAcm)
                IccHintTxt.Text = LocaleManager.Tr("ACM 已启用 — 像素会映射到所选目标色域（Rec.709 / Rec.2020）。");
            else if (cap.CustomIcc)
                IccHintTxt.Text = Trf("检测到校色 ICC → 映射到 {0}", ColorProfileProvider.GetColorSpaceDisplayName(GetSelectedColorSpaceTag()));
            else
                IccHintTxt.Text = LocaleManager.Tr("未检测到校色 ICC；目标色域即像素与容器声明所用的原色。");

            UpdateAvifEncoderLabels();

            // 按当前格式刷新 HDR 开关状态 + 联动提示 (格式不支持 HDR 时禁用)
            UpdateQualityPanel();
        });
    }

    private void UpdateQualityPanelForAvifHardware()
    {
        // Auto 模式：本机任一硬件 AV1 编码器可用即视为走硬件；手动模式按所选种类判断。
        var kind = AvifEncoderCapabilities.Parse(
            (AvifCodecCbo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "LibAom");
        // ═══ 2026-09-19（用户决定）：Auto 现在【按色度过滤】⇒ 必须问解析结果 ═══
        // 请求 422/444 时 Auto 会选 libaom（硬件给不出广色度），此时仍是软件编码。
        // 这里走 PickAvailableKind 而不是自己写"色度==420 且有硬件"——
        // 后者会变成 Auto 规则的第二处事实源，改一处漏一处（本节上方那段历史就是这么来的）。
        var resolved = kind == AvifEncoderKind.Auto
            ? AvifEncoderSelector.PickAvailableKind(_settings.ChromaAvif, _settings.BitDepthAvif)
            : kind;

        // CRF 下限只有一个事实源：能力表。NvEncoderNative 写 constQP 前问的是同一张表，
        // 所以"界面划不到 0"与"管线送不出 0"不会各走各的（settings.json 遗留值走后者）。
        QualitySld.Minimum = Math.Max(QualitySld.Minimum,
                                      AvifEncoderCapabilities.MinCrf(resolved));
    }

    // 注: 设置相关方法（LoadSettings / ApplySettingsToUI / SetComboByTag / SaveSettings /
    // SaveSettingsQuiet / SyncStartupAndHotkey）已迁移至 MainWindow.Settings.cs
    // （MainWindow.xaml.cs 过大，按职责拆分为多个 partial class 文件）。

    // ── 浏览文件夹 ──

    private async void OnBrowsePath(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary;
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null) { PathTxt.Text = folder.Path; _settings.OutputPath = folder.Path; AppServices.Settings.SaveQuiet(); }
    }

    // ── 动态格式面板 ──

    private void OnFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateQualityPanel();
        // ═══ 重建格式下拉时的中间态不许写盘 ═══
        // 换 ItemsSource 会把 SelectedIndex 打回 -1（WinUI 行为），而这个事件在 _uiReady 之后
        // 会一路走到 SaveQuiet —— 于是每次启动/每次换语言都把 FormatIndex=-1 原样落进设置文件
        // （2026-10-31 全管线审查批3 归因：主窗口之前那 3 次写盘的第 2 发）。
        // 崩在中间态与恢复之间，盘上就留下 -1，下次启动靠 LoadSettings 的钳制才没出事。
        // ⚠ 只拦持久化，界面刷新（上面那行 UpdateQualityPanel）照做 —— 换语言后质量面板的
        //    标签必须重画，把整条 handler 挡掉会退回"默认选项缺失"那一族。
        if (_formatComboRebuilding) return;
        _settings.FormatIndex = FormatCbo.SelectedIndex;
        AppServices.Settings.SaveQuiet();
    }

    /// <summary>
    /// 质量面板的程序性刷新入口 —— 整段过程<b>不得回写设置</b>（判据见 <see cref="_qualityPanelUpdating"/>）。
    /// </summary>
    private void UpdateQualityPanel()
    {
        _qualityPanelUpdating = true;
        try { UpdateQualityPanelCore(); }
        finally { _qualityPanelUpdating = false; }
    }

    private void UpdateQualityPanelCore()
    {
        if (FormatCbo.SelectedIndex < 0) return;
        var format = _formats[FormatCbo.SelectedIndex];
        var encoder = EncoderFactory.Create(format);
        var (min, max, def, scale) = encoder.GetQualityRange();

        QualityLabel.Text = ScaleText(scale);
        QualitySld.Minimum = min;
        QualitySld.Maximum = max;
        QualitySld.SmallChange = 0.1;
        QualitySld.LargeChange = 0.5;
        // GainMap 也是 butteraugli 距离 (0.5-3.0, 与 JPEG LI 同类型) → 支持小数步进 + 手动输入
        bool precise = format is OutputFormat.JPEG_LI or OutputFormat.JPEG_XL or OutputFormat.JPEG_GAINMAP;
        QualitySld.StepFrequency = precise ? 0.1 : 1.0;

        // 无损格式没有"质量"这个参数（区间退化成一点）⇒ 整行收起，而不是留一根
        // 划不动的滑块 + 只能填 100 的输入框。判据问 Core 的 QualityIsFixed，
        // 不在此点名格式：旧写法 `format != OutputFormat.PNG` 就漏掉了同样是 (100,100) 的 TIFF。
        bool noQualityKnob = encoder.QualityIsFixed;
        QualityRow.Visibility = noQualityKnob ? Visibility.Collapsed : Visibility.Visible;
        QualitySld.IsEnabled = !noQualityKnob;

        // ── 格式专属提示 (2026-08-08: 能力表驱动) ──
        var cap = GetFormatCap(format);
        // 翻译只能发生在这里，不能发生在 s_formatCaps 的声明处：那张表是 static readonly
        // + 编译期常量，在声明处翻会把语言冻结在类型初始化那一刻，而它与 SetLanguage() 的先后没有保证。
        // Tr() 未命中就原样返回 ⇒ 中文模式下这两条与改动前逐字相同。
        int sdrWhite = _settings.SystemSdrWhiteLevel > 0 ? _settings.SystemSdrWhiteLevel : 80;
        FormatHintTxt.Text = CurrentFormat() == OutputFormat.JPEG_GAINMAP
            ? LocaleManager.Tr("✅ Ultra HDR (ISO 21496-1)。编码基准 = 系统 SDR 白点 ") + sdrWhite
              + LocaleManager.Tr(" nits。兼容查看器（Chrome/照片）自动对齐；若查看器固定 203 nits，请手动把参考白度调到 ") + sdrWhite + "。"
            : LocaleManager.Tr(cap.Hint);

        // ── HDR 能力联动 (2026-08-08: 格式能力表驱动) ──
        // 系统 HDR 状态提示 + 格式不支持 HDR 时的降级警告 + GainMap 色域说明
        if (HdrHintTxt is not null)
        {
            // 格式不支持 HDR → 禁用 HDR 开关 (所有编码路径均用 IsOn&&IsEnabled 判断 → 自动 SDR 降级)
            // 硬件不支持 → 同样禁用
            HdrSwitch.IsEnabled = _hdrHardwareSupported && cap.SupportsHdr;
            string fmtHdrWarn;
            if (!cap.SupportsHdr)
            {
                // 这个格式没有 HDR 通道 ⇒ 开关置灰。措辞只说【这一档真实能做到什么】：
                // 可选目标色域 2026-09-19 起只剩 sRGB / BT.2020（P3、Adobe RGB 已从界面移除），
                // 而"ICC 烘焙开关"2026-09-22 也删了 —— 原先那句还在教用户去开一个不存在的开关、
                // 选一个选不到的色域。"Gain Map"现在也不是格式而是 JPEG LI 下的开关，不能列进"换格式"的建议里。
                // ⚠ 2026-10-06：原来那句"广色域目标仍然生效"已不准确 —— JPEG 与 WebP 的默认档
                //   从这轮起就是 Rec.709（Core 的 ColorDecision.DefaultsToRec709），「跟随显示器」
                //   解析成广色域【不会】让它们输出 Rec.2020。所以这里必须把条件说全：
                //   宽色域只在你亲手选 Rec.2020 时才生效。
                fmtHdrWarn = _hdrHardwareSupported
                    ? "\n🔒 此格式没有 HDR 通道 — HDR 开关不可用，产物是 8-bit SDR。"
                      + (cap.SupportsWideGamut
                          ? " Rec.2020 目标仍需亲手选择才生效。"
                          : "")
                      + " 要 HDR 请改用 PNG / JPEG XL / AVIF / TIFF，或在 JPEG 下打开「附带增益图」。"
                    : "\n🔒 此显示器不支持 HDR — HDR 开关已禁用。";
            }
            else
            {
                fmtHdrWarn = "";
            }
            // 原 wideWarn（"GainMap 的 Base 恒为 sRGB，目标色域不影响像素"）已删 —— §45/§46 后该句为假，
            // 且它是全表唯一的 SupportsHdr && !SupportsWideGamut 组合，条件恒假即死分支。
            HdrHintTxt.Text = _hdrSystemHint + fmtHdrWarn;
        }

        // ── 格式专属选项卡片 ──
        bool isAvif = format == OutputFormat.AVIF;
        // 2026-09-26（用户口径）：GainMap 不再是独立格式，而是 JPEG LI 卡片里的一个开关。
        // 判据只有一个来源（_settings.GainMapEnabled）；编码侧的格式翻译在 CurrentFormat() 里做，
        // 两处各判一次就会出现"界面按开关显示、产物却是另一种格式"的对不上账。
        bool isJpegLi = format == OutputFormat.JPEG_LI;
        bool gainMapOn = isJpegLi && _settings.GainMapEnabled;

        // 开关本身只在 JPEG LI 下出现；增益图专属的两行（说明 + 模式）只在开关打开时出现。
        // IsChecked 是程序赋值 —— OnGainMapToggled 里靠 _qualityPanelUpdating 同一手法挡住回写。
        if (GainMapEnableChk is not null)
        {
            GainMapEnableChk.Visibility = isJpegLi ? Visibility.Visible : Visibility.Collapsed;
            GainMapEnableChk.IsChecked = _settings.GainMapEnabled;
        }
        bool showGm = gainMapOn;
        if (GainMapOptionsDesc is not null) GainMapOptionsDesc.Visibility = showGm ? Visibility.Visible : Visibility.Collapsed;
        if (GainMapModeRow is not null) GainMapModeRow.Visibility = showGm ? Visibility.Visible : Visibility.Collapsed;
        // 元数据方式行已删（2026-11-03 二次收口：JPEG 恒写 ISO 21496-1，不做用户抉择）
        if (GainMapHintTxt is not null) GainMapHintTxt.Visibility = showGm ? Visibility.Visible : Visibility.Collapsed;

        // ⚠ 2026-11-04 接线审查（E-1）：「HDR 承载方式」这一格的可见性【已下移】到本方法
        //   后半段 gainMapOn/else 定稿 HDR 开关之后。原先写在这里读到的是【上一形态】留下的
        //   HdrSwitch.IsOn —— 从"JPEG LI + 增益图（HDR 被锁成开）"切到 AVIF 时，这一句看到
        //   IsOn=true 就把格子点亮，随后 else 分支才把开关回填成用户真正设置的关，
        //   而程序赋值不会触发 OnHdrToggled 重算 ⇒ 留下一格"动了没反应"的假配置控件。
        //   这正是下面注释原本要避免的形态，只是判断排错了时机。

        // ═══ 2026-09-27：这里曾经加过"当前格式没有 HDR 通道 ⇒ 把 Rec.2020 那一档禁选" ═══
        // 撤掉了，因为实测把前提打掉了：JPEG LI 与 WebP 确实【没有】HDR 通道（SupportsHdr=false，
        // HDR 开关会落空成 8-bit SDR），但它们都有一条能用的【广色域 SDR】声明通道 ——
        // 取 artifacts/precision/cicp 那组产品自己产出的样张读字节：
        //   cc_webp_bt2020.webp  2644 B，ICCP 块在偏移 30，里面是自产 ICC profile，字节数随构建器变化，别抄进文案（acsp 在 74）
        //   cc_webp_srgb.webp     524 B，无 ICCP（sRGB 目标本来就不该写，这一格是对照组）
        //   cc_jpegli_bt2020.jpg 2949 B，APP2/ICC_PROFILE + acsp 在 56
        //   cc_jpegli_srgb.jpg    833 B，无 ICC
        // ⇒ 把 Rec.2020 对这两个格式禁掉，砍掉的是"实测成立的能力"，还会与三档策略里
        //   "广色域面板 ⇒ BT2020 + SDR" 那条已拍板的口径正面冲突（自动档照样会解析成 2020，
        //   于是变成"界面不让你选、产物却在做"的第三种不一致）。
        // 描述不清的部分改到文案里去解决（FormatColorFacts 的 JPEG LI / WebP 两行现在明说
        // "没有 HDR 通道 ≠ 不能声明 Rec.2020 原色"）。

        // ═══ 增益图态的 HDR 锁定 (2026-08-09 起)；色域锁定已于 2026-09-23 解除 ═══
        // 增益图就是 Ultra HDR ⇒ HDR 开关必须锁住开启（关掉就没有增益图，这个形态不成立）。
        // 但【色域不再锁定】：JpegGainMapEncoder 真的读 ColorSpaceTag ——
        //   Rec.709 ⇒ base/增益比/声明三件同在 Rec.709 原色；显式 Rec.2020 ⇒ 整条增益图搬进 2020。
        //   这正是"色彩空间影响的是底图的色彩空间"，合并成开关后这条语义原样保留。
        // 锁定仍只作用于 UI、不写 _settings（2026-08-16 P2-7 的教训：状态粘住会永久翻转用户偏好）。
        if (gainMapOn)
        {
            HdrSwitch.IsEnabled = false;
            SetHdrSwitchSilently(true);
            if (ColorCbo is not null) ColorCbo.IsEnabled = true;
            if (HdrHintTxt is not null)
            {
                HdrHintTxt.Text = _hdrSystemHint
                    + "\n🔒 增益图为 Ultra HDR：HDR 输出锁定开启；底图恒为 SDR，HDR 由增益图还原。";
            }
            // ═══ 2026-11-04（用户口径）：增益图态底图恒 4:4:4 ⇒ 色度下拉必须禁用 ═══
            // 管线对 JPEG_GAINMAP 不再读 ChromaJpegLi（见 CapturePipelineService 的 switch）。
            // 不禁用就是"改了不生效"的假配置；禁用与说明成对出现，用户不会以为控件坏了。
            // 只动 IsEnabled、不写 _settings —— 与 HDR 锁定同一手法，离开增益图态自动还原。
            if (ChromaJpegLiCbo is not null) ChromaJpegLiCbo.IsEnabled = false;
            if (ChromaJpegLiNoteTxt is not null)
            {
                // ⚠ 必须写成【单一字面量】：本地化死键判据按"完整中文键在源码里连续出现"计数，
                //   拆成两段拼接会让表键变成死键（2026-11-04 门禁当场抓到一次）。
                ChromaJpegLiNoteTxt.Text = LocaleManager.Tr("增益图态底图恒为 4:4:4（底图会被乘增益放大还原，色度精度优先于体积）；关闭「附带增益图」后可再选。");
            }
        }
        else
        {
            HdrSwitch.IsEnabled = _hdrHardwareSupported && cap.SupportsHdr;
            // 离开增益图态 ⇒ 开关回到用户自己的设置。少了这一句，锁开那一次的 true 会一直留在界面上
            // （界面上是开、编码时读的却是 settings 里的关，两边说的不是一件事）。
            SetHdrSwitchSilently(_settings.HdrEnabled);
            if (ColorCbo is not null) ColorCbo.IsEnabled = true;
            // 色度下拉与说明文字同步还原（说明文字还原成 XAML 里的原文，两处口径一致）。
            if (ChromaJpegLiCbo is not null) ChromaJpegLiCbo.IsEnabled = true;
            if (ChromaJpegLiNoteTxt is not null)
            {
                ChromaJpegLiNoteTxt.Text = LocaleManager.Tr(
                    "采样越高色度越准、体积越大：4:4:4 不压缩色度，4:2:0 体积最小。");
            }
        }

        // ═══ 「HDR 承载方式」可见性：必须排在 gainMapOn/else 定稿 HDR 开关【之后】═══
        // 2026-11-04 接线审查（E-1）修：原先这一段在开关回填之前就执行，读到的是上一形态的
        // IsOn ⇒ "JPEG LI+增益图（锁开）→ 切 AVIF"会点亮这格而开关随后变关，且程序赋值不触发
        // OnHdrToggled 重算，于是留下一格"动了没反应"的假配置控件。
        // 口径同时统一成 IsOn && IsEnabled（与本方法 :700/:801 及 UpdateAvifOptionAvailability
        // 用的 `hdr = IsOn && IsEnabled` 同一把尺）：SDR-only 屏上盘里 HdrEnabled=true 时，
        // 开关虽显示"开"却被禁用、管线会把 HDR 夹掉（ColorDecision 的 HdrClamped），
        // 只看 IsOn 就会点亮一个对产物毫无影响的格子。
        bool hdrEffective = HdrSwitch.IsOn && HdrSwitch.IsEnabled;
        if (AvifHdrModeRow is not null)
            AvifHdrModeRow.Visibility = isAvif && hdrEffective ? Visibility.Visible : Visibility.Collapsed;
        if (AvifHdrModeHintTxt is not null)
            AvifHdrModeHintTxt.Visibility = isAvif && hdrEffective ? Visibility.Visible : Visibility.Collapsed;

        // ═══ 色彩页那张卡跟着面板一起刷：HDR 开关刚被上面的格式联动改过（禁用/锁定），
        // 卡片读的正是编码路径用的同一个谓词，晚一步刷新就会显示"HDR 直通"而产物是 SDR。
        // 放在这里是【唯一】一处：切格式、切增益图开关、切 HDR、显示器变更都先经过本函数，
        // 不必在每个事件处理器里各记一遍（历史上漏的就是 OnGainMapToggled —— 开关一开，
        // 目标行还按 JPEG LI 说话，而产物已经是底图 + 增益图）。═══
        // ═══ 色彩页那张卡跟着面板一起刷，而且是【唯一】一处刷新点 ═══
        // 这张卡要说的是"HDR 开关 + 目标色域 + 当前格式 ⇒ 产物长什么样"，而上面刚把 HDR 的
        // 可用性与增益图锁定的最终状态定下来（置灰、锁开）。放在它前面就会读到被覆盖前的值；
        // 放进各 handler 则要求每个改这三样控件的入口都记得调用 —— 增益图开关正是这样漏掉过一次。
        // 卡片读的正是编码路径用的同一个谓词，晚一步刷新就会显示"HDR 直通"而产物是 SDR。
        RefreshColorMappingUi();

        PngOptionsCard.Visibility = format == OutputFormat.PNG ? Visibility.Visible : Visibility.Collapsed;
        JpegXlOptionsCard.Visibility = format == OutputFormat.JPEG_XL ? Visibility.Visible : Visibility.Collapsed;
        JpegLiOptionsCard.Visibility = isJpegLi ? Visibility.Visible : Visibility.Collapsed;
        WebPOptionsCard.Visibility = format == OutputFormat.WebP ? Visibility.Visible : Visibility.Collapsed;
        TiffOptionsCard.Visibility = format == OutputFormat.TIFF ? Visibility.Visible : Visibility.Collapsed;
        // ═══ 2026-09-27 修回归：这一行在 v0.3.5-beta（0.3.5-beta 发布提交）里被删掉了 ═══
        // `AvifOptionsCard` 在 XAML 里是 Visibility="Collapsed"，全仓【只有这里】会点亮它，
        // 于是 AVIF 的「编码器 / 色度采样 / .png 后缀」三行在任何状态下都不再出现，
        // 只有后来拆出去的 AvifBitDepthCard 还亮着 —— 用户看到的就是"AVIF 没有编码器可选"。
        // 门禁现在有一条锁：以 Collapsed 起步的 *Card 必须能在代码里找到它的 .Visibility 赋值。
        AvifOptionsCard.Visibility = isAvif ? Visibility.Visible : Visibility.Collapsed;
        // P1-3: AVIF 位深选项卡片（与 AvifOptionsCard 联动）
        if (AvifBitDepthCard is not null)
            AvifBitDepthCard.Visibility = isAvif ? Visibility.Visible : Visibility.Collapsed;
        if (gainMapOn && GainMapHintTxt is not null)
        {
            var gmTag = (GainMapModeCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Gray";
            GainMapHintTxt.Text = gmTag == "Gray"
                ? LocaleManager.Tr("灰度增益：只编码亮度差，体积最小，适合文字与图标。")
                : LocaleManager.Tr("RGB 增益：三通道独立编码，色彩更准，适合彩色截图。");
        }

        // AVIF + NVENC/QSV 不支持 CRF=0 无损
        if (isAvif)
        {
            // ═══ 2026-09-16 重构：按单一「AVIF 编码器」下拉判断硬件路径（NVENC/QSV 不支持无损）═══
            UpdateQualityPanelForAvifHardware();
            // ═══ 2026-09-17：切格式 / 切 HDR 后刷新色度、位深可用性 ═══
            // 放在此处而非分支外：HdrSwitch.IsEnabled 已在上面按当前格式更新完毕。
            UpdateAvifOptionAvailability();
            // ═══ 2026-09-18：后台实测该编码器的能力，回来再刷一次（下拉按实测值收敛）═══
            RefreshAvifMeasuredCaps();
        }

        // Quality 优先使用该格式已保存值（每格式独立，切换格式不互相覆盖）
        double savedQ = _settings.GetQuality(CurrentFormat());
        double useQ = (savedQ >= QualitySld.Minimum && savedQ <= QualitySld.Maximum) ? savedQ : def;
        QualitySld.Value = useQ;
        QualityLbl.Text = useQ.ToString("F1");
        QualityTxt.Text = useQ.ToString("F1");
        QualityTxt.Visibility = precise ? Visibility.Visible : Visibility.Collapsed;
        // 长质量描述放到独立整行（避免被窄列遮挡）。写入点只有一个：SetQualityDescription，
        // 它对无损格式给 range.Label、对有损格式给 GetQualityDescription。
        SetQualityDescription(encoder, useQ);
        QualityDescTxt.Visibility = Visibility.Visible;
    }

    // ═══ 2026-09-16 重构：单一「AVIF 编码器」下拉（Auto/Qsv/LibAom/SvtAv1/Nvenc；
    //     Avifenc 于 2026-09-24 降为内部值，不再是用户可选项）═══
    // Auto 由能力表硬件优先挑选；手动选择尊重用户。原「编码后端 + 软件编码器」两层已合并。
    private void OnAvifEncoderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        var tag = (AvifCodecCbo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "LibAom";
        _settings.AvifEncoder = tag;
        // 软件编码器（libaom/svt）由 SelectByKind 按调用解析（P2-5 修复：
        // 不再写全局静态 NativeAvifEncoder.Codec，避免并发编码任务互相覆盖）。
        UpdateAvifEncoderLabels();
        // ═══ 2026-09-17：换编码器 ⇒ 色度 / 位深的可用组合随之变化，必须同步刷新 ═══
        UpdateAvifOptionAvailability();
        UpdateQualityPanel();
        AppServices.Settings.SaveQuiet();
    }

    /// <summary>更新「AVIF 编码器」下拉项：标记本机可用性，并动态显示该编码器能力（色度/位深）。</summary>
    /// <summary>
    /// 编码器下拉的项文字：<b>只有名字</b>，外加"本机不可用"这一个状态标记。
    /// <para>2026-09-25（用户口径）：原先这里把整张规格表拼进项文字
    /// （<c>libaom · 420/422/444 / SDR ≤12-bit · HDR 10-bit · 真 10-bit 输入（实测）✓</c>），
    /// 在窄下拉里必然截断，而且这些信息灰字 <c>AvifCodecHintTxt</c> 本来就按当前所选编码器动态给了一份
    /// （可用色度 / 可用位深 / 实测 vs 声明 / 真 10-bit 输入 / 不可用原因）
    /// —— 同一件事写两处就一定会漂，用户在下拉里看到的只是第三份缩写。</para>
    /// <para>Auto 项刻意跳过：能力表里没有 Auto 这一档，<c>AvifEncoderCapabilities.Caps</c> 查不到时
    /// 会回落成 libaom 的能力，照名字改会把「自动」变成「libaom」。Auto 的显示名就是 XAML 里的「自动」。</para>
    /// </summary>
    private void UpdateAvifEncoderLabels()
    {
        if (AvifCodecCbo is null) return;
        foreach (ComboBoxItem item in AvifCodecCbo.Items)
        {
            if (item.Tag as string is not { } tag || tag == "Auto") continue;
            var kind = AvifEncoderCapabilities.Parse(tag);
            string name = AvifEncoderCapabilities.Caps(kind).DisplayName;
            // 名字与状态后缀都是中文成品串（前者来自 Core 的能力表）⇒ 英文模式下要过一层 CoreText，
            // 否则英文界面会出现 "libaom（本机不可用）" 这种半中半英。中文模式原样返回。
            item.Content = CoreText(name, CoreAvifBackendTexts)
                + (AvifEncoderSelector.IsKindAvailable(kind)
                    ? "" : CoreText("（本机不可用）", CoreAvifBackendTexts));
        }
    }

    /// <summary>
    /// 该编码器是否支持【真 10-bit 输入】（决定 >8-bit 位深是否真的保留源精度）。
    /// <para>直接查后端实例上的 <c>IAvifEncoder.SupportsTrue10BitInput</c>，UI 不另立一份
    /// "谁支持"的清单（能力表与实际实现一旦分叉，UI 就会先撒谎）。
    /// 只对具体种类查询：<c>Nvenc</c> 返回的是缓存单例、无探测开销；<c>Auto</c> 不查，
    /// 否则会在 UI 线程触发硬件可用性探测。</para>
    /// </summary>
    private static bool SupportsTrue10BitInput(AvifEncoderKind kind)
        => kind is AvifEncoderKind.Nvenc
           && AvifEncoderSelector.SelectByKind(kind).SupportsTrue10BitInput;

    // ═══ 2026-09-17 联动（第二版）：按能力"暴露"，而不是"置灰" ═══
    // 与上一版（item.IsEnabled = false）的区别：不支持的组合直接从下拉里消失，
    // 用户根本点不到，而不是"能点到但变灰、截图那一刻才降级提示"（事后告知 → 事前阻止）。
    //
    // 三条暴露规则：
    //   · 色度：Caps(kind).Supports{420,422,444}。硬件（NVENC / QSV）只有 420 ⇒ 422/444 隐藏。
    //   · 位深：HDR 恒 10-bit（软件 avifenc --depth 10 硬编码；NVENC HDR 直通同为 10-bit）；
    //     SDR 按 SdrBitDepthFor（软件 10/12；NVENC 实测 10，QSV 8）。
    //   · 编码器：HDR 时隐藏不支持 HDR 路径的种类 —— 2026-09-18 起**只剩 QSV**
    //     （NV12 8-bit 输入，喂不进 PQ 像素）。NVENC 的 HDR 10-bit 直通已接通，不再隐藏；
    //     判断统一走 AvifEncoderCapabilities.SupportsHdrPath，不要在本方法里按"是否硬件"另判一次。
    //
    // ⚠ 选中项被隐藏时必须【先改选、后隐藏】并同步写 _settings：
    //   选项消失了却还留着旧选择 ⇒ SaveSettings 会把 SelectedItem 为 null 兜底成
    //   "Auto" / 10 / 444，用户的设置被静默改写（与「色度单一事实源」同型缺陷）。
    private void UpdateAvifOptionAvailability()
    {
        if (!_uiReady || _avifOptionsUpdating) return;
        if (FormatCbo.SelectedIndex < 0 || FormatCbo.SelectedIndex >= _formats.Count) return;
        if (_formats[FormatCbo.SelectedIndex] != OutputFormat.AVIF) return;

        _avifOptionsUpdating = true;
        try
        {
            bool hdr = HdrSwitch.IsOn && HdrSwitch.IsEnabled;

            // ── ① 编码器下拉：HDR 时隐藏不支持 HDR 路径的种类（现只剩 QSV），并记住原选择 ──
            //    以便关 HDR 后恢复，避免"开一次 HDR 就把用户挑的 QSV 永久改成 Auto"。
            if (AvifCodecCbo is not null)
            {
                AvifCodecCbo.IsEnabled = true;
                string curEncTag = (AvifCodecCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "LibAom";
                // ═══ 2026-09-17 修复：旧记录在用户改选后必须作废 ═══
                // 旧实现只在"当前项是硬件"时写入 _avifEncoderHiddenByHdr，永不清除。
                // 于是用户在 HDR 下改选 Auto / libaom（它们支持 HDR）后，字段里仍是旧的硬件名；
                // 一关 HDR 就被无条件"恢复"回那个用户早已放弃的硬件编码器 —— 静默改回用户的选择。
                // 现在只要当前选择支持 HDR，就清除记录（用户已主动选了别的）。
                if (hdr)
                {
                    if (AvifEncoderCapabilities.SupportsHdrPath(AvifEncoderCapabilities.Parse(curEncTag)))
                        _avifEncoderHiddenByHdr = null;
                    else
                        _avifEncoderHiddenByHdr = curEncTag;
                }

                SetItemsVisible(AvifCodecCbo, item => !hdr
                    || AvifEncoderCapabilities.SupportsHdrPath(
                        AvifEncoderCapabilities.Parse(item.Tag as string ?? "Auto")));

                if (!hdr && _avifEncoderHiddenByHdr is { Length: > 0 } restore)
                {
                    _avifEncoderHiddenByHdr = null;
                    foreach (ComboBoxItem item in AvifCodecCbo.Items)
                        if (item.Tag as string == restore) { item.IsSelected = true; break; }
                }
            }

            // 编码器可能刚被改选 ⇒ 必须重新读一次 kind
            var kind = AvifEncoderCapabilities.Parse(
                (AvifCodecCbo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "LibAom");

            // ── ② 色度：按能力暴露 ──
            if (AvifChromaCbo is not null)
            {
                AvifChromaCbo.IsEnabled = true;
                var (chromaChanged, chromaTag) = SetItemsVisible(AvifChromaCbo,
                    item => ChromaSupported(kind, item.Tag as string ?? "420"));
                if (chromaChanged && chromaTag.Length > 0)
                    _settings.ChromaAvif = chromaTag;   // 选项已消失 ⇒ 必须同步，否则被兜底成 420/444
            }

            // ── ③ 位深：HDR 下限 10、上限按编码器；SDR 按能力 ──
            if (BdAvifCbo is not null)
            {
                BdAvifCbo.IsEnabled = true;
                var (depthChanged, depthTag) = SetItemsVisible(BdAvifCbo, item =>
                    DepthSupported(kind, int.TryParse(item.Tag as string, out var bd) ? bd : 8, hdr),
                    preferHighest: true);
                if (depthChanged && int.TryParse(depthTag, out var nbd))
                    _settings.BitDepthAvif = nbd;
            }
            UpdateAvif16BitRecipeVisibility();

            // ── ④ 提示：说明当前实际可用的组合 ──
            if (AvifCodecHintTxt is null) return;
            string chromas = string.Join(" / ", new[] { "420", "422", "444" }.Where(c => ChromaSupported(kind, c)));
            string depths = string.Join(" / ", new[] { 8, 10, 12, 16 }
                .Where(d => DepthSupported(kind, d, hdr)).Select(d => $"{d}-bit"));

            // ═══ 2026-09-18 修正：位深"是不是真的"取决于两件事，缺一不可 ═══
            //   ① 源：只有 Float16（HDR / 高级颜色采集）才带 >8-bit 精度；普通 8-bit 截图
            //      升位深不产生信息（交接 §4.3 Case B）。
            //   ② 编码器：只有支持【真 10-bit 输入】的后端（当前 NVENC）能把源精度送进编码器；
            //      其余后端的 10/12-bit 是容器级升位深 —— 文件按所选位深声明，源精度仍 8-bit。
            // 两者都满足才谈得上"真高位深"，提示必须如实区分，否则就是新一轮"看起来生效了"。
            // 2026-10-31：「压缩强度」对当前后端到底有没有落点，判据只在 Core 那一份
            // （QSV 经系统 MFT，整条腿没有档位入口）。无效就禁用并点名，
            // 而不是留一根"划得动、也真的写进了设置，但没人读"的控件 —— 同族既有做法是上面
            // QualitySld 的 noQualityKnob（判据问 Core，不在这里点名格式/后端）。
            bool effortApplies = AvifEncoderCapabilities.EffortApplies(kind);
            if (EffortAvifCbo is not null) EffortAvifCbo.IsEnabled = effortApplies;

            if (hdr)
            {
                // HDR 不再是"恒走 avifenc"：NVENC 已接通 HDR 10-bit 直通（PQ 10-bit 输入 +
                // 容器 colr 声明 PQ，AV1 仅 4:2:0），失败自动回退 avifenc 软件路径；
                // 不支持 HDR 路径的只剩 QSV（NV12 8-bit 输入），已在下拉中隐藏。
                bool nvencHdr = kind is AvifEncoderKind.Nvenc or AvifEncoderKind.Auto;
                AvifCodecHintTxt.Text =
                    $"🔒 HDR 需至少 10-bit；可用位深 {depths}、色度 {chromas}。"
                  + (nvencHdr ? " NVENC 直通仅 4:2:0，失败回退软件编码。" : "");
            }
            else if (kind == AvifEncoderKind.Auto)
            {
                // 自动模式下"会挑中谁"只有运行时才知道 —— 实测过就把解析结果直接告诉用户，
                // 否则用户看到的可用组合只是"所有编码器的并集"，并不知道实际会走哪一条。
                var m = AvifEncoderProbe.Get(kind);
                string pick = m.Measured && m.ResolvedKind is { } r
                    ? $"本机实测：{AvifEncoderCapabilities.Caps(r).DisplayName}"
                    : "按硬件优先挑第一个可用编码器";
                AvifCodecHintTxt.Text =
                    $"自动：{pick}；可用位深 {depths}、色度 {chromas}，不足时自动降级。";
            }
            else
            {
                var caps = AvifEncoderCapabilities.Caps(kind);
                var m = AvifEncoderProbe.Get(kind);
                string truth = (m.Measured ? m.True10BitInput : SupportsTrue10BitInput(kind))
                    ? "真 10-bit 输入，仅 Float16 源保留高位深。"
                    : "高位深只写进容器，源精度不变。";
                // ═══ 实测 vs 声明必须说清 ═══
                // 可用组合来自实测（真编码 + 解析产物 av1C）时是"这台机器上确认过"；
                // 后台还没跑完时来自静态能力表，必须显式告诉用户这是"按能力表"，不是实测。
                string src = m.Measured
                    ? "（实测）"
                    : "（按能力表）";
                AvifCodecHintTxt.Text =
                    // 软件/硬件 与"只有该编码器才有的限制"（UiNote）原来都塞在下拉项文字里，
                    // 2026-09-25 起归到这条灰字行 —— 见 UpdateAvifEncoderLabels 的理由。
                    $"{caps.DisplayName}（{(caps.IsHardware ? "硬件加速" : "软件编码")}）："
                  + (caps.UiNote.Length > 0 ? caps.UiNote + " " : "")
                  + $"可用色度 {chromas}、位深 {depths}。{truth}{src}"
                  // ═══ "不可用"必须给出可行动的原因 ═══
                  // SVT-AV1 尤其典型：本机内嵌 avifenc 未编译 svt 时，它既不可用、
                  // 也无法实测 —— 只写"不可用"用户会以为是自己配置错了。
                  + (AvifEncoderSelector.IsKindAvailable(kind)
                        ? ""
                        : " ⚠ 本机不可用"
                          + (kind == AvifEncoderKind.SvtAv1
                             && NativeAvifEncoder.SvtUnavailableReason is { } why
                                ? $"（{why}）"
                                : "")
                          + "，将自动回退。")
                    // 禁用必须说清为什么被禁用：只灰掉不给理由，用户会以为是自己配错了
                    // （这条与上面 "不可用必须给出可行动的原因" 同一个口径）。
                    + (effortApplies ? "" : LocaleManager.Tr(" ⚠ 该后端没有压缩强度入口（系统 MFT 无此旋钮），上面的下拉已禁用。"));
            }
        }
        finally { _avifOptionsUpdating = false; }
    }

    /// <summary>
    /// 16-bit recipe 行只跟随 AVIF 位深 16 显示；其余位深或增益图档（16 已被隐藏）
    /// 一律收起，避免用户看到"选 12-bit 却有 16-bit 配方"的错位。
    /// </summary>
    private void UpdateAvif16BitRecipeVisibility()
    {
        if (Avif16BitRecipeGrid is null) return;
        bool is16 = (BdAvifCbo?.SelectedItem as ComboBoxItem)?.Tag is string tag
            && int.TryParse(tag, out var depth) && depth >= 16;
        Avif16BitRecipeGrid.Visibility = is16 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 该色度是否被当前编码器支持。
    /// <para>【实测优先】：<see cref="AvifEncoderProbe"/> 真编码过并解析了产物 av1C 时，
    /// 以实测结果为准（静态表只是"文档说它能"，实测才是"它真产出了"）。
    /// 未实测（后台还没跑完 / 后端不可用）时回落静态能力表 ——
    /// ⚠ 回落方向必须是"按静态表放行"，不能当"不支持"，否则会把可用选项误隐藏。</para>
    /// <para>Auto 一律视为支持（具体编码器运行时才定）。</para>
    /// </summary>
    private static bool ChromaSupported(AvifEncoderKind kind, string chroma)
    {
        var m = AvifEncoderProbe.Get(kind);
        if (m.Measured) return m.SupportsChroma(chroma);
        if (kind == AvifEncoderKind.Auto) return true;
        var c = AvifEncoderCapabilities.Caps(kind);
        return chroma switch
        {
            "444" => c.Supports444,
            "422" => c.Supports422,
            "420" => c.Supports420,
            _ => false,
        };
    }

    /// <summary>
    /// ═══ 2026-09-18：实测能力探测是重操作（真编码 + 可能起 avifenc 子进程）═══
    /// 只能在后台跑一次；完成后回 UI 线程刷新下拉与提示。
    /// <c>_capsProbing</c> 保证同 kind 只起飞一次（UpdateQualityPanel 会被频繁调用）。
    /// </summary>
    private void RefreshAvifMeasuredCaps()
    {
        if (FormatCbo.SelectedIndex < 0 || FormatCbo.SelectedIndex >= _formats.Count) return;
        if (_formats[FormatCbo.SelectedIndex] != OutputFormat.AVIF) return;

        var kind = AvifEncoderCapabilities.Parse(
            (AvifCodecCbo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "LibAom");
        if (AvifEncoderProbe.IsMeasured(kind)) return;
        if (!_capsProbing.TryAdd(kind, true)) return;   // 已有在途探测

        _ = Task.Run(() =>
        {
            try { AvifEncoderProbe.EnsureMeasured(kind); }
            finally { _capsProbing.TryRemove(kind, out _); }
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_uiReady) return;
                UpdateAvifEncoderLabels();
                UpdateAvifOptionAvailability();
            });
        });
    }

    /// <summary>
    /// 该位深在当前场景（HDR / SDR）下是否【真的会产出】。实测优先，未实测回落静态能力表。
    /// </summary>
    private bool DepthSupported(AvifEncoderKind kind, int bitDepth, bool hdr)
    {
        var m = AvifEncoderProbe.Get(kind);
        // AVIF 增益图档的底图仍是单码流（tmap 容器不接 12+4 派生项）⇒ 上限 12-bit。
        // 这里必须按当前承载方式收口：否则 16 的选项会留着，管线只能把底图钳回 12（静默降精度）。
        if (bitDepth >= 16 && hdr && string.Equals(_settings.AvifHdrMode, "GainMap", StringComparison.Ordinal))
            return false;
        // 软件 16-bit 走 AVIF 1.2 的 12+4 Sample Transform：主码流仍是 12-bit，
        // 但 avifenc 的容器/解码结果是 16-bit；实测探针只读 av1C 主码流，不能拿
        // 它的 12-bit 上限把 16 隐藏掉。硬件编码器没有这条扩展。
        if (bitDepth is >= 13 and <= 16 && kind is AvifEncoderKind.LibAom or AvifEncoderKind.Avifenc)
            return true;
        bool direct;
        if (hdr)
        {
            // Auto 的实测项通常来自 NVENC（10-bit），不能拿它把 Auto 的 12-bit 隐藏掉：
            // Auto 在请求 12 时由 PickAuto 改投 libaom。否则 HDR + Auto 会被 UI 先钳成
            // 10-bit，用户根本没有机会让高精度源进软件编码器。
            if (kind == AvifEncoderKind.Auto)
                return bitDepth >= AvifEncoderCapabilities.HdrBitDepth
                    && bitDepth <= AvifEncoderCapabilities.SdrMaxBitDepth;

            // HDR：10-bit 是**下限**（PQ 的分层要求），上限按编码器 —— libaom 可选 12-bit，
            // 硬件（NVENC / SVT）到 10。实测过则再要求：该编码器支持 HDR 路径，且上限取实测与表里的较小者。
            int ceil = AvifEncoderCapabilities.HdrBitDepthFor(kind);
            direct = m.Measured
                ? m.HdrPath && bitDepth >= AvifEncoderCapabilities.HdrBitDepth
                    && bitDepth <= Math.Max(AvifEncoderCapabilities.HdrBitDepth, Math.Min(ceil, m.MaxBitDepth))
                : bitDepth >= AvifEncoderCapabilities.HdrBitDepth && bitDepth <= ceil;
        }
        else
        {
            // SDR：Auto 的可用位深取能力表上限（12），不能被 NVENC 实测的 10 挡住；
            // 其余编码器实测值优先；否则按能力表（libaom 12、svt/avifenc/NVENC 10、QSV 8）
            if (kind == AvifEncoderKind.Auto) return bitDepth <= AvifEncoderCapabilities.SdrMaxBitDepth;
            direct = m.Measured
                ? bitDepth <= m.MaxBitDepth
                : bitDepth <= AvifEncoderCapabilities.SdrBitDepthFor(kind);
        }
        if (direct) return true;

        // 显式硬件 + 超出其上限（例如 NVENC + 12）：UI 不隐藏 12，交由管线在编码前
        // ResolveForDepth 换到能覆盖请求位深的软件后端。否则下拉先把 12 改成 10，
        // 用户看到的是“高精度”而快照字段已经是 10，正是本轮要消灭的静默降精度。
        if (bitDepth <= AvifEncoderCapabilities.SdrMaxBitDepth
            && kind is not (AvifEncoderKind.LibAom or AvifEncoderKind.Avifenc))
        {
            var replacement = AvifEncoderCapabilities.ResolveForDepth(
                kind, AvifEncoderSelector.IsKindAvailable, "420", bitDepth);
            return replacement != kind;
        }
        return false;
    }

    /// <summary>
    /// 按谓词隐藏（<see cref="Visibility.Collapsed"/>）/ 显示（Visible）ComboBox 的项。
    /// <para>若当前选中项即将被隐藏 ⇒ <b>先</b>改选到第一个可见项（此时它仍是 Visible，
    /// <c>IsSelected</c> 一定生效），<b>再</b>统一应用可见性 —— 避免"选中项处于折叠态"
    /// 这一 WinUI 未定义行为，也避免 SelectedItem 变 null 后被 SaveSettings 兜底成默认值。</para>
    /// </summary>
    /// <returns>(是否发生改选, 改选后的 Tag)；未改选时返回当前选中项的 Tag。</returns>
    private static (bool Changed, string Tag) SetItemsVisible(ComboBox cbo, Func<ComboBoxItem, bool> isVisible, bool preferHighest = false)
    {
        var visible = new List<bool>(cbo.Items.Count);
        ComboBoxItem? fallback = null;
        foreach (ComboBoxItem item in cbo.Items)
        {
            bool v = isVisible(item);
            visible.Add(v);
            if (v)
            {
                // 默认保持 XAML 声明顺序，取第一个可见项；位深下拉用 preferHighest：
                // 上限 10-bit 的后端遇到 12-bit 选中项时，应落到 10 而不是第一个 8。
                if (preferHighest || fallback is null) fallback = item;
            }
        }

        var cur = cbo.SelectedItem as ComboBoxItem;
        int curIdx = cbo.SelectedIndex;
        bool curWillHide = cur is null || curIdx < 0 || (curIdx < visible.Count && !visible[curIdx]);
        bool changed = false;
        string tag = cur?.Tag as string ?? "";
        if (curWillHide && fallback is not null)
        {
            fallback.IsSelected = true;
            changed = true;
            tag = fallback.Tag as string ?? "";
        }

        for (int i = 0; i < visible.Count; i++)
        {
            var item = (ComboBoxItem)cbo.Items[i];
            item.Visibility = visible[i] ? Visibility.Visible : Visibility.Collapsed;
            item.IsEnabled = true;   // 清掉上一版"置灰"逻辑可能残留的 IsEnabled=false
        }
        return (changed, tag);
    }

    /// <summary>
    /// 增益图开关 —— 2026-09-26 起 GainMap 唯一的入口（它不再是输出格式下拉里的一项）。
    /// <para>⚠ 必须挡程序赋值：<c>UpdateQualityPanelCore</c> 每次刷新都会回写 <c>IsChecked</c>，
    /// 而 WinUI 的 CheckBox 在程序改它时同样抛 Checked/Unchecked。不挡就是 §49 那条缺陷的复现
    /// —— 程序赋值被当成用户意图写进设置（那次是滑块，这次是复选框，同一个机制）。</para>
    /// </summary>
    private void OnGainMapToggled(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _qualityPanelUpdating) return;
        _settings.GainMapEnabled = GainMapEnableChk.IsChecked == true;
        AppServices.Settings.SaveQuiet();
        // HDR 锁定、增益图那两行的可见性、提示文案都随之变化 —— 走同一个面板刷新入口，
        // 不在这里另写一遍可见性判断（那会变成第二处事实源）。
        UpdateQualityPanel();
    }

    private void OnGainMapModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        var tag = (GainMapModeCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Gray";
        GainMapHintTxt.Text = tag == "Gray"
            ? LocaleManager.Tr("灰度增益：只编码亮度差，体积最小，适合文字与图标。")
            : LocaleManager.Tr("RGB 增益：三通道独立编码，色彩更准，适合彩色截图。");
        _settings.GainMapMode = tag;
        AppServices.Settings.SaveQuiet();
    }

    // OnGainMapMetadataChanged 已删（2026-11-03 二次收口：JPEG 恒写 ISO 21496-1，不做用户抉择）

    /// <summary>AVIF 的 HDR 承载方式切换（2026-11-03）。提示文案复用类级的 AvifHdrModeHintFor，两处入口一份映射。</summary>
    private void OnAvifHdrModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        var tag = (AvifHdrModeCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Pq";
        AvifHdrModeHintTxt.Text = AvifHdrModeHintFor(tag);
        _settings.AvifHdrMode = tag;
        // 增益图底图是单码流，最高 12-bit；从 PQ 的 16 切过来时把位深落到 12，
        // 不能让控件保留一个已被隐藏的 16（显示与管线不一致就是静默降精度）。
        if (tag == "GainMap" && _settings.BitDepthAvif > 12 && BdAvifCbo is not null)
        {
            _settings.BitDepthAvif = 12;
            foreach (ComboBoxItem item in BdAvifCbo.Items)
                if (item.Tag as string == "12") { item.IsSelected = true; break; }
        }
        UpdateAvif16BitRecipeVisibility();
        AppServices.Settings.SaveQuiet();
        // 承载方式换了 ⇒ "这一格式能不能 HDR、以什么形状 HDR" 的答案变了，色彩卡片必须跟着说真话
        RefreshColorMappingUi();
    }

    /// <summary>
    /// ffmpeg 路径格失焦即时落盘（2026-11-04 接线审查 C-1）。
    /// <para>本程序按"开机自启 + 最小化到托盘"常驻数天，而全量 <c>SaveSettings()</c> 只在托盘
    /// 【退出】那条路径上跑 ⇒ 只靠退出保存的格子在崩溃/注销/直接关机时静默丢失，界面却显示已改
    /// （与 <c>OnOcrLangChanged</c> 注释记的是同一件事）。本轮新增这一格时漏了实时回写，补上。</para>
    /// <para>⚠ 复用 <c>_ffmpegPathEchoed</c> 闩：回显没成功（<c>ApplySettingsToUI</c> 前半段抛异常）
    /// 时这一格是空的，而空串在本格是【合法值】（=自动解析），不判闩就会把 settings.json 里手改的
    /// 路径静默清掉 —— 与 SaveSettings 里那条守卫同一个理由。</para>
    /// </summary>
    private void OnFfmpegPathLostFocus(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || !_ffmpegPathEchoed) return;
        _settings.FfmpegPath = NormalizeFfmpegPathInput(FfmpegPathTxt.Text);
        AppServices.Settings.SaveQuiet();
    }

    /// <summary>
    /// ffmpeg 路径输入的规整（去首尾空白 / 包裹引号 / 尾分号）。
    /// <para>抽成一份是因为它现在有两个写点（失焦即时落盘 + 全量 SaveSettings）——
    /// 两处各写一遍规整，改一处漏一处就会让"退出保存"和"失焦保存"落进不同的值。</para>
    /// </summary>
    internal static string NormalizeFfmpegPathInput(string? raw) =>
        (raw ?? "").Trim().Trim('"').Trim('\'').Trim().TrimEnd(';').Trim();

    /// <summary>
    /// 免费公共翻译端点开关即时落盘（2026-11-04 接线审查 C-1）：手法同 <c>OnArchiveChanged</c>，
    /// <c>!_uiReady</c> 挡住 <c>ApplySettingsToUI</c> 回显期的程序赋值。这一格是普通 bool、
    /// 不涉密钥删除语义 ⇒ 幂等 <c>SaveQuiet</c> 安全。（它此前只有全量保存的写点，
    /// 而"关窗口 = 最小化到托盘"根本不跑全量保存。）
    /// </summary>
    private void OnFreeEndpointsChanged(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.AllowUnofficialTranslateEndpoints = FreeEndpointsChk.IsChecked == true;
        AppServices.Settings.SaveQuiet();
    }

    private void OnArchiveChanged(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        ArchiveModePanel.Visibility = ArchiveChk.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _settings.ArchiveEnabled = ArchiveChk.IsChecked == true;
        AppServices.Settings.SaveQuiet();
    }

    private void OnRecordQualityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.RecordQuality = Math.Round(RecordQualitySld.Value, 1);
        ScheduleSettingsSave();
    }

    // ── 动图录制三件套（2026-11-02 D 流第 4 步）：读 Tag 不读显示文字 ——
    //    Localization.SetComboItemText 只改 Content，Tag 才是持久化契约。──
    private void OnAnimFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.AnimFormat = (AnimFormatCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "WebP";
        AppServices.Settings.SaveQuiet();
    }

    private void OnRecordFpsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.RecordFps = int.TryParse((RecordFpsCbo.SelectedItem as ComboBoxItem)?.Tag as string, out var fps) ? fps : 15;
        AppServices.Settings.SaveQuiet();
    }

    private void OnMaxDurationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.MaxDurationSeconds = int.TryParse((MaxDurationCbo.SelectedItem as ComboBoxItem)?.Tag as string, out var sec) ? sec : 30;
        AppServices.Settings.SaveQuiet();
    }

    private void OnTargetLangChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.TargetLanguage = (TargetLangCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "zh-CN";
        AppServices.Settings.SaveQuiet();
    }

    private void OnQualityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // _qualityPanelUpdating：程序性赋值（启动 / 切格式 / 切 HDR / 切编码器）不是用户意图，
        // 不回写设置 —— 否则 UpdateQualityPanel 前半段的钳制结果会被后半段当成用户输入读回去。
        if (!_uiReady || _qualityPanelUpdating || FormatCbo.SelectedIndex < 0) return;
        var format = _formats[FormatCbo.SelectedIndex];
        var encoder = EncoderFactory.Create(format);
        double val = Math.Round(QualitySld.Value, 1);
        QualityLbl.Text = val.ToString("F1");
        QualityTxt.Text = val.ToString("F1");
        SetQualityDescription(encoder, val);
        // 保存到当前格式的独立质量字段（切换格式不互相覆盖）
        _settings.SetQuality(CurrentFormat(), val);
        ScheduleSettingsSave();
    }

    /// <summary>
    /// 质量文案的<b>措辞与数值格式化在 App 这一层</b>。Core 只回答"是哪一种刻度 / 是哪一类读数"
    /// （<see cref="QualityScale"/> 与 <see cref="QualityDesc"/>），不再吐中文成品串。
    /// <para>为什么要有这一处：本地化表（<see cref="LocaleManager.ZhToEn"/>）只存在于 App，
    /// 而过去 Core 直接把 "质量 (50-100; 85+ 视觉无损)"、<c>距离: {q:F1}</c> 这类用户可见文案
    /// 拼好再交给界面 ⇒ App 只能往回翻，带数值的那两条连整串匹配都做不到、只能按片段换。
    /// 反向哨兵 <c>Test_QualityTexts_CoreStringsAreAllCovered</c> 现在扫的是
    /// Core 那两个方法的函数体：再出现中文字面量就红并点名。</para>
    /// <para>中文模式与改造前<b>逐字相同</b>：数值仍用 CurrentCulture 格式化、精度仍是 F1/F0、
    /// <c>(int)</c> 截断位置也没变。刻意没顺手换成 InvariantCulture——那会改动中文模式的输出，
    /// 是另一件事，不混在这次里做。</para>
    /// </summary>
    private static readonly IReadOnlyDictionary<QualityScale, string> ScaleLabels =
        new Dictionary<QualityScale, string>
    {
        [QualityScale.LosslessFixed100] = "无损 (固定 100%)",
        [QualityScale.LosslessFixed] = "无损 (固定)",
        [QualityScale.QualityPercent] = "质量 (50-100; 85+ 视觉无损)",
        [QualityScale.Crf] = "CRF (0=无损, 63=最低; 15 ≈ 视觉无损)",
        [QualityScale.ButteraugliRange] = "butteraugli 距离 (0.5-3.0)",
        [QualityScale.ButteraugliDistanceRange] = "butteraugli 距离 (越小越清晰; 1.0 = 视觉无损)",
    };

    /// <summary>
    /// Core 的 FormatColorFacts.Declaration 产出的、<b>App 会往回翻</b>的声明通道文案。
    /// 逐字抄自 <c>FormatEncoders</c> 同目录下的 <c>FormatColorFacts.cs</c>；译文在
    /// <see cref="LocaleManager.ZhToEn"/>。两边一一对由
    /// <c>Test_QualityTexts_CoreStringsAreAllCovered</c> 的第三段钉住：Core 新增一句中文
    /// 而这里没跟，判据就红并点名。带 <c>{0}</c> 的是模板 —— 先翻模板再代值。
    /// </summary>
    private static readonly string[] CoreColorFactsTexts =
    {
        "PNG：cICP {0}（原色/传输/矩阵），matrix 恒 0(identity) —— PNG 存 RGB 采样，没有 YUV 往返可声明。",
        "HDR 一律不嵌 ICC。",
        "{0} 目标只写 cICP，不再另嵌 iCCP（代码点已把声明说全）。",
        "{0} 目标不嵌 ICC（cICP 已足够）。",
        "AVIF：colr(nclx) {0}，matrix 随三原色取 {1} —— 它是 YUV 码流，",
        "不能像 PNG 那样写 identity（写 0 时部分解码器自行套错矩阵）。",
        "HDR 不嵌 ICC。",
        "{0} 只写 colr(nclx)，不再嵌 ICC（代码点已把声明说全）。",
        "{0} 不嵌 ICC。",
        "JPEG XL：color fields 与 ICC 二选一（同时给时 cjxl 只走 ICC、fields 被丢弃；",
        "ICC 能归约成字段就只写字段，归约不了就整份内嵌）。没有 matrix 这一维，",
        "且有损产物把像素量化进 XYB —— 声明写的是原图色域，不是码流里的通道值。",
        "HDR 走 Rec.2020 原色 + PQ（cjxl 的枚举名 Rec2100PQ，另带 intensity_target）。",
        "{0} 走 color fields 枚举，不再交 ICC（可枚举 ⇒ 代码点已把声明说全）。",
        "{0} 走 color fields，不嵌 ICC。",
        "JPEG：只有 ICC 一条声明通道，没有代码点 —— ",
        "{0} 原色嵌 APP2/ICC（实测产物里 ICC_PROFILE 与 acsp 都在）。",
        "{0} 目标【什么都不写】，靠 JFIF 默认。",
        "本格式的默认目标就是 Rec.709：跟随显示器也好、默认档也好，都不会自动升到 Rec.2020 —— ",
        "只有用户把目标【显式】选成 Rec.2020 时才会写出 Rec.2020 原色。",
        "容器无 HDR 通道 ⇒ 开关会落空成 8-bit SDR；这与【能否声明 Rec.2020 原色】是两件事。",
        "WebP：同样只有 ICC 一条通道 —— ",
        "{0} 原色经中转 PNG 的 iCCP 带过去，并给 cwebp 传 -metadata icc（实测产物 ICCP 块在）。",
        "{0} 目标【什么都不写】（实测对照组无 ICCP）。",
        "本格式的默认目标同样是 Rec.709：跟随显示器或默认档都只给 Rec.709，",
        "要 Rec.2020 得由用户【显式】指定 —— 与 JPEG 同一条规则，两族格式不再各自为政。",
        "无 HDR 通道 ⇒ HDR 开关落空成 8-bit SDR，但原色声明照常；缺 cwebp.exe 时整份产物会换成 PNG。",
        "TIFF：没有代码点通道 ⇒ 只靠 ICC，连 Rec.709 也老实嵌一份（不像 JPEG/WebP 能省）。",
        "HDR 用带 PQ TRC 的 ICC 声明。",
        "SDR 用标准色域 ICC。",
        "JPEG（附带增益图）：底图【恒为 SDR】—— 目标是 {0} ⇒ 底图、增益比、",
        "声明三件同一套原色；换目标就是换原色，不会把底图变成 HDR（HDR 由增益图段承载，",
        "恒写 ISO 21496-1 最新标准；容器不写 PQ ⇒ 与「目标不是 HDR 档」不冲突）。",
        "底图 ICC 跟目标走：Rec.2020 目标嵌一份 ICC（JPEG 无代码点通道），",
        "Rec.709 目标什么都不写（JFIF 隐含默认已足够）。",
        // 2026-11-03：AVIF 增益图档的声明文案（FormatColorFacts 的 AVIF 分支新增一条）
        "HDR 走增益图档：底图是 SDR（声明同普通 SDR 产物），动态范围在 tmap/ISO 21496-1 增益图里（容器不写 PQ）。",
        "无码点",
        "未知格式：给不出声明通道。",
    };

    /// <summary>滑块上方那一行的质量轴标签。</summary>
    private static string ScaleText(QualityScale scale)
        => ScaleLabels.TryGetValue(scale, out var zh) ? LocaleManager.Tr(zh) : scale.ToString();

    /// <summary>质量描述那一行的短句。Kind 落到没模板的成员时返回枚举名：界面会露出一个怪词，
    /// 但那条判据先一步红，不留"看着像英文"的静默回落。</summary>
    private static string QualityText(QualityDesc d) => d.Kind switch
    {
        QualityDescKind.Lossless => LocaleManager.Tr("无损"),
        QualityDescKind.NearLossless => LocaleManager.Tr("近无损"),
        QualityDescKind.Distance => LocaleManager.Tr("距离: ") + d.Value.ToString("F1"),
        QualityDescKind.DistanceWithNote => LocaleManager.Tr("距离: ") + d.Value.ToString("F1")
            + LocaleManager.Tr(" (越小越清晰)"),
        QualityDescKind.Crf => "CRF: " + ((int)d.Value).ToString(),
        QualityDescKind.Percent => ((int)d.Value).ToString() + "%",
        QualityDescKind.PlainNumber => d.Value.ToString("F0"),
        _ => d.Kind.ToString(),
    };

    /// <summary>
    /// AVIF「编码器」下拉的项文字来自 <c>AvifEncoderCapabilities.Caps(kind).DisplayName</c>，
    /// 那是 Core 能力表里的<b>中文成品串</b>（<c>Intel QSV / 系统 MFT</c>、
    /// <c>avifenc（软件 · 由 avifenc 自选编码器）</c>），而 <c>UpdateAvifEncoderLabels</c>
    /// 还会往名字后面拼一个中文状态后缀「（本机不可用）」。
    /// 这份清单就是"App 会翻哪些后端名/后缀"，由
    /// <c>Test_QualityTexts_CoreStringsAreAllCovered</c> 的第二段枚举钉住。
    /// </summary>
    private static readonly string[] CoreAvifBackendTexts =
    {
        "avifenc（软件 · 由 avifenc 自选编码器）",
        "Intel QSV / 系统 MFT",
        "（本机不可用）",
    };

    /// <summary>
    /// Core 产出的中文成品串 → 当前语言。两条通道：整串精确匹配，或按 <paramref name="known"/>
    /// 里的已知片段换（Core 用 $"" 拼出来的那种带数值的，整串永远匹配不上）。
    /// <para>换完还剩中文 ⇒ 出现了清单没覆盖的新文案，宁可退回整句中文也不给半中半英；
    /// 漏了哪一条由 <c>Test_QualityTexts_CoreStringsAreAllCovered</c> 报，不靠这里兜。</para>
    /// </summary>
    private static string CoreText(string fromCore, string[] known)
    {
        if (string.IsNullOrEmpty(fromCore) || LocaleManager.CurrentLanguage != AppLanguage.English)
            return fromCore;
        var exact = LocaleManager.Tr(fromCore);
        if (!string.Equals(exact, fromCore, StringComparison.Ordinal)) return exact;
        var s = fromCore;
        foreach (var frag in known)
            if (s.Contains(frag, StringComparison.Ordinal))
                s = s.Replace(frag, LocaleManager.Tr(frag), StringComparison.Ordinal);
        return s.Any(c => c >= 0x4E00 && c <= 0x9FFF) ? fromCore : s;
    }

    /// <summary>质量描述行的<b>唯一</b>写入点。</summary>
    /// <remarks>
    /// 为什么要有这一个函数：以前 <c>UpdateQualityPanel</c> 与 <c>OnQualityChanged</c> 各写一次，
    /// 而后者只会写 <c>GetQualityDescription</c> ⇒ 无损格式那句"无损 (固定 100%)"随时可能被
    /// 一次滑块赋值冲成一个孤零零的"100"。当时它没出事纯靠调用顺序（面板先收起、640 行最后写），
    /// 而"靠顺序才正确"正是本仓库反复踩过的那类隐性耦合。现在两处都问这同一个函数，
    /// 且它对同一输入给同一输出 ⇒ 谁后写都一样。
    /// 无损格式（区间退化成一点，见 <c>ImageEncoder.QualityIsFixed</c>）整行已收起，
    /// 描述行必须说清"这格式根本没有质量参数"，而不是显示一个动不了的数值。
    /// </remarks>
    private void SetQualityDescription(ImageEncoder encoder, double quality)
        => QualityDescTxt.Text = encoder.QualityIsFixed
            ? ScaleText(encoder.GetQualityRange().Scale)
            : QualityText(encoder.GetQualityDescription((float)quality));

    private void OnQualityTextChanged(object sender, TextChangedEventArgs e)
    {
        if (double.TryParse(QualityTxt.Text, out double v))
        {
            v = Math.Clamp(v, QualitySld.Minimum, QualitySld.Maximum);
            QualitySld.Value = v;
            QualityLbl.Text = v.ToString("F1");
        }
    }

    private void OnQualityTextLostFocus(object sender, RoutedEventArgs e)
    {
        if (double.TryParse(QualityTxt.Text, out double v))
        {
            v = Math.Clamp(Math.Round(v, 1), QualitySld.Minimum, QualitySld.Maximum);
            QualityTxt.Text = v.ToString("F1");
            QualitySld.Value = v;
            QualityLbl.Text = v.ToString("F1");
            _settings.SetQuality(CurrentFormat(), v);
            AppServices.Settings.SaveQuiet();
        }
        else QualityTxt.Text = QualitySld.Value.ToString("F1");
    }

    // ── HDR + ACM + ICC ──

    /// <summary>程序性置位 HDR 开关：必须挡住 Toggled 回写。
    /// <para><c>ToggleSwitch.Toggled</c> 在<b>程序赋值</b>时也会触发（与 GainMap 复选框那条注释同源）。
    /// 增益图的"HDR 锁开"和启动/换屏时的状态回填都是 <b>UI 约束</b>、不是用户意图：
    /// 不挡的话，开一次增益图就把 <c>HdrEnabled</c> 写成 true 并落盘，关掉增益图后它还是 true ——
    /// 用户的"不做 HDR"选择被静默永久改掉（2026-08-16 P2-7 的同一个坑）。
    /// 回写处（<see cref="OnHdrToggled"/>）另外还要判 <c>_qualityPanelUpdating</c>：
    /// UpdateQualityPanel 整段都会置位它，锁开与回填都发生在里面。</para></summary>
    private void SetHdrSwitchSilently(bool on)
    {
        _hdrSwitchUpdating = true;
        try { HdrSwitch.IsOn = on; } finally { _hdrSwitchUpdating = false; }
    }

    private void OnHdrToggled(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _qualityPanelUpdating || _hdrSwitchUpdating) return;
        // 用户亲手拨过 ⇒ 记成显式选择，之后不再被"HDR 屏默认开"那条规则翻回来。
        _settings.HdrUserToggled = true;
        _settings.HdrEnabled = HdrSwitch.IsOn;

        // 色彩页的卡片由 UpdateQualityPanel 内部统一刷新（它要先看 HDR 被格式联动改成什么状态）
        // HDR 开关影响格式 HDR 联动提示 (GainMap 色域说明) — 刷新当前格式面板
        UpdateQualityPanel();
        // ═══ 2026-09-17：HDR 开关直接决定 AVIF 走哪条编码路径 ═══
        // HDR 分支不用「编码器 / 位深 / 色度」三项设置，必须同步刷新其可用性。
        // UpdateQualityPanel 内部在 isAvif 分支也会调用，此处重复调用是幂等的纯 UI 刷新，
        // 保留显式调用以免将来 UpdateQualityPanel 重构后丢失联动。
        UpdateAvifOptionAvailability();
        AppServices.Settings.SaveQuiet();
    }

    private void OnColorSpaceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        var tag = GetSelectedColorSpaceTag();
        bool isSRgb = tag is "System" or "sRGB";

        // ⚠ 这里只说"ACM 状态 + 要不要搬色"，【不再复述 ICC 嵌不嵌】：
        //   sRGB 这个目标在几个格式里根本不留声明（JPEG LI/WebP 什么都不写），TIFF 却连 sRGB
        //   也老实嵌一份 ICC。"声明通道"这类逐格式不同的事实在 Core 的 FormatColorFacts 里只有一份，
        //   由下方「色域映射」卡片按当前格式印出来。原先这行写死"不嵌入 ICC"，
        //   于是同一页两张卡对同一枚文件给出两种说法。
        if (_settings.AcmeDetected)
        {
            IccHintTxt.Text = isSRgb
                ? "ACM 已启用 —— 目标 Rec.709：像素与声明同为 Rec.709 原色（它是通用默认色域）。"
                : $"ACM 已启用 —— 把像素从显示器色域映射到 {ColorProfileProvider.GetColorSpaceDisplayName(tag)}。";
        }
        else
        {
            IccHintTxt.Text = isSRgb
                ? "目标 Rec.709（通用默认色域）"
                : $"目标 {ColorProfileProvider.GetColorSpaceDisplayName(tag)}：像素搬进去，声明与像素同一套原色。";
        }
        // 色彩页的卡片同样由 UpdateQualityPanel 统一刷新（见其内部的唯一调用点）
        // 色域变化影响 GainMap 色域说明提示
        UpdateQualityPanel();
        _settings.ColorSpaceIndex = ColorCbo.SelectedIndex;
        AppServices.Settings.SaveQuiet();
    }

    private void OnOverlayColorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        // 这个字段有【两个写者】：这里，和 MainWindow.Settings.cs 的整表保存。10-01 那次只改了
        // 后者，这一处仍留着 ?? 兜底 ⇒ 盘上至今是那个不在 7 个选项里的脏值（下拉靠补项才显示出来）。
        // 同一个处方重下一遍：没有选中项就保留盘上原值，不许把写死的颜色再生产一次。
        if (OverlayColorCbo.SelectedItem is ComboBoxItem overlayColorItem)
            _settings.OverlayColor = (string)overlayColorItem.Tag;
        SaveSettingsQuiet();
    }

    private void OnBorderColorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.BorderColor = (BorderColorCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "#FF4488FF";
        SaveSettingsQuiet();
    }

    // 注: 色彩页的渲染（RefreshColorMappingUi / GetSelectedColorSpaceTag）在 MainWindow.ColorManagement.cs

    // ── 编码辅助（仅在最终保存/复制时触发）──

    private Task EncodeAndSaveAsync(byte[] bgra, int w, int h) => EncodeAndSaveAsync(bgra, w, h, null);
    /// <param name="forceFormat">非 null = 不看当前格式下拉框，按指定格式落盘（贴图窗的「保存为 PNG / AVIF」走这条）。
    /// 其余设置（质量/色域/HDR）仍取 UI 快照 —— 贴图只是"另存一份"，不该悄悄换掉用户的编码参数。</param>
    private async Task EncodeAndSaveAsync(byte[] bgra, int w, int h, OutputFormat? forceFormat,
        ColorDecision? regionDecision = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // ═══ 2026-08-16 P2-6 修复: 等待旧操作完成 (替代 Cancel+Delay) ═══
        // 新 CTS: 取消旧令牌 (不再共用 token 互相干扰), 等待旧编码任务自然结束。
        _captureCts?.Cancel();
        if (_captureTask is not null)
        {
            try { await _captureTask; } catch { /* 旧操作失败不影响新操作 */ }
        }
        _captureCts?.Dispose();
        _captureCts = new CancellationTokenSource();
        var ct = _captureCts.Token;
        // ⚠ 本方法运行在 UI 线程：在切入后台编码前采集 UI 状态快照，
        // 后台线程不得访问 WinUI 控件（详见 EncodingUiState 注释）。
        var ui = CaptureEncodingUiState();
        if (forceFormat is { } forced) ui = ui with { Format = forced };
        LogService.Info("MainWindow", $"开始截图流程: {w}x{h} 格式={ui.Format}"
            + (_settings.GainMapEnabled ? "（JPEG + 增益图）" : ""));
        // 记录本次编码任务供后续等待 (自包含, 不引用外层闭包并发的字段)
        var task = ExecuteEncodeSaveAsync(bgra, w, h, sw, ct, ui, regionDecision);
        _captureTask = task;

        // ═══ 2026-08-25 P1 优化: 慢编码进度提示 ═══
        // JPEG XL/libaom AVIF 等 CPU 编码器 4K 可达 0.5-2s, 无反馈会让用户不确定是否成功。
        // 500ms 未完成 → 状态栏显示"编码中"; 编码完成后由 Toast/成功状态覆盖。
        // ⚠ 格式名必须在【UI 线程】上取好再交给 Timer：SetStatus 自己会 DispatcherQueue.TryEnqueue，
        //   但插值表达式是在回调里求值的 —— 原先在后台线程读 FormatCbo.SelectedIndex（XAML 控件），
        //   属于跨线程访问，慢编码（JXL/libaom 4K ≥500ms，正是这个提示要出现的场景）时才走到这条路。
        string fmtLabel = LocaleManager.GetFormatLabel(
            forceFormat ?? _formats[Math.Clamp(FormatCbo.SelectedIndex, 0, _formats.Count - 1)]);
        var progressTimer = new System.Threading.Timer(_ =>
        {
            SetStatus($"⏳ 正在编码 {fmtLabel} ...");
        }, null, 500, Timeout.Infinite);

        try
        {
            await task;
        }
        finally
        {
            progressTimer.Dispose();
        }
    }

    /// <summary>实际编码执行体 (P2-6 拆分, 便于 _captureTask 跟踪)。</summary>
    private async Task ExecuteEncodeSaveAsync(byte[] bgra, int w, int h,
        System.Diagnostics.Stopwatch sw, CancellationToken ct, EncodingUiState ui,
        ColorDecision? regionDecision = null)
    {
        try
        {
            if (bgra is null || bgra.Length != w * h * 4)
            {
                LogService.Error("MainWindow", $"像素数据无效: bgra={(bgra is null ? "null" : bgra.Length.ToString())} w={w} h={h}");
                SetStatus("❌ 像素数据无效");
                return;
            }

            // ⚠ 本方法运行在后台线程 —— 全部取值来自 UI 快照，不得访问 WinUI 控件
            var format = ui.Format;
            var hdrOutput = ui.HdrEnabled;
            var colorSpaceTag = ui.ColorSpaceTag;
            LogService.Info("MainWindow", $"编码设置: 格式={format} HDR={hdrOutput} 色域={colorSpaceTag}");
            // ═══ 2026-09-19 D-2：本入口的源是 byte[] BGRA8 ⇒ HDR 直通在事实上不可能 ═══
            // EncodeAndSaveAsync 恒走 SDR 路径并把容器位深钳到 8（CPS:429/442）。原先把 UI 的 hdrOutput
            // 当编码场景传进去，于是 AVIF 白跑一遍 HDR 协商（位深被钉 10、QSV 被改写 avifenc 并弹
            // "硬件不支持 HDR"提示），随后又被钳回 8 —— 提示与日志都在描述一次并未发生的 HDR 编码。
            // ═══ 2026-11-02（多屏同源 P0-3）：选区保存/贴图由调用方按【选区覆盖的屏】给决定 ═══
            // 本入口像素没有来源信息的场景只剩粘贴/剪贴板另存 —— 那时才退回光标屏。
            // （注释原句"全窗口只此一处"由此才真正成立。）
            var decision = regionDecision ?? DecisionForCursorScreen(ui, hdrOutput: false);
            var settings = BuildEncodingSettings(format, hdrOutput: false, null, ui, decision);

            // 委托给 CapturePipelineService 执行色域映射 + 编码
            LogService.Info("MainWindow", $"委托 CapturePipelineService 执行编码... {decision.Describe()}");
            var path = await AppServices.Pipeline.EncodeAndSaveAsync(
                bgra, w, h, settings, decision, ct);

            sw.Stop();
            LogService.Info("MainWindow", $"截图保存完成: {Path.GetFileName(path)} ({sw.ElapsedMilliseconds}ms)");

            DispatcherQueue.TryEnqueue(async () =>
            {
                await CopyFileToClipboardAsync(path);
                // 2026-11-02（多屏跟随 P1-6）：气泡落在决定屏（选区覆盖主屏/粘贴=光标屏）
                ShowSaveToast(path, sw.ElapsedMilliseconds, "capture", decision.Source);
            });
        }
        catch (OperationCanceledException)
        {
            LogService.Warn("MainWindow", "截图操作已取消");
            DispatcherQueue.TryEnqueue(() => StatusTxt.Text = "⚠ 操作已取消");
        }
        catch (Exception ex)
        {
            LogService.Error("MainWindow", $"截图保存失败: {ex.Message}", ex);
            DispatcherQueue.TryEnqueue(() => StatusTxt.Text = $"❌ 保存失败: {ex.Message}");
            ToastService.ShowCaptureFailed(ex.Message);
        }
    }

    // ═══════════════════════════════════════════════════════════════
    //  无感截图
    // ═══════════════════════════════════════════════════════════════

    /// <summary>无感截图：按下热键后自动截取当前显示器 → 编码保存 → 复制到剪贴板 → 右下角提示。</summary>
    private async void SilentCapture()
    {
        // 后台编码队列有界：慢格式未完成时连按热键，不能无限复制 4K 私有帧。
        // 在捕获前检查，超限就不创建 CaptureResult，避免先分配 126MB 再发现队列满。
        if (PendingEncodeCount() >= MaxPendingEncodeTasks)
        {
            LogService.Warn("SilentCapture",
                $"待编码任务已达上限 {MaxPendingEncodeTasks}，拒绝本次无感截图（避免继续堆 4K 私有帧）");
            ToastService.ShowCaptureFailed("已有多个截图正在编码，请稍后再试");
            return;
        }
        // ═══ 2026-08-25 发布版修复: 后台持续编码模型 ═══
        // 旧: 防重入拦截 + await 旧任务 → 24s JXL 编码阻塞新截图
        // 新: 捕获阶段防重入 (快, <1s), 编码阶段后台跟踪, 不阻塞新截图。
        // 捕获阶段: WGC 捕获 + 像素提取, 完成后立刻释放锁。
        // 编码阶段: 作为后台任务跟踪 (TrackPendingTask), 退出时等待全部完成。
        if (Interlocked.CompareExchange(ref _isCapturing, 1, 0) != 0)
        {
            // 仍有可能被 StartSelectionCapture 的覆盖层交互阶段阻塞 (<1s 捕获 + 覆盖层)
            // 但不再被 24s 编码阻塞
            LogService.Warn("SilentCapture", "捕获阶段忙，请稍后再试");
            ToastService.ShowCaptureFailed("截图捕获中，请稍后再试");
            return;
        }
        // 这一拍的关联 ID。编码阶段是被"后台跟踪的任务"接走的，而那个任务在本作用域里被启动 ⇒
        // ExecutionContext 会把 ID 一起带进去（AsyncLocal 随执行上下文流动），后台任务里不该再开新 ID。
        using var silentOp = CoreLog.BeginOp();
        _captureOpId = silentOp.Id;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        LogService.Info("SilentCapture", "无感截图启动");

        try
        {
            if (_wgcService is null)
            {
                LogService.Error("SilentCapture", "WGC 捕获服务未初始化");
                // 热键按下去必须有回响：原先只写日志 ⇒ 用户以为"截图了但没找到文件"。
                // 文案与另两根入口（选区/整屏）用的是同一句，不新开一条界面中文。
                SetStatus("❌ 捕获服务未初始化");
                ToastService.ShowCaptureFailed("捕获服务未初始化");
                return;
            }

            // 每次用户截图前刷新一次 Borderless 许可：状态为 Prompt 时系统弹一次，
            // 已允许/拒绝后系统直接返回；不改变下面 WGC 捕获路径。
            await _wgcService.RefreshBorderlessAccessAsync();

            // ⚠ 无感截图由 UI 线程启动：在此采集 UI 状态快照，供后台编码线程使用。
            // 后台线程访问 WinUI 控件会抛异常并被静默吞掉（详见 EncodingUiState 注释）。
            var ui = CaptureEncodingUiState();
            var format = ui.Format;
            var hdrOutput = ui.HdrEnabled;
            // 这里不再打印"Float16 广色域"开关：§4.3 之后源精度只由显示器能力判定（PreferHdr 恒 true，
            // 服务侧 CanDeliverExtendedRange 决定给不给得出 >8-bit）。旧的那个开关只剩这行日志在消费，
            // 打出来反而让人以为"False ⇒ 不会走高精度链"（实测本机就打印了 False 却拿到 Float16 帧）。
            // 真实源精度由紧随其后的"HDR/SDR 帧捕获成功"那行报，那才是事实。
            LogService.Info("SilentCapture", $"捕获配置: 格式={format} HDR输出={hdrOutput} 源精度=按显示器能力判定");

            // ═══ 2026-12-05 W2/W3：静默拍只取真正会消费的 GPU 快照与 SDR 整帧 ═══
            // GpuTexture 的唯一消费者是 AVIF 的 8-bit SDR 出口（NVENC 直通）；HDR AVIF 走
            // CPU PQ，JPEG/JXL/PNG/WebP/TIFF 都不读它。每张非 AVIF 截图原先白付一次
            // 4K BGRA8 分配 + CopyResource（约 33MB 显存）。
            // SDR 整帧同理：HDR 成功后没人读，失败时才需要兜底 ⇒ 交给捕获侧延后回读。
            // 2026-12-06：AVIF SDR 也改成惰性 —— HDR 成帧会走 Float16→SDR CPU 出口，
            // 需要色域矩阵时管线也会弃用纹理；只有 SDR 源且不需要搬色才真的回读。
            bool mayNeedGpuTexture = format == OutputFormat.AVIF && !hdrOutput;
            bool wantGpuTexture = false;
            LogService.Info("SilentCapture",
                $"GPU 快照={(mayNeedGpuTexture ? "惰性（仅 AVIF SDR 且无需搬色时回读）" : "不取")}；SDR 整帧=延后到 HDR 未成帧时回读");
            var captureResult = await _wgcService.CaptureMonitorAsync(new WgcCaptureConfig
            {
                // ═══ 2026-09-19（用户修正 §4.3 双路径策略）：源精度只由显示器能力决定 ═══
                // 旧写法是 `PreferHdr = hdrOutput || useFloat16Wide` —— 用"这次想输出 HDR/广色域吗"
                // 去决定"用什么精度的源"，于是 10-bit/ACM 显示器上只要用户没开 HDR 输出，
                // 抓取就直接落到 8-bit BGRA，后续任何色域矩阵/色调映射都只能在 8-bit 数据上做。
                // 现在恒请求高精度：给得出就用 Float16 scRGB，给不出由 WgcCaptureService 的
                // 能力判定（CanDeliverExtendedRange）跳过并负缓存 ⇒ 不会白付一次首帧超时。
                // 输出位深是【另一件事】，由用户的位深下拉决定（见 ExecuteSilentEncodeAsync）。
                PreferHdr = true,
                FrameTimeoutMs = 3000,
                // ═══ 2026-11-11 性能审计 P1：帧像素必须私有 ═══
                // 本方法把 captureResult 交给后台编码任务后立刻释放捕获锁（2026-08-25 模型），
                // 而慢格式（JXL 24s）编码期间复用缓冲会被下一次捕获原地覆写 ⇒ 撕裂图被编码保存。
                // 置位后帧像素走"每次新分配"，编码任务持有私有数组（该路径低频，分配代价可接受）。
                WantPrivateFrame = true,
                WantGpuTexture = wantGpuTexture,
                LazyGpuTexture = mayNeedGpuTexture,
                WantSdrPixels = false
            });

            // ═══ P0: 捕获降级给用户明确提示 ═══
            if (!string.IsNullOrEmpty(captureResult.DegradationWarning))
            {
                LogService.Warn("SilentCapture", captureResult.DegradationWarning);
                ToastService.ShowCaptureDegraded(captureResult.DegradationWarning);
            }

            // ═══ 2026-08-25 发布版修复: 编码改为后台任务, 不阻塞新截图 ═══
            // 捕获完成后立即释放 _isCapturing 锁, 编码在后台持续完成。
            // 编码任务加入 _pendingEncodeTasks 供退出时等待。
            var captureResultRef = captureResult; // 捕获引用供闭包使用
            var encodeTask = Task.Run(async () =>
            {
                await Task.Yield();
                await ExecuteSilentEncodeAsync(captureResultRef, sw, hdrOutput, format, ui);
            });
            TrackPendingTask(encodeTask);
        }
        catch (OperationCanceledException)
        {
            LogService.Warn("SilentCapture", "无感截图已取消");
        }
        catch (Exception ex)
        {
            LogService.Error("SilentCapture", $"无感截图失败: {ex.Message}", ex);
            SetStatus($"❌ 无感截图失败: {ex.Message}");
        }
        finally { Interlocked.Exchange(ref _isCapturing, 0); }
    }

    /// <summary>无感截图编码执行体 (后台任务, 不阻塞 UI 线程)。</summary>
    private async Task ExecuteSilentEncodeAsync(CaptureResult captureResult, System.Diagnostics.Stopwatch sw,
        bool hdrOutput, OutputFormat format, EncodingUiState ui)
    {
        try
        {
            bool actualHdr = captureResult.IsHdr;
            int fw = captureResult.Width, fh = captureResult.Height;
            var meta = captureResult.SourceDisplay is not null
                ? MetadataCollector.Collect(captureResult.SourceDisplay)
                : null;
            // ⚠ 后台线程：取自 UI 快照，不得访问 WinUI 控件
            var colorSpaceTag = ui.ColorSpaceTag;
            string path;

            if (actualHdr && captureResult.HdrPixels is not null)
            {
                LogService.Info("SilentCapture", $"HDR 帧捕获成功: {fw}x{fh} {(captureResult.IsHdr ? "HDR" : "SDR")}");
                // ═══ 2026-09-19 缺陷 D-2：源精度事实 ≠ 编码场景，两件事必须分开传 ═══
                // 原先这里传的是 actualHdr（"WGC 这次给没给出 Float16"）。但自 §4.3 修正后 PreferHdr 恒为
                // true ⇒ 能力屏上 actualHdr 恒真 ⇒ BuildEncodingSettings 一直按 HDR 场景协商：AVIF 位深被
                // CPS:248 无条件钉成 10（用户要的 8/12-bit 永远不可达，与 CPS:509-519 的解耦声明直接冲突），
                // QSV 还会被改写 avifenc、并为一次【非 HDR】截图弹"不支持 HDR 输出"的提示。
                // 场景的定义是"这次真的走 HDR 直通吗"——由用户开关与格式决定，与源精度无关。
                bool hdrScenario = hdrOutput || format == OutputFormat.JPEG_GAINMAP;
                var decision = DecisionFor(captureResult, colorSpaceTag, hdrScenario, ui.Settings.AcmeDetected, format);
                var settings = BuildEncodingSettings(format, hdrScenario, meta, ui, decision);
                settings.IccProfile ??= captureResult.IccProfile;

                if (hdrScenario)
                {
                    LogService.Info("SilentCapture", $"HDR 直通编码: {format} {fw}x{fh}");
                    path = await AppServices.Pipeline.EncodeHdrFrameAsync(
                        new HdrFrameData
                        {
                            Pixels = captureResult.HdrPixels,
                            Width = fw, Height = fh,
                            IccProfile = captureResult.IccProfile,
                            Metadata = meta,
                            GpuTexture = captureResult.GpuTexture
                        }, settings);
                }
                else
                {
                    // ═══ 2026-09-19（§28/§29）：Float16 源 + SDR 目标 → 走编码器的 SDR 分派 ═══
                    // 编码器内部现在把两件事分开：①中转/输入精度由【源是不是 Float16】决定
                    //   （`FormatHelper.IsHighPrecisionSource`）；②容器位深由用户的位深下拉决定。
                    // 色域矩阵与色调映射都在浮点里做完，最后量化一次 ⇒ 即便选 8-bit 也不丢广色域。
                    // （旧注释提到的 PrepareFloat16WithIcc 已删除：那条路先量化到 8-bit 再处理，
                    //   且从不做矩阵变换，正是 §29 要消灭的形态。派生 SDR 像素不带 GPU 纹理。）
                    // 本分支不再需要手动 settings.HdrOutput = false —— D-2 修复后传进 BuildEncodingSettings
                    // 的是 hdrScenario（本分支即 false），标志本来就是 false；旧那行是在补偿
                    // "把源精度当编码场景"造成的错位。
                    LogService.Info("SilentCapture", $"Float16 广色域 SDR 转换: 色域={colorSpaceTag}");
                    path = await AppServices.Pipeline.EncodeHdrFrameAsync(
                        new HdrFrameData
                        {
                            Pixels = captureResult.HdrPixels,
                            Width = fw, Height = fh,
                            IccProfile = settings.IccProfile,
                            Metadata = meta,
                            GpuTexture = null
                        }, settings);
                }
            }
            else
            {
                var sdrPixels = captureResult.SdrPixels ?? captureResult.GetDisplayPixels();
                if (sdrPixels is null)
                {
                    LogService.Warn("SilentCapture", "SDR 像素数据为空，跳过保存");
                    // 与 ExecuteEncodeSaveAsync 里同一失败用的是同一句文案，不新开界面中文
                    SetStatus("❌ 像素数据无效");
                    ToastService.ShowCaptureFailed("像素数据无效");
                    return;
                }
                LogService.Info("SilentCapture", $"SDR 帧捕获成功: {fw}x{fh}");

                var decision = DecisionFor(captureResult, colorSpaceTag, false, ui.Settings.AcmeDetected, format);
                var settings = BuildEncodingSettings(format, false, meta, ui, decision);
                settings.IccProfile ??= captureResult.IccProfile;
                // 纹理直通与否交给管线按"这次要不要搬色"决定（见 EncodeAndSaveAsync 里那条判据）；
                // 需要搬色时不读取 GpuTexture，避免触发惰性整屏 CopyResource。
                var gpuTexture = decision.NeedsMapping ? null : captureResult.GpuTexture;
                path = await AppServices.Pipeline.EncodeAndSaveAsync(
                    sdrPixels, fw, fh, settings, decision, CancellationToken.None, gpuTexture);
            }

            sw.Stop();
            LogService.Info("SilentCapture", $"无感截图完成: {Path.GetFileName(path)} ({sw.ElapsedMilliseconds}ms)");
            await CopyFileToClipboardAsync(path);
            // 后台编码完成后仍需回到 UI 线程显示 Toast
            // 2026-11-02（多屏跟随 P1-6）：气泡落在被截那块屏
            DispatcherQueue.TryEnqueue(() => ShowSaveToast(path, sw.ElapsedMilliseconds, "silent", captureResult.SourceDisplay));
        }
        catch (OperationCanceledException)
        {
            LogService.Warn("SilentCapture", "无感截图编码已取消");
        }
        catch (Exception ex)
        {
            LogService.Error("SilentCapture", $"无感截图编码失败: {ex.Message}", ex);
            // 与选区那根的失败分支同形（状态栏 ❌ + 失败通知）。
            // SetStatus 内部已 DispatcherQueue.TryEnqueue ⇒ 后台线程直接调即可，不必再自己 marshal。
            SetStatus($"❌ 保存失败: {ex.Message}");
            ToastService.ShowCaptureFailed(ex.Message);
        }
        finally
        {
            try { captureResult.Dispose(); } catch { }
        }
    }

    // ═══════════════════════════════════════════════════════════════
    //  动图录制（2026-11-02 D 流第 6/7 步：热键启停 + 会话预建）
    // ═══════════════════════════════════════════════════════════════

    /// <summary>录制热键入口：按一下开始，再按一下停止并编码。
    /// <para>防重入照 <c>_isCapturing</c> 的 Interlocked 纪律，但用独立的
    /// <c>_recordingBusy</c>，不与截图互斥 —— 录制走 TryGetLatestFrame（不排
    /// s_captureLock），与并发截图本来就是安全的；把两把闸合一反而会让截图被录制卡住。</para></summary>
    private void ToggleRecording()
    {
        if (Interlocked.CompareExchange(ref _recordingBusy, 1, 0) != 0)
        {
            LogService.Warn("Record", "上一条录制指令还在处理，忽略本次触发");
            return;
        }
        _ = ToggleRecordingCoreAsync();
    }

    private async Task ToggleRecordingCoreAsync()
    {
        try
        {
            var rec = _recorder;
            if (rec is { State: RecordingState.Recording })
            {
                SetStatus("⏹ 正在停止录制并编码…");
                // 刻意【不 await】（审查轮 R1-P2-1）：AVIF 4K 的编码预算可达分钟级，
                // 把它关进 _recordingBusy = 编码期间热键死键。引擎的 StopAndEncodeAsync
                // 同步把状态翻成 Encoding 后才 Task.Run，这里放手后下一按能走到 Encoding 提示。
                _ = StopRecordingAsync(rec);
                return;
            }
            if (rec is { State: RecordingState.Encoding })
            {
                ToastService.ShowToast("⏳ 正在编码", "上一次录制还在编码，请稍候", ToastTone.Info);
                return;
            }
            // Idle / Completed / Cancelled / Error / null ⇒ 开一场新录制（旧的就地清理）
            if (rec is not null) CleanupRecorder(rec);
            await StartRecordingAsync();
        }
        catch (Exception ex)
        {
            // 审查轮 R1-P1-3：没有这条 catch，StartRecordingAsync 的异常（用户填的非法
            // 输出目录、WGC COMException…）逃成未观察任务异常 —— 热键按下毫无反应。
            LogService.Error("Record", $"录制切换失败: {ex.Message}", ex);
            ToastService.ShowCaptureFailed($"录制切换失败: {ex.Message}");
        }
        finally { Interlocked.Exchange(ref _recordingBusy, 0); }
    }

    /// <summary>停止并等待编码收尾（编码结果经 OnRecorderProgress 回 UI）。异常在此落地，不外逃。</summary>
    private async Task StopRecordingAsync(AnimationRecorder rec)
    {
        try
        {
            await rec.StopAndEncodeAsync();
        }
        catch (Exception ex)
        {
            LogService.Error("Record", $"停止编码失败: {ex.Message}", ex);
            ToastService.ShowCaptureFailed($"停止编码失败: {ex.Message}");
            CleanupRecorder(rec);
        }
    }

    private async Task StartRecordingAsync()
    {
        if (_wgcService is null)
        {
            ToastService.ShowCaptureFailed("捕获服务不可用，无法录制");
            return;
        }

        // ① 先解析 ffmpeg：缺席就别录 —— 帧录出来也编不成动图，还给用户一个假期待。
        //    探测是同步子进程等待（最坏 3s/候选），放后台跑，别冻住 UI（审查轮 R1-P1-1）。
        var (ffmpeg, source) = await Task.Run(() => FfmpegLocator.Resolve(_settings.FfmpegPath));
        if (ffmpeg is null)
        {
            LogService.Warn("Record", $"ffmpeg 解析失败: {source}");
            ToastService.ShowToast("❌ 未找到 ffmpeg",
                "请在设置里指定路径，或把 ffmpeg 加入 PATH —— 录制功能不可用",
                ToastTone.Error, ToastChannel.System);
            return;
        }

        // ② 目标屏：跟随光标 —— 与引擎 RecordLoop 的选屏同一把尺（GetMonitorUnderCursor）。
        //    设置 UI 未暴露 DisplayIndex（恒 0 = 光标屏），不需要别的源。
        var hmon = DisplayEnumerator.GetMonitorUnderCursor();

        // ③ 会话预建（D 流第 7 步）：TryGetLatestFrame 对空池返回 null ⇒ 开始前必须先把
        //    (hmonitor, SDR) 会话建起来并让它出首帧，否则前若干 tick 全空、_framesCaptured 恒 0。
        //    忙时 CaptureMonitorAsync 直接抛（不排队）⇒ 明确告知，不静默。
        try
        {
            using var warmup = await _wgcService.CaptureMonitorAsync(
                new WgcCaptureConfig { TargetMonitor = hmon, PreferHdr = false });
        }
        catch (InvalidOperationException)
        {
            ToastService.ShowToast("⏳ 捕获通道忙", "有截图正在进行，录制未开始，请稍后再试", ToastTone.Info);
            return;
        }

        // ④ 组配置：全部读设置字段（不读控件 —— 回显/保存链路负责控件↔设置的同源），
        //    输出目录/前缀与截图同一份；扩展名由引擎按格式补。
        var dir = string.IsNullOrWhiteSpace(_settings.OutputPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "TrueToneCap")
            : _settings.OutputPath;
        Directory.CreateDirectory(dir);
        var fmt = _settings.AnimFormat switch
        {
            "GIF" => AnimationFormat.GIF,
            "APNG" => AnimationFormat.AnimatedPNG,
            "AVIF" => AnimationFormat.AnimatedAVIF,
            _ => AnimationFormat.AnimatedWebP,   // Normalize 收口后到不了默认臂；兜 WebP = 设置默认档
        };
        var config = new RecordingConfig
        {
            FrameRate = _settings.RecordFps,
            MaxDurationSeconds = _settings.MaxDurationSeconds,
            OutputFormat = fmt,
            Quality = (int)Math.Round(_settings.RecordQuality),
            // 时间戳带毫秒（审查轮 R1-P2-10）：错误秒回后立即重录会同秒同路径，ffmpeg -y 静默覆盖。
            OutputPath = Path.Combine(dir, $"{_settings.FileNamePrefix}rec_{DateTime.Now:yyyyMMdd_HHmmssfff}"),
            FfmpegPath = ffmpeg,
            TargetMonitor = hmon,   // 与预建会话同一块屏（审查轮 R1-P2-4）
            // ColorSpaceTag 恒默认 "System"（= 跟随显示器）是有意决定：录制跟屏幕走，
            // 不接截图那个"目标色域"下拉 —— 语义差异写在这里，省得下一个人当漏接（审查轮 R1-P2-3）。
        };
        var recorder = new AnimationRecorder(config, _wgcService);
        recorder.ProgressChanged += OnRecorderProgress;
        _recorder = recorder;
        recorder.StartRecording();
        SetStatus($"🔴 录制中 {_settings.RecordFps}fps · {_settings.AnimFormat} · 再按 {_settings.RecordHotkey} 停止");
        ToastService.ShowToast("🔴 录制开始",
            $"再按 {_settings.RecordHotkey} 停止（最长 {_settings.MaxDurationSeconds} 秒）",
            ToastTone.Info);
    }

    /// <summary>录制事件收尾。事件从引擎的后台线程来，一律 TryEnqueue 回 UI 线程。
    /// 清理只认「事件源 == 当前 _recorder」—— 引擎 finally 里那次同状态补报因此天然幂等；
    /// 新录制开起来之后迟到的旧事件也不会误伤新会话。</summary>
    private void OnRecorderProgress(object? sender, RecordingProgressEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (sender is not AnimationRecorder rec || !ReferenceEquals(rec, _recorder)) return;
            switch (e.State)
            {
                case RecordingState.Completed:
                    if (e.OutputFile is not null)
                    {
                        if (e.ErrorMessage is not null)
                            ToastService.ShowCaptureDegraded(e.ErrorMessage);
                        ShowSaveToast(e.OutputFile, (long)(e.ElapsedSeconds * 1000), "recording");
                        SetStatus("✅ 录制完成");
                    }
                    else
                    {
                        ToastService.ShowCaptureFailed("录制完成但未产出文件");
                        SetStatus("❌ 录制失败");
                    }
                    CleanupRecorder(rec);
                    break;
                case RecordingState.Error:
                    ToastService.ShowCaptureFailed($"录制失败: {e.ErrorMessage ?? "未知错误"}");
                    SetStatus("❌ 录制失败");
                    CleanupRecorder(rec);
                    break;
                case RecordingState.Cancelled:
                    CleanupRecorder(rec);
                    break;
            }
        });
    }

    private void CleanupRecorder(AnimationRecorder rec)
    {
        rec.ProgressChanged -= OnRecorderProgress;
        rec.Dispose();
        if (ReferenceEquals(rec, _recorder)) _recorder = null;
    }

    // ═══════════════════════════════════════════════════════════════
    //  统一保存提示（右下角 Toast）
    // ═══════════════════════════════════════════════════════════════

    /// <summary>显示保存成功提示（截图/录制/无感截图统一使用）。</summary>
    /// <param name="mode">capture=截图, silent=无感截图, recording=动图录制</param>
    /// <param name="captureMonitor">截图发生的那块屏（2026-11-02 多屏跟随 P1-6）。
    /// 非空 ⇒ 浮层落在那块屏；null = 调用点没有屏幕上下文，维持默认落位。</param>
    private void ShowSaveToast(string filePath, long elapsedMs, string mode = "capture",
        DisplayInfo? captureMonitor = null)
    {
        // 根据模式检查是否启用提示
        bool enabled = mode switch
        {
            "silent" => _settings.ToastOnSilentCapture,
            "recording" => _settings.ToastOnRecording,
            _ => _settings.ToastOnCapture,
        };
        if (!enabled) return;

        var position = _settings.ToastPosition;

        // 录制产物不是截图、也没进剪贴板（审查轮 R1-P1-4）：下面三条走系统通知的路径
        // 原样调 ShowCaptureSuccess 会对录制弹"✅ 截图已保存…已复制到剪贴板"的双重谎言。
        void ShowHonestSuccess(string fp, long ms)
        {
            if (mode == "recording")
                ToastService.ShowToast("🎬 录制已保存",
                    $"{Path.GetFileName(fp)}\n时长 {ms}ms", ToastTone.Success, ToastChannel.System);
            else
                ToastService.ShowCaptureSuccess(fp, ms);
        }

        // 「截图后右下角缩略图预览」这个开关过去【没有任何消费者】：取消勾选之后，
        // 右下角那块带「打开文件夹」按钮的自定义浮层照样弹 —— 界面写着它管这件事，实际没人读它。
        // 它管的就是下面这段自定义浮层，所以关掉时退回 Windows 自带通知：
        // 用户仍然知道截图成功，只是不要那块浮层。（不是"什么都不发"——那会把
        // ToastOnCapture 的语义一起吃掉，那是另一个开关。）
        if (!_settings.ShowPreview && position != "WindowsNotify")
        {
            ShowHonestSuccess(filePath, elapsedMs);
            return;
        }

        // Windows 自带通知：不创建自定义窗口，直接走 Windows 通知
        if (position == "WindowsNotify")
        {
            ShowHonestSuccess(filePath, elapsedMs);
            return;
        }

        try
        {
            // ═══ 2026-11-02（多屏跟随 P1-6）：气泡落在截图屏的工作区 ═══
            // 工作区用 Win32 取（GetMonitorInfo 的 RcWork），与 WinUI 的逻辑坐标在同一口径
            // （进程 PerMonitorV2，AppWindow.Move 吃物理像素）。取不到 ⇒ 传 null 走旧行为。
            SilentCaptureToast.RECT? twa = GetMonitorWorkArea(captureMonitor);
            var toast = new SilentCaptureToast(position, twa);
            // 传入 filePath：浮层会显示"打开文件夹"（在资源管理器中选中该文件）
            // 2026-11-02（D 流第 6 步）：录制产物只是落盘，没进剪贴板 —— 标题按模式说真话，
            // 否则动图完成浮层会撒谎。这处也是 "recording" 分支从不可达变可达的一部分。
            toast.SetContent(mode == "recording" ? "🎬 录制已保存" : "✅ 已保存并复制到剪贴板",
                $"{Path.GetFileName(filePath)}  ({elapsedMs}ms)",
                ToastTone.Success, filePath);
            toast.Activate();
            return; // ═══ 2026-08-16 P2-9 修复: 自定义 toast 成功后不再发系统通知 (双通知去重) ═══
        }
        catch (Exception ex)
        {
            LogService.Warn("Toast", $"提示窗口创建失败: {ex.Message}");
        }

        // 自定义 toast 创建失败 → 回退系统通知 (备用)
        ShowHonestSuccess(filePath, elapsedMs);
    }

    /// <summary>
    /// 取一块屏的工作区（虚拟桌面物理坐标），供 Toast 浮层定位。
    /// 2026-11-02（多屏跟随 P1-6）：屏为 null / 查询失败 ⇒ 返回 null，调用方回退默认落位。
    /// ⚠ PinWindow/ColorProfileProvider 各有自己的 MONITORINFO 结构定义 —— 本仓的惯例是
    ///   每个消费点就地声明最小形状，这里跟随该惯例，不做跨文件合并。
    /// </summary>
    private static SilentCaptureToast.RECT? GetMonitorWorkArea(DisplayInfo? monitor)
    {
        if (monitor is null) return null;
        try
        {
            var info = new MonitorInfoLite { cbSize = (uint)Marshal.SizeOf<MonitorInfoLite>() };
            if (!GetMonitorInfoWorkArea(monitor.MonitorHandle, ref info)) return null;
            return new SilentCaptureToast.RECT
            {
                Left = info.rcWork.Left, Top = info.rcWork.Top,
                Right = info.rcWork.Right, Bottom = info.rcWork.Bottom,
            };
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoLite
    {
        public uint cbSize;
        public RectLite rcMonitor;
        public RectLite rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectLite { public int Left, Top, Right, Bottom; }

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoWorkArea(nint hMonitor, ref MonitorInfoLite info);

    /// <summary>将已保存的输出文件复制到剪贴板（直接复制文件，非路径字符串）。</summary>
    private async Task CopyFileToClipboardAsync(string filePath)
    {
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(filePath);
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();

            // ═══ 2026-10-26 实机取证：两通道各自独立降级，位图先行 ═══
            // 提权（管理员）运行时 SetStorageItems 恒抛"参数错误"—— Windows 限制提权进程向剪贴板
            // 放存储项（本机隔离探针实测：提权下 SetBitmap/SetContent 照常可用，仅存储项通道被拒）。
            // 原实现位图排在 SetStorageItems 之后 ⇒ 文件通道一抛，位图通道根本没机会 ⇒ 剪贴板整个空。
            // 位图正是截图工具的最高频诉求（微信/QQ/画图只认位图）⇒ 先位图后文件，各吃各的异常。
            // ═══ 2026-09-15 修复：补剪贴板位图通道 ═══
            // 原实现只有 SetStorageItems（文件对象）→ 只能"粘贴为文件"。
            // 微信 / QQ / Word / 画图 / 网页输入框只接受位图 ⇒ Ctrl+V **完全无反应**，
            // 而这正是截图工具最高频的诉求（截图 → 粘贴）。
            // SetBitmap 接受 RandomAccessStreamReference，系统按需解码为 CF_DIB 等位图格式。
            // 注：AVIF / JPEG XL 等格式系统剪贴板未必能解码，此时 SetBitmap 会抛异常 ——
            // 捕获后仍保留文件通道，不因位图失败而丢失已经可用的文件复制。
            bool bitmapOk = false;
            try
            {
                dp.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(file));
                bitmapOk = true;
            }
            catch (Exception bmpEx)
            {
                LogService.Warn("MainWindow", $"剪贴板位图通道不可用（保留文件复制，粘贴到聊天框/画图可能无效）: {bmpEx.Message}");
            }

            bool itemsOk = false;
            try
            {
                dp.SetStorageItems(new[] { file });
                itemsOk = true;
            }
            catch (Exception itemsEx)
            {
                LogService.Warn("MainWindow", $"剪贴板文件通道不可用（以管理员运行时 Windows 恒拒绝，属预期降级）: {itemsEx.Message}");
            }

            if (!bitmapOk && !itemsOk)
            {
                LogService.Warn("MainWindow", "剪贴板两个通道都不可用，仅保留已落盘文件");
                SetStatus($"✅ 已保存（复制到剪贴板失败）: {Path.GetFileName(filePath)}");
                return;
            }

            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            var onlyLabel = bitmapOk ? "位图" : "文件";
            SetStatus(bitmapOk && itemsOk
                ? $"✅ 已保存并复制: {Path.GetFileName(filePath)}"
                : $"✅ 已保存并复制（仅{onlyLabel}，另一通道不可用）: {Path.GetFileName(filePath)}");
        }
        catch (Exception ex)
        {
            // 原实现为空 catch：复制失败时用户看到的是"已复制"，实际什么都没发生。
            LogService.Warn("MainWindow", $"复制到剪贴板失败: {ex.Message}");
            SetStatus($"✅ 已保存（复制到剪贴板失败）: {Path.GetFileName(filePath)}");
        }
    }

    private async Task EncodeAndCopyAsync(byte[] bgra, int w, int h,
        OutputFormat? forceFormat = null, ColorDecision? regionDecision = null)
    {
        try
        {
            // ═══ 2026-08-09: 剪贴板复制复用完整保存管线 (与正式保存完全一致的色彩/ICC/ACM 处理) ═══
            // 之前独立实现 ResolveColorSpaceTag(colorSpaceTag, false) 未传 ACM → System 解析错误,
            // 且只编码 PNG 简化路径 → 与最终输出不一致。
            // 现改为: 复用 EncodeAndSaveAsync (BuildEncodingSettings 传 ACM + PreparePixelsWithIcc 传 ACM),
            // 仅输出到临时目录, 然后复制该完整文件。剪贴板得到与最终输出完全一致的成品。
            // UI 线程：采集快照（统一入口，避免散落的控件读取）
            var ui = CaptureEncodingUiState();
            if (forceFormat is { } forcedCopy) ui = ui with { Format = forcedCopy };
            var colorSpaceTag = ui.ColorSpaceTag;

            // 用与正式保存相同的设置构建 (含 System→实际色域的 ACM 感知解析)
            // ═══ 2026-11-02（多屏同源 P0-3）：选区复制由调用方按覆盖屏给决定；
            //     真正无源信息的入口（无）才落到光标屏兜底。═══
            var decision = regionDecision ?? DecisionForCursorScreen(ui, ui.HdrEnabled);
            var settings = BuildEncodingSettings(ui.Format, ui.HdrEnabled, null, ui, decision);

            // 输出到临时目录 (不写入用户正式输出目录)
            var tmpDir = Path.Combine(Path.GetTempPath(), "TrueToneCap_Clip");
            Directory.CreateDirectory(tmpDir);

            // ═══ 2026-08-16 P2-5 修复: 剪贴板复制接入 CTS (旧为 default) ═══
            var ct = _captureCts?.Token ?? CancellationToken.None;

            var path = await AppServices.Pipeline.EncodeAndSaveAsync(
                bgra, w, h, settings, decision,
                ct, null, tmpDir);

            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetStorageItems(new[] { file });

            // 位图通道（同 CopyFileToClipboardAsync）：没有它就无法粘贴到聊天框/画图/Word
            bool bitmapOk = false;
            try
            {
                dp.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(file));
                bitmapOk = true;
            }
            catch (Exception bmpEx)
            {
                LogService.Warn("MainWindow", $"剪贴板位图通道不可用（保留文件复制）: {bmpEx.Message}");
            }

            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            SetStatus(bitmapOk ? "📋 已复制到剪贴板" : "📋 已复制（仅文件，位图不可用）");

            // ═══ 2026-08-16 P2-11 修复: 清理剪贴板临时文件 (旧实现从不清理, %TEMP% 累积) ═══
            // 剪贴板引用 StorageFile, 立刻删除会使剪贴板失效 → 延后 3s 让分配器安全释放句柄。
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                // 删除失败（文件仍被剪贴板占用）会永久残留在 %TEMP%\TrueToneCap_Clip
                catch (Exception ex)
                {
                    LogService.Warn("MainWindow", $"剪贴板临时文件清理失败，将残留: {path} - {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            SetStatus($"❌ 复制失败: {ex.Message}");
        }
    }

    // ── 选区动作 ──

    /// <summary>
    /// HDR 窗口内联标注合成：有标注层时把标注光栅化到 SDR 区域像素
    /// （与 SDR 路径同用 AnnotationRasterizer，保证输出一致）。
    /// </summary>
    private static Task<byte[]?> ComposeAnnotatedSdrAsync(Services.HdrCaptureWindow hdrWnd, byte[]? sdrRegion, int rw, int rh)
    {
        if (hdrWnd.AnnoManager.LayerCount == 0 || sdrRegion is null) return Task.FromResult(sdrRegion);
        // 整区拷贝 + 逐层光栅化（马赛克内部还会 Parallel.For）不该占 UI 线程；
        // 此时预览窗已完成动作并关闭，标注层不再被 UI 侧修改。
        return Task.Run(() =>
        {
            var result = new byte[sdrRegion.Length];
            Buffer.BlockCopy(sdrRegion, 0, result, 0, sdrRegion.Length);
            foreach (var layer in hdrWnd.AnnoManager.Layers.Where(l => l.IsVisible))
                Services.AnnotationRasterizer.RenderLayer(result, rw, rh, layer);
            return (byte[]?)result;
        });
    }

    /// <summary>
    /// 选区动作拿不到像素时的唯一出口：此前这几个分支都是 `is { }` 模式匹配，
    /// 取不到像素就什么都不做 —— 用户点了保存/复制没有任何反应，日志里也查不到那一拍。
    /// </summary>
    private void ReportEmptyRegion(Services.HdrCaptureWindow hdrWnd, MainToolbarAction action, int rw, int rh)
    {
        LogService.Error("MainWindow",
            $"HDR 选区未取到像素，动作已放弃（动作={action}，选区={rw}x{rh}，标注层={hdrWnd.AnnoManager.LayerCount}）",
            LogCategory.Capture);
        SetStatus("❌ " + LocaleManager.Tr("提取区域失败"));
        ToastService.ShowCaptureFailed(LocaleManager.Tr("提取区域失败"));
    }

    /// <summary>打开独立标注窗口（HDR 路径的"标注"动作：SDR 预览 + 标注 + 保存/复制）。
    /// <para>2026-11-02（多屏同源 P0-3）：像素来源是选区 ⇒ 选区决定随像素一起交给窗口，
    /// 窗口里的保存/复制按同一份决定走（否则从标注窗出去的产物又退回光标屏语义）。</para></summary>
    private void OpenAnnotationWindow(byte[] regionPixels, int w, int h, ColorDecision? regionDecision)
    {
        try
        {
            var annoWindow = new AnnotationWindow(regionPixels, w, h);
            _activeAnnotationWindow = annoWindow;
            annoWindow.OnSaveRequested = async (pixels, pw, ph) =>
            {
                await EncodeAndSaveAsync(pixels, pw, ph, null, regionDecision);
            };
            annoWindow.OnCopyRequested = async (pixels, pw, ph) =>
            {
                await EncodeAndCopyAsync(pixels, pw, ph, null, regionDecision);
            };
            annoWindow.Closed += (_, _) => _activeAnnotationWindow = null;
            annoWindow.Activate();
        }
        catch (Exception ex)
        {
            LogService.Error("MainWindow", $"打开标注窗口失败: {ex.Message}", ex);
            DispatcherQueue.TryEnqueue(() =>
            {
                SetStatus($"❌ 标注窗口失败: {ex.Message}");
                ToastService.ShowCaptureFailed(ex.Message);
            });
        }
    }

    // ── 选区截图（QQ 风格，WGC 多显示器拼接）──

    /// <summary>从预捕获桌面像素中提取区域。</summary>
    private static byte[]? ExtractRegionFromDesktop(byte[] full, int fullW, int fullH,
        int vx, int vy, RectInt32 screenRect)
    {
        int rx = screenRect.X - vx;
        int ry = screenRect.Y - vy;
        int rw = screenRect.Width;
        int rh = screenRect.Height;

        if (rx < 0 || ry < 0 || rx + rw > fullW || ry + rh > fullH)
            return null;

        var result = new byte[rw * rh * 4];
        int srcStride = fullW * 4;
        int dstStride = rw * 4;
        for (int row = 0; row < rh; row++)
        {
            int srcOff = ((ry + row) * srcStride) + (rx * 4);
            int dstOff = row * dstStride;
            Buffer.BlockCopy(full, srcOff, result, dstOff, dstStride);
        }
        return result;
    }

    /// <summary>从 HDR 桌面帧中裁剪区域（scRGB linear float[] RGBA）。</summary>
    private static float[]? ExtractHdrRegionFromDesktop(float[] full, int fullW, int fullH,
        int vx, int vy, RectInt32 screenRect)
    {
        int rx = screenRect.X - vx;
        int ry = screenRect.Y - vy;
        int rw = screenRect.Width;
        int rh = screenRect.Height;

        if (rx < 0 || ry < 0 || rx + rw > fullW || ry + rh > fullH)
            return null;

        var result = new float[rw * rh * 4];
        int srcStride = fullW * 4;
        int dstStride = rw * 4;
        for (int row = 0; row < rh; row++)
        {
            int srcOff = ((ry + row) * srcStride) + (rx * 4);
            int dstOff = row * dstStride;
            Array.Copy(full, srcOff, result, dstOff, dstStride);
        }
        return result;
    }

    /// <summary>HDR 编码保存：直接使用 scRGB linear 浮点像素编码为 HDR 格式。
    /// 对齐无感截图路径，传递 ICC、色域标签等参数。
    /// ═══ 2026-08-16 P1-3 修复: 不再接收 gpuTexture — 输入是选区裁剪后的区域像素,
    /// 而 captureResult.GpuTexture 是整块桌面纹理, NVENC 按区域 w/h 编码会取纹理
    /// 左上角相同尺寸区域 → 内容错误。区域裁剪后纹理一律不可用, 走 CPU 像素路径。</summary>
    private async Task EncodeAndSaveHdrAsync(float[] hdrPixels, int w, int h,
        byte[]? iccProfile = null, ColorDecision? regionDecision = null,
        EncodingUiState? uiSnapshot = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        LogService.Info("MainWindow", $"HDR 编码启动: {w}x{h} 格式={uiSnapshot?.Format.ToString() ?? CurrentFormat().ToString()}");

        // ═══ 2026-08-16 P2-6 修复: 等待旧操作完成 (替代 Cancel+Delay) ═══
        _captureCts?.Cancel();
        if (_captureTask is not null)
        {
            try { await _captureTask; } catch { /* 忽略旧任务异常 */ }
        }
        _captureCts?.Dispose();
        _captureCts = new CancellationTokenSource();
        var ct = _captureCts.Token;
        try
        {
            // UI 线程：采集快照（统一入口，避免散落的控件读取）；后台快路径由调用方预采。
            var ui = uiSnapshot ?? CaptureEncodingUiState();
            var format = ui.Format;
            var hdrOutput = ui.HdrEnabled;
            var colorSpaceTag = ui.ColorSpaceTag;
            // D-2（同 ExecuteSilentEncodeAsync）：本入口的源恒为 Float16 ⇒ 编码场景只由用户开关与格式决定，
            // 不能把"有浮点像素"当"要输出 HDR"传，否则 HDR 关时 AVIF 位深被 HDR 协商钉成 10。
            bool hdrScenario = hdrOutput || format == OutputFormat.JPEG_GAINMAP;
            // ═══ 2026-11-02（多屏同源 P0-3）：选区入口的决定由调用方按【选区覆盖的屏】给 ═══
            // regionDecision 非空 ⇒ 直接用（BuildForRegion 的产出，覆盖屏最弱档钳制）；
            // 为 null 才退回光标屏 —— 那是"内存里的一块 Float16"没有来源信息的旧语义，
            // 现在只剩粘贴/剪贴板另存等真正无源信息的入口会走那条路。
            var decision = regionDecision ?? ColorDecision.Build(
                DisplayEnumerator.FindDisplayByMonitor(DisplayEnumerator.GetMonitorUnderCursor()),
                colorSpaceTag, hdrScenario, ui.Settings.AcmeDetected, format);
            // 元数据跟着决定走：决定屏 = 拼接基准屏/选区覆盖主屏（2026-11-02 多屏同源）
            var meta = MetadataCollector.Collect(decision.Source);
            var settings = BuildEncodingSettings(format, hdrScenario, meta, ui, decision);
            // 注入调用方带进来的 ICC（色彩管理不可关 ⇒ 不再有"仅烘焙开启时"这个条件）
            settings.IccProfile ??= iccProfile;

            LogService.Info("MainWindow", $"HDR 编码: {format} {w}x{h} HDR={hdrScenario} {decision.Describe()}");

            // ═══ 2026-08-10 修复: GainMap 格式只要有 HDR 帧就走主路径 ═══
            // (与 SilentCapture 一致: GainMap 需要原始 HDR 帧生成增益图,
            //  与 HDR 开关无关; 旧逻辑走 SDR 降级 → 无增益图)
            if (hdrScenario)
            {
                // HDR 直通编码（同无感截图路径）
                var path = await AppServices.Pipeline.EncodeHdrFrameAsync(
                    new HdrFrameData
                    {
                        Pixels = hdrPixels,
                        Width = w, Height = h,
                        IccProfile = iccProfile,
                        Metadata = meta,
                        GpuTexture = null // P1-3: 选区像素不携带桌面纹理
                    }, settings, ct);

                sw.Stop();
                LogService.Info("MainWindow", $"HDR 编码完成: {Path.GetFileName(path)} ({sw.ElapsedMilliseconds}ms)");
                DispatcherQueue.TryEnqueue(async () =>
                {
                    await CopyFileToClipboardAsync(path);
                    // 2026-11-02（多屏跟随 P1-6）：气泡落在决定屏（选区覆盖主屏）
                    ShowSaveToast(path, sw.ElapsedMilliseconds, "capture", decision.Source);
                });
            }
            else
            {
                // Float16 scRGB 源 + SDR 目标 → 委托编码器 SDR 分派（§11 位深策略），
                // 与无感截图路径一致。派生选区像素不带 GPU 纹理。
                // 不再需要手动 settings.HdrOutput = false（D-2 后传进去的就是 hdrScenario=false）。
                LogService.Info("MainWindow", $"Float16 广色域 SDR 转换: 色域={colorSpaceTag}");
                var path = await AppServices.Pipeline.EncodeHdrFrameAsync(
                    new HdrFrameData
                    {
                        Pixels = hdrPixels,
                        Width = w, Height = h,
                        IccProfile = settings.IccProfile,
                        Metadata = meta,
                        GpuTexture = null // P1-3: 选区像素不携带桌面纹理
                    }, settings, ct);

                sw.Stop();
                LogService.Info("MainWindow", $"SDR 编码完成: {Path.GetFileName(path)} ({sw.ElapsedMilliseconds}ms)");
                DispatcherQueue.TryEnqueue(async () =>
                {
                    await CopyFileToClipboardAsync(path);
                    // 2026-11-02（多屏跟随 P1-6）：气泡落在决定屏（选区覆盖主屏）
                    ShowSaveToast(path, sw.ElapsedMilliseconds, "capture", decision.Source);
                });
            }
        }
        catch (OperationCanceledException)
        {
            LogService.Warn("MainWindow", "HDR 编码已取消");
            DispatcherQueue.TryEnqueue(() => StatusTxt.Text = "⚠ 操作已取消");
        }
        catch (Exception ex)
        {
            LogService.Error("MainWindow", $"HDR 保存失败: {ex.Message}", ex);
            DispatcherQueue.TryEnqueue(() => StatusTxt.Text = $"❌ HDR 保存失败: {ex.Message}");
            ToastService.ShowCaptureFailed(ex.Message);
        }
    }

    private async void StartSelectionCapture()
    {
        // ── 防重入 ──
        // ═══ 2026-08-25 发布版修复: 拦截时 Toast 反馈 (旧实现仅 Trace, 用户完全无感) ═══
        if (Interlocked.CompareExchange(ref _isCapturing, 1, 0) != 0)
        {
            LogService.Warn("MainWindow", "截图已在进行中，忽略重复触发");
            // 这一发【没有失败】——它是被上面那道防重入闸拦下的。原先借 ShowCaptureFailed 的通道，
            // 标题写死 "❌ 截图失败" ⇒ 用户看到一条红色失败通知，通知正文却写着"请稍候"，
            // 标题与正文互相打脸（2026-09-30 造 GPU 失败腿时从日志里撞见同一毫秒的
            // 「忽略重复触发」+「已提交系统通知: ❌ 截图失败」，才注意到这条）。
            // 改走统一入口 + Info 色：措辞与语义对齐，且尊重用户设的"通知位置"
            // （ShowCaptureFailed 走的是老的 Show(dict) 直发系统通知，会忽略该设置——那是另一条账，见报告 §28）。
            ToastService.ShowToast("⏳ 截图进行中", "上一次截图仍在处理中，请稍候", ToastTone.Info);
            return;
        }

        // 路线 B：已认领但还没交接给预览窗的共享槽（0 = 没有）。声明在 try 之外 ——
        // finally 里要用它交还，而 try 块里声明的变量在 finally 里不可见。
        nint pendingShared = 0, pendingSharedMonitor = 0;
        // 路线 B（SDR 腿）：SDR 槽不交给预览窗，只在本方法里按选区回读；回读完/取消/异常
        // 一律在 finally 交还。同样声明在 try 之外，理由同上。
        nint pendingSdrShared = 0, pendingSdrSharedMonitor = 0;

        try
        {
            // ── 这一拍的关联 ID ──
            // 在防重入闸之后才开：重复触发时被拦下的那一发不该抢走正在处理的那拍的 ID。
            using var captureOp = CoreLog.BeginOp();
            _captureOpId = captureOp.Id;

            LogService.Info("MainWindow", "选区截图启动");
            SetStatus("📷 WGC 捕获桌面...");
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // 工具条图集那趟排版 + 11.5MB 读回只用 Win2D 的进程级共享设备，不需要预览窗自己的 D3D 设备
            // ⇒ 在捕获之前就按【目标屏】的缩放投出去，用后面 30–150ms 的捕获时间去盖（命中跨窗缓存时这里
            // 什么都不做）。失败只留 Warn，绝不影响截图。
            HdrCaptureWindow.PrewarmAtlasForMonitor(DisplayEnumerator.GetMonitorUnderCursor());

            // ── 使用 WGC 捕获所有显示器并拼接 ──
            if (_wgcService is null)
            {
                SetStatus("❌ 捕获服务未初始化");
                return;
            }
            // 判空已经做过；下面这些调用跨 await、还有两处进闭包（预览窗的交还/兜底回调），
            // 属性每读一次都会丢流分析状态 ⇒ 收成一个本地非空别名，闭包里也照用。
            var wgc = _wgcService;

            // 每次用户截图前刷新一次 Borderless 许可：状态为 Prompt 时系统弹一次，
            // 已允许/拒绝后系统直接返回；不改变下面 WGC 捕获路径。
            await wgc.RefreshBorderlessAccessAsync();

            // 获取虚拟桌面坐标
            var displays = DisplayEnumerator.EnumerateDisplays();
            int vx = displays.Count > 0 ? displays.Min(d => d.X) : 0;
            int vy = displays.Count > 0 ? displays.Min(d => d.Y) : 0;
            int vw = displays.Count > 0 ? displays.Max(d => d.X + d.Width) - vx : 1920;
            int vh = displays.Count > 0 ? displays.Max(d => d.Y + d.Height) - vy : 1080;

            // WGC 多显示器拼接捕获（SDR 用于预览; 2026-08-16 P2-8 修复: 加 PreferHdr,
            // 使选区路径与 SilentCapture 一致 — 单显示器时能获得 HDR/广色域帧)
            //
            // 诊断开关 TTC_FORCE_SDR=1 必须在这里就求值：它决定这一拍要不要冻共享槽。
            // 置 true 时预览只吃 SDR 帧 ⇒ HDR 槽用不上；SDR 槽冻出来也没人按矩形回读
            //（forceSdr 那档照常读整帧 SDR 像素），白冻一次还得再交还。
            bool forceSdr = Environment.GetEnvironmentVariable("TTC_FORCE_SDR") == "1";
            CaptureResult captureResult;
            try
            {
                LogService.Info("MainWindow", "WGC 多显示器拼接捕获启动...");
                // 2026-09-19：这里原先传 hdrOutputCap || useFloat16WideCap（输出意图决定源精度），
                // 但 CaptureAllMonitorsAsync 内部本就恒置 PreferHdr=true ⇒ 那两个局部变量是死输入
                // （读代码时容易误以为"选区路径由开关决定"）。改为显式传 true，与实际行为一致；
                // 是否真的建 Float16 会话由 WgcCaptureService.CanDeliverExtendedRange 按显示器能力决定。
                captureResult = await wgc.CaptureAllMonitorsAsync(new WgcCaptureConfig
                {
                    FrameTimeoutMs = 3000,
                    PreferHdr = true,
                    // 路线 B：让捕获方法在【取完像素的同一段里】把这一帧冻结进共享槽交给预览。
                    // 放到这里（捕获返回之后）再取就晚了 20–100ms，槽里必然是更新的一帧。
                    // TTC_PREVIEW_SHARED=0 = 诊断开关，强制走整帧上传，用来做首帧耗时 A/B。
                    // forceSdr 那档连 SDR 槽也不冻（见上面 switch 求值处的注释）。
                    WantSharedFrame = Environment.GetEnvironmentVariable("TTC_PREVIEW_SHARED") != "0" && !forceSdr,
                    // 选区预览不消费这张 GPU 快照，每张要白建一块 4K 纹理并拷贝。
                    WantGpuTexture = false,
                });
                LogService.Info("MainWindow", $"WGC 捕获完成: {captureResult.Width}x{captureResult.Height} HDR={captureResult.HasHdr}" +
                    (captureResult.HdrPixels is null && captureResult.SharedHandle != 0 ? "（HDR 槽内待选区）" : "") +
                    (captureResult.SdrPixels is null && captureResult.SdrSharedHandle != 0 ? "（SDR 槽内待选区）" : ""));

                // ═══ P0: 捕获降级给用户明确提示 ═══
                if (!string.IsNullOrEmpty(captureResult.DegradationWarning))
                {
                    LogService.Warn("MainWindow", captureResult.DegradationWarning);
                    ToastService.ShowCaptureDegraded(captureResult.DegradationWarning);
                }
            }
            catch (Exception ex)
            {
                LogService.Error("MainWindow", $"WGC 捕获失败: {ex.Message}", ex);
                DispatcherQueue.TryEnqueue(() =>
                {
                    StatusTxt.Text = $"❌ WGC 捕获失败: {ex.Message}";
                    ToastService.ShowCaptureFailed(ex.Message);
                });
                return;
            }

            var desktopPixels = captureResult.SdrPixels;
            nint sharedMonitor = captureResult.SourceDisplay?.MonitorHandle ?? 0;
            // 路线 B（SDR 腿）：扩展范围屏上 SDR 像素可能只剩共享槽里那份（整帧不预先回读）。
            // 先认领，尺寸对不上就当场交还 —— 下游只有"虚拟桌面宽高"这一套坐标能解释像素，
            // 尺寸不符的槽留着只会把错位的图当整屏交出去。
            nint sdrSharedHandle = captureResult.TakeSharedSdr(out int sdrSharedW, out int sdrSharedH);
            bool sdrSlotUsable = sdrSharedHandle != 0 && sdrSharedW == vw && sdrSharedH == vh;
            if (sdrSharedHandle != 0 && !sdrSlotUsable)
            {
                LogService.Warn("MainWindow",
                    $"SDR 共享槽 {sdrSharedW}x{sdrSharedH} ≠ 虚拟桌面 {vw}x{vh} ⇒ 丢弃该槽", LogCategory.Capture);
                try { _wgcService?.ReleaseSharedFrame(sharedMonitor, false); } catch { }
                sdrSharedHandle = 0;
            }
            if (sdrSlotUsable)
            {
                pendingSdrShared = sdrSharedHandle;
                pendingSdrSharedMonitor = sharedMonitor;
            }
            if ((desktopPixels is null && !sdrSlotUsable)
                || (desktopPixels is not null && desktopPixels.Length != vw * vh * 4))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    StatusTxt.Text = "❌ 桌面捕获数据无效";
                    ToastService.ShowCaptureFailed("桌面捕获数据无效");
                });
                captureResult.Dispose(); // ═══ 2026-08-16 P1-1: 提前释放 GPU 纹理 ═══
                return;
            }

            // ── HDR 捕获：CaptureAllMonitorsAsync 已在内部分支捕获 HDR（单显示器时）──
            float[]? hdrDesktopPixels = captureResult.HdrPixels;
            int hdrW = captureResult.Width, hdrH = captureResult.Height;
            LogService.Debug("诊断",
                $"captureResult: HDR={(hdrDesktopPixels is not null ? $"len={hdrDesktopPixels.Length} {hdrW}x{hdrH}" : "null")} " +
                $"SDR={(desktopPixels is not null ? $"len={desktopPixels.Length}" : sdrSlotUsable ? $"槽内 {sdrSharedW}x{sdrSharedH}" : "null")}",
                LogCategory.Capture);

            // ═══ 2026-08-16 P1-1 修复: 释放 GPU 纹理引用 ═══
            // SdrPixels/HdrPixels/IccProfile 是托管数组, Dispose 不影响后续使用;
            // GpuTexture (COM 引用) 在该路径无消费方 (预览窗口用 LoadFrame 像素),
            // 且 P1-3 已禁止选区保存传桌面纹理 → 此处安全释放。
            // 路线 B：共享槽在 Dispose 之前先认领（认领后交还责任在本方法，见下面的 finally），
            // 不认领的话 Dispose 会直接把它交还掉，预览就拿不到那块纹理了。
            nint sharedHandle = captureResult.TakeShared(out int sharedW, out int sharedH);
            if (sharedHandle != 0)
            {
                pendingShared = sharedHandle;
                pendingSharedMonitor = sharedMonitor;
            }
            captureResult.Dispose();

            sw.Stop();
            LogService.Info("MainWindow", $"阶段1 WGC捕获完成: {captureResult.Width}x{captureResult.Height} {sw.ElapsedMilliseconds}ms");

            // ── 诊断开关: TTC_FORCE_SDR=1 只用 SDR(BGRA) 帧做预览 ──
            // 2026-09-30 起这个开关的语义收窄了一档：它过去同时改变了【界面】（把用户从
            // HdrCaptureWindow 换到 SelectionOverlay 那套），那正是"跑诊断时屏幕上跳出一张旧界面"
            // 的来源，也让工具条几何一类的判据在两套装束间不可比。现在选区界面只有一条，
            // 这个开关只决定像素源：置 null ⇒ 走 BGRA→scRGB 那条呈现帧。
            // （开关值已在捕获之前求得，那一段还用它决定要不要冻槽。）
            if (forceSdr)
            {
                LogService.Warn("MainWindow", "诊断开关 TTC_FORCE_SDR=1: 预览只用 SDR(BGRA) 帧", LogCategory.Capture);
                hdrDesktopPixels = null;
                // 共享槽是 HDR 帧的冻结副本：这次不预览它，就当场交还，别让它白冻到选区结束
                if (pendingShared != 0)
                {
                    try { wgc.ReleaseSharedFrame(pendingSharedMonitor, true); } catch { }
                    pendingShared = 0;
                }
                sharedHandle = 0;
            }

            // 阶段2: 截图预览窗口
            sw.Restart();

            // ═══ 选区预览只有一张界面：HdrCaptureWindow（2026-09-30 用户口径"以 HDR 下的界面为准，
            // SDR 与 HDR 的用户体验统一"；2026-10-27 旧 XAML 兜底层整份删除）═══
            // 原先 hasHdr==false 会另开一套 WinUI 覆盖层（SelectionOverlay）：它没有让窗变透明的机制，
            // GPU 供帧又压在它下面 ⇒ "GPU 成功"那档真正画出来的是不透明页底色（维护者肉眼看到的"全白"）。
            // 后来它只作为"预览窗初始化失败"的兜底，实机再测仍是同一种灰 ⇒ 已删除，失败走明确失败出口。
            //
            // 帧来源仍分两档，界面只有一条：
            //   · HDR 帧：WGC 的 Float16 场景参考数据（1.0 = 名义 80 nits，抬到系统白点是 OS 那一层做的）；
            //   · SDR 帧：BGRA→scRGB，参考白与 alpha 由 PixelOps.BgraToScrgbForDisplay 负责 ——
            //     乘白点只允许发生在"HDR 输出正激活"那一档（普通屏上 DWM 对 FP16 scRGB 做数值钳位，
            //     "everything outside of the [0, 1] numeric range is clipped"，乘了就把白削成一团白），
            //     且 A 一律写 1：这张窗的背景面是 R16G16B16A16_Float + RgbFullG10NoneP709 + AlphaMode.Ignore
            //     （契约唯一出处见 HdrCaptureWindow.CreateOverlayDesc），源帧的 A 由驱动决定，不参与呈现。
            // 路线 B-3：HDR 帧可能只在共享槽里（HdrPixels 为 null，选区定了才按矩形回读）——
            // "有没有 HDR 帧"看句柄，不看 CPU 数组。
            bool hdrFrame = hdrDesktopPixels is not null || sharedHandle != 0;
            var (sysHdrNow, _, _) = CapabilityService.DetectDisplayState();
            int sdrWhiteNits = DisplayEnumerator.GetSdrWhiteLevel();
            // 整屏 BGRA→scRGB 是 4K 上 132MB 分配 + 全像素转换，不能在 UI 线程做
            float[]? presentFrame = hdrFrame ? hdrDesktopPixels : null;
            if (!hdrFrame && desktopPixels is not null)
                presentFrame = await Task.Run(() => TrueToneCap.Core.PixelOps.BgraToScrgbForDisplay(
                    desktopPixels, hdrW, hdrH, hdrOutputActive: sysHdrNow, sdrWhiteNits: sdrWhiteNits));
            LogService.Info("MainWindow",
                $"预览帧来源={(hdrFrame ? (hdrDesktopPixels is not null ? "HDR(Float16)" : "HDR(Float16·共享槽内)") : "SDR(BGRA→scRGB)")} " +
                $"HDR输出={sysHdrNow} SDR白点={sdrWhiteNits}nits " +
                $"呈现缩放={(hdrFrame ? "n/a(OS 抬)"
                    : sysHdrNow && sdrWhiteNits > 0 ? $"{sdrWhiteNits / 80f:0.###}" : "1(不乘)")}",
                LogCategory.Capture);
            if (presentFrame is null && pendingShared == 0)
            {
                // 两档帧都没有 ⇒ 不只是"这次没截成"，必须留痕（老代码在这里只改一句状态串，日志一个字没有）
                LogService.Warn("MainWindow", "预览无可用帧（HDR、共享槽与桌面像素均为空）⇒ 本次选区中止", LogCategory.Capture);
                SetStatus("❌ 桌面像素数据为空");
                return;
            }

            {
                StatusTxt.Text = LocaleManager.SelectionPreview;
                // 进程级共享 D3D11 设备（阶段 4）：与本进程其它预览窗共用一块设备，渲染段由窗口内的
                // 串行锁保护；仍与 WGC 的捕获设备分开（跨设备只走共享纹理句柄）。
                using var hdrWnd = new Services.HdrCaptureWindow();
                _activeHdrWindow = hdrWnd; // 注册：应用退出时强制关闭

                // ═══ 路线 B（2026-10-30）：预览直接采样 WGC 会话那块跨设备共享纹理 ═══
                // 原来整帧要先 float[]→half→暂存纹理→CopyResource（4K 一张 132MB 过一次 CPU + 一次显存写）。
                // 现在预览在自己的设备上 OpenSharedResource1 打开那块纹理直接当桌面 SRV 采样，
                // 着色器与取样坐标一字未动。
                // 槽是【捕获方法内部】冻的：它与上面交给保存链的 hdrDesktopPixels 是同一帧
                // （取槽就紧跟在那次取像素之后，会话侧还核了帧号）。尺寸必须等于这扇窗，否则不接。
                bool sharedAttached = false;
                if (sharedHandle != 0 && hdrFrame && displays.Count == 1)
                {
                    if (sharedW == vw && sharedH == vh)
                    {
                        // 交还挂在窗口生命周期上：Dispose 时发一次（Cancel/保存/初始化失败/异常都覆盖）。
                        // 兜底帧：路线 B-3 之后捕获侧不再预读整帧，共享纹理打不开时由渲染线程现取一份
                        //（仍是冻着的同一帧，候选路径不付这笔钱）。
                        hdrWnd.AttachSharedFrame(sharedHandle, sharedW, sharedH,
                            () => wgc.ReleaseSharedFrame(pendingSharedMonitor, true),
                            () => wgc.ReadSharedRegion(pendingSharedMonitor, true, sharedHandle,
                                0, 0, sharedW, sharedH));
                        pendingShared = 0;   // 所有权已交给窗口，finally 不再交还
                        sharedAttached = true;
                        LogService.Info("MainWindow",
                            $"预览走 GPU 共享槽: {sharedW}x{sharedH}（整帧不过 CPU，选区定了只回读那一块）", LogCategory.Capture);
                    }
                    else
                    {
                        // 槽尺寸与窗口不符（单屏下本不可达，留着是为了别退化成黑屏）：
                        // B-3 之后捕获侧不再预读整帧，这里只能用 SDR 帧铺桌面，本次保存也就走 SDR。
                        // SDR 像素本身也可能只在槽里 —— 这时整帧回读一次（正常路径不走这里，
                        // 只有"槽对不上窗口"这档才付这笔钱），读完当场交还。
                        var sdrFull = desktopPixels;
                        if (sdrFull is null && pendingSdrShared != 0)
                        {
                            sdrFull = wgc.ReadSharedRegionSdr(pendingSdrSharedMonitor, pendingSdrShared,
                                0, 0, sdrSharedW, sdrSharedH);
                            try { wgc.ReleaseSharedFrame(pendingSdrSharedMonitor, false); } catch { }
                            pendingSdrShared = 0;
                        }
                        if (sdrFull is not null)
                        {
                            presentFrame = await Task.Run(() => TrueToneCap.Core.PixelOps.BgraToScrgbForDisplay(
                                sdrFull, hdrW, hdrH, hdrOutputActive: sysHdrNow, sdrWhiteNits: sdrWhiteNits));
                            LogService.Warn("MainWindow",
                                $"预览未走共享槽（槽 {sharedW}x{sharedH} ≠ 窗口 {vw}x{vh}）⇒ 退回 SDR 帧预览", LogCategory.Capture);
                        }
                        else
                            LogService.Warn("MainWindow",
                                $"预览未走共享槽（槽 {sharedW}x{sharedH} ≠ 窗口 {vw}x{vh}）且 SDR 帧取不到 ⇒ 本次预览无桌面画面", LogCategory.Capture);
                    }
                }

                LogService.Info("MainWindow", "预览窗口初始化...");
                bool initOk = hdrWnd.Initialize(vx, vy, vw, vh);
                LogService.Info("MainWindow", $"预览窗口初始化 {(initOk ? "成功" : $"失败: {hdrWnd.LastError}")}");

                if (initOk)
                {
                    // 共享槽已挂上时没有 CPU 帧可喂（路线 B-3 不再预读整帧）；打不开时由窗口自己现取
                    if (presentFrame is not null) hdrWnd.LoadFrame(presentFrame, hdrW, hdrH);
                    hdrWnd.Render();

                    // 等待用户操作
                    var tcs = new TaskCompletionSource<(MainToolbarAction action, int x, int y, int w, int h)>();
                    hdrWnd.ActionCompleted += (action, ax, ay, aw, ah) =>
                        tcs.TrySetResult((action, ax, ay, aw, ah));
                    var (action, rx, ry, rw, rh) = await tcs.Task;
                    _activeHdrWindow = null; // 窗口已完成动作并关闭

                    if (action == MainToolbarAction.Cancel)
                    {
                        if (!_isExiting)
                            DispatcherQueue.TryEnqueue(() => StatusTxt.Text = LocaleManager.Ready);
                        return;
                    }

                    // 从 HDR 帧取选区：有 CPU 帧（非共享路）就裁；共享路只从冻结槽回读这一块（路线 B-3）。
                    // 回读必须排在这里、窗口 Dispose 之前 —— 窗口一关就把槽交还，下一帧就会覆写它。
                    // 2026-12-05 O8：Save+HDR+无标注的格子，回读完成后直接在同一个工作线程启动 HDR 编码，
                    // 不再等 UI 续体（实测 UI 续体可延迟 9～30ms，编码启动被它压在后面）。
                    EncodingUiState? earlySaveUi = null;
                    ColorDecision? earlySaveDecision = null;
                    if (action == MainToolbarAction.Save && hdrDesktopPixels is null && sharedAttached
                        && hdrWnd.AnnoManager.LayerCount == 0)
                    {
                        earlySaveUi = CaptureEncodingUiState();
                        earlySaveDecision = ColorDecision.BuildForRegion(
                            displays, rx, ry, rw, rh, earlySaveUi.ColorSpaceTag, earlySaveUi.HdrEnabled,
                            earlySaveUi.Settings.AcmeDetected, earlySaveUi.Format);
                    }
                    float[]? hdrRegion;
                    Task? earlySaveTask = null;
                    if (hdrDesktopPixels is not null)
                        hdrRegion = ExtractHdrRegionFromDesktop(hdrDesktopPixels, hdrW, hdrH, vx, vy,
                            new RectInt32(rx, ry, rw, rh));
                    else if (sharedAttached)
                    {
                        // ═══ 2026-11-11 性能审计 #2：回读外移到线程池 ═══
                        // 本续体在 UI 线程；同步回读（最长 500ms GPU 锁等待 + 4K 全屏 132MB float
                        // 转换）期间状态栏/托盘/热键全部冻结。此刻槽已冻结、窗口未关、_isCapturing
                        // 仍持有，在线程池执行语义不变；await 完续体回 UI 线程。
                        var hdrReadResult = await Task.Run(async () =>
                        {
                            var swR = System.Diagnostics.Stopwatch.StartNew();
                            var region = wgc.ReadSharedRegion(pendingSharedMonitor, true, sharedHandle,
                                rx - vx, ry - vy, rw, rh);
                            if (region is null)
                                LogService.Warn("MainWindow",
                                    $"选区回读失败 ({rx - vx},{ry - vy} {rw}x{rh}) ⇒ 本次只能退回 SDR 像素", LogCategory.Capture);
                            else
                                LogService.Info("MainWindow",
                                    $"选区回读 {rw}x{rh}@{rx - vx},{ry - vy} {swR.ElapsedMilliseconds}ms", LogCategory.Capture);
                            // 只启动、不在此等待：编码继续在工作线程跑，UI 续体回来时不必再排一次队。
                            Task? encode = null;
                            if (region is not null && earlySaveUi is not null && earlySaveDecision is not null)
                                encode = EncodeAndSaveHdrAsync(region, rw, rh, captureResult.IccProfile,
                                    earlySaveDecision, earlySaveUi);
                            return (region, encode);
                        });
                        hdrRegion = hdrReadResult.region;
                        earlySaveTask = hdrReadResult.encode;
                    }
                    else
                        hdrRegion = null;
                    bool hdrSavedInWorker = earlySaveTask is not null;
                    // SDR 腿同理：整帧在 CPU 里就裁；否则从 SDR 槽按矩形回读（槽与虚拟桌面同尺寸，
                    // 坐标减原点）。标注/复制/识字/翻译/贴图这些出口只吃这一份 —— 不许绕过它去拿别的像素。
                    // 2026-12-05：Save + HDR 区域可用 + 无标注层时，保存腿直接走 HDR，SDR 这份根本没人读；
                    // 不再为“可能用到”付一次 SDR 回读。其余动作/退回 SDR/有标注层时照旧读。
                    bool needSdrRegion = action != MainToolbarAction.Save
                        || hdrRegion is null
                        || hdrWnd.AnnoManager.LayerCount > 0;
                    byte[]? sdrRegion = null;
                    if (needSdrRegion)
                    {
                        if (desktopPixels is not null)
                            sdrRegion = ExtractRegionFromDesktop(desktopPixels, vw, vh, vx, vy,
                                new RectInt32(rx, ry, rw, rh));
                        else if (pendingSdrShared != 0)
                        {
                            var swS = System.Diagnostics.Stopwatch.StartNew();
                            // 2026-11-11 性能审计 #2：SDR 腿同样外移（与 float 腿同段、同理由）。
                            sdrRegion = await Task.Run(() => wgc.ReadSharedRegionSdr(pendingSdrSharedMonitor, pendingSdrShared,
                                rx - vx, ry - vy, rw, rh));
                            if (sdrRegion is null)
                                LogService.Warn("MainWindow",
                                    $"选区 SDR 回读失败 ({rx - vx},{ry - vy} {rw}x{rh}) ⇒ 标注/复制/识字这一路没有 SDR 源", LogCategory.Capture);
                            else
                                LogService.Info("MainWindow",
                                    $"选区 SDR 回读 {rw}x{rh}@{rx - vx},{ry - vy} {swS.ElapsedMilliseconds}ms", LogCategory.Capture);
                        }
                    }

                    // ═══ 2026-11-02（多屏同源 P0-3）：选区的色彩决定按【选区覆盖的屏】算 ═══
                    // 选区矩形 (rx,ry,rw,rh) 是虚拟桌面坐标（HdrCaptureWindow 上报时已加 _winX/_winY），
                    // displays 是本次启动时的逐屏枚举 —— 两者都在作用域里，这里只算一次给各出口共用。
                    // 实机复现（见 BuildForRegion 注释）：选区在 SDR 副屏、光标在 HDR 主屏时，
                    // 原先按光标屏建决定 ⇒ 副屏 SDR 内容被声明成 Rec.2020+PQ 假 HDR。
                    // ⚠ UI 快照必须在这里采：本方法从热键/UIA 触发起就没采过 ui（CaptureEncodingUiState
                    //   的既有调用点都在别的入口），而 BuildForRegion 要读用户下拉/HDR 开关/ACM。
                    EncodingUiState regionUi = earlySaveUi ?? CaptureEncodingUiState();
                    ColorDecision regionDecision = earlySaveDecision ?? ColorDecision.BuildForRegion(
                        displays, rx, ry, rw, rh, regionUi.ColorSpaceTag, regionUi.HdrEnabled,
                        regionUi.Settings.AcmeDetected, regionUi.Format);
                    LogService.Info("MainWindow",
                        $"选区决定(按覆盖屏): {regionDecision.Describe()} 覆盖矩形=({rx},{ry}) {rw}x{rh}");

                    switch (action)
                    {
                        case MainToolbarAction.Save:
                            LogService.Info("MainWindow", "HDR 选区保存");
                            // 2026-12-05 O8：回读工作线程已经用预采 UI 快照启动了同一条 HDR 编码，这里不再重入。
                            if (hdrSavedInWorker)
                                break;
                            // 2026-08-11 A方案: 窗口内联标注后, 有标注层时输出带标注的 SDR 图像
                            if (hdrWnd.AnnoManager.LayerCount == 0 && hdrRegion is not null)
                                // ═══ 2026-08-16 P1-3: 选区像素不带桌面纹理 (区域≠纹理内容) ═══
                                await EncodeAndSaveHdrAsync(hdrRegion, rw, rh, captureResult.IccProfile, regionDecision);
                            else if (await ComposeAnnotatedSdrAsync(hdrWnd, sdrRegion, rw, rh) is { } outPx1)
                                await EncodeAndSaveAsync(outPx1, rw, rh, null, regionDecision);
                            else ReportEmptyRegion(hdrWnd, action, rw, rh);
                            break;
                        case MainToolbarAction.Annotate:
                            // 2026-08-11 A方案: 标注已在窗口内内联完成, 此分支为兼容兜底
                            LogService.Info("MainWindow", "HDR 选区标注（窗口内联，兜底打开独立窗口）");
                            if (sdrRegion is not null)
                                OpenAnnotationWindow(sdrRegion, rw, rh, regionDecision);
                            else ReportEmptyRegion(hdrWnd, action, rw, rh);
                            break;
                        case MainToolbarAction.Copy:
                            LogService.Info("MainWindow", "HDR 选区复制到剪贴板");
                            if (await ComposeAnnotatedSdrAsync(hdrWnd, sdrRegion, rw, rh) is { } outPx2)
                                await EncodeAndCopyAsync(outPx2, rw, rh, null, regionDecision);
                            else ReportEmptyRegion(hdrWnd, action, rw, rh);
                            break;
                        case MainToolbarAction.Ocr:
                            LogService.Info("MainWindow", "HDR 选区 OCR 识别");
                            // 与保存/复制共用同一份合成结果：识字不许绕过标注去读原始桌面像素
                            if (await ComposeAnnotatedSdrAsync(hdrWnd, sdrRegion, rw, rh) is { } outPx3)
                                await CaptureAndOcrFromPixelsAsync(outPx3, rw, rh, regionDecision);
                            else ReportEmptyRegion(hdrWnd, action, rw, rh);
                            break;
                        case MainToolbarAction.Translate:
                            LogService.Info("MainWindow", "HDR 选区翻译");
                            if (await ComposeAnnotatedSdrAsync(hdrWnd, sdrRegion, rw, rh) is { } outPx4)
                                await CaptureAndTranslateFromPixelsAsync(outPx4, rw, rh, regionDecision);
                            else ReportEmptyRegion(hdrWnd, action, rw, rh);
                            break;
                        case MainToolbarAction.Qr:
                            // 与 SDR 选区的 Qr 分支同构：区域照常落盘+剪贴板，二维码窗口额外弹出；
                            // 解码/预览/落盘三个出口吃同一份合成像素，马赛克盖住的内容不漏。
                            LogService.Info("MainWindow", "HDR 选区二维码识别（区域照常落盘+剪贴板）");
                            if (await ComposeAnnotatedSdrAsync(hdrWnd, sdrRegion, rw, rh) is { } outPx5)
                            {
                                var qrSaveTask = EncodeAndSaveAsync(outPx5, rw, rh, null, regionDecision);
                                await CaptureAndQrFromPixelsAsync(outPx5, rw, rh);
                                await qrSaveTask;
                            }
                            else ReportEmptyRegion(hdrWnd, action, rw, rh);
                            break;
                        case MainToolbarAction.Pin:
                            // 贴图窗吃的是同一份合成像素（标注/马赛克不会被绕过）；
                            // 之后的保存/复制仍走主窗口的编码管线 ⇒ 格式/色域/质量与正常保存一致。
                            // 贴图后的保存/复制带着选区决定走（2026-11-02 多屏同源）：像素来源还是那块选区。
                            LogService.Info("MainWindow", "HDR 选区贴图");
                            if (await ComposeAnnotatedSdrAsync(hdrWnd, sdrRegion, rw, rh) is { } outPx6)
                                Services.PinWindow.Show(outPx6, rw, rh,
                                    (px, pw, ph) => EncodeAndSaveAsync(px, pw, ph, OutputFormat.PNG, regionDecision),
                                    (px, pw, ph) => EncodeAndSaveAsync(px, pw, ph, OutputFormat.AVIF, regionDecision),
                                    (px, pw, ph) => EncodeAndCopyAsync(px, pw, ph, null, regionDecision));
                            else ReportEmptyRegion(hdrWnd, action, rw, rh);
                            break;
                    }

                    // O8：保存编码已在回读工作线程启动；这里只等它结束，保证 finally 释放槽前编码已收尾。
                    if (earlySaveTask is not null)
                        await earlySaveTask;

                    if (MinimizeTrayChk.IsChecked == true
                        && action is MainToolbarAction.Save or MainToolbarAction.Copy)
                        DispatcherQueue.TryEnqueue(() => _trayIcon?.MinimizeToTray());

                    return;
                }
                // ═══ 预览窗建不起来 ⇒ 选区模式明确失败（2026-10-27 删掉 WinUI 兜底覆盖层）═══
                // 旧逻辑在这里悄悄换一张"长得不一样"的界面；那张界面在 SDR 帧上呈现成不透明页底色
                // （维护者实测「覆盖层完全灰色、没有桌面」），用户按了键却看不出自己已降级。
                // 现在只剩一张界面：建不起来就报失败，状态栏 + Toast + Error 日志三条都留痕。
                var failReason = (hdrWnd.LastError ?? "未知原因").Split('\n')[0].Trim();
                LogService.Error("MainWindow", $"预览窗初始化失败，选区模式中止：{failReason}", LogCategory.Capture);
                SetStatus("❌ " + LocaleManager.Tr("预览窗无法创建"));
                ToastService.ShowCaptureFailed($"{LocaleManager.Tr("预览窗无法创建")}：{failReason}");
                return;
            }
        }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                StatusTxt.Text = $"❌ {ex.Message}";
                ToastService.ShowCaptureFailed(ex.Message);
            });
        }
        finally
        {
            // 路线 B：没交接出去的共享槽在这里交还（认领了却提前 return 的每条路都走这里）
            if (pendingShared != 0)
            {
                try { _wgcService?.ReleaseSharedFrame(pendingSharedMonitor, true); } catch { }
                pendingShared = 0;
            }
            // SDR 槽同理：它从不交接（只在本方法里回读），所以每一次走到这里都该是 "0 或已在上面交还"，
            // 剩下这一笔兜的是"回读之前就 return/抛异常"的路 —— 槽不交还会一直冻着，下一帧都写不进去。
            if (pendingSdrShared != 0)
            {
                try { _wgcService?.ReleaseSharedFrame(pendingSdrSharedMonitor, false); } catch { }
                pendingSdrShared = 0;
            }
            // 预览窗无论成功/取消/失败/提前返回，都在这里释放防重入锁
            Interlocked.Exchange(ref _isCapturing, 0);
        }
    }

    private async Task CaptureAndOcrFromPixelsAsync(byte[] pixels, int w, int h,
        ColorDecision? regionDecision = null)
    {
        LogService.Info("MainWindow", $"OCR 识别启动: {w}x{h} 语言={_settings.OcrLanguage}");
        StatusTxt.Text = "📝 文字提取中...";
        try
        {
        // ═══ 2026-08-16 P2-13 修复: 后台初始化 ONNX 模型 (不阻塞 UI 线程) ═══
        // 启动时已 _ = Task.Run(Initialize), 此处等待其完成; Initialize 内部 _initialized
        // 短路, 重复调用无害。旧实现同步调用在 UI 线程加载模型 → 首次 OCR 明显卡顿。
        await Task.Run(() =>
        {
            // 模型目录必须与启动期那两处走同一个解析函数：Initialize 只会生效一次，
            // 谁先跑就用谁的目录。原先这里硬编码 %LOCALAPPDATA%\TrueToneCap\onnx_models
            // ——那既不是发布路径(data\Models)也不是 Debug 路径(Models)，干净安装的机器上
            // 该目录是空的 ⇒ 这次调用一旦抢在启动初始化之前，ONNX 两档全部注册失败，
            // 只剩中文很弱的 Windows OCR，而且用户看不出自己降级了。
            MultiOcrService.Initialize(OnnxOcrEngine.ResolveModelDir());
        });
        LogService.Info("MainWindow", "OCR 引擎已就绪");

        var ocrLang = _settings.OcrLanguage;
        var result = await MultiOcrService.RecognizeAsync(pixels, w, h, string.IsNullOrEmpty(ocrLang) ? null : ocrLang);

        if (!string.IsNullOrEmpty(result.Error))
        { LogService.Warn("MainWindow", $"OCR 识别错误: {result.Error}"); StatusTxt.Text = $"❌ OCR: {result.Error}"; return; }
        if (string.IsNullOrWhiteSpace(result.Text) || (result.Lines is null or { Count: 0 }))
        { LogService.Info("MainWindow", "OCR 未检测到文字"); StatusTxt.Text = "📝 未检测到文字"; return; }

        DispatcherQueue.TryEnqueue(() =>
        {
            // 回调体【不在】上面那个 try/catch 里 —— 那个只包住"入队"这个动作。
            // 2026-10-21 的崩溃就是这么走的：开窗异常从这里逃出去 → 没人接 → 升级成原生 fail-fast，
            // 托管侧连一行日志都没有（台账 §70）。这里接住它，至少让失败可见。
            try
            {
                OpenOcrPreviewWindow(pixels, w, h, result, autoTranslate: false, regionDecision);
                StatusTxt.Text = "📝 已打开文字预览窗口";
            }
            catch (Exception ex)
            { LogService.Error("MainWindow", $"打开文字预览窗失败: {ex.Message}", ex); StatusTxt.Text = $"❌ {ex.Message}"; }
        });
        }
        catch (Exception ex) { LogService.Error("MainWindow", $"OCR 失败: {ex.Message}", ex); StatusTxt.Text = $"❌ {ex.Message}"; }
    }

    private async Task CaptureAndTranslateFromPixelsAsync(byte[] pixels, int w, int h,
        ColorDecision? regionDecision = null)
    {
        LogService.Info("MainWindow", $"翻译启动: {w}x{h} 语言={_settings.OcrLanguage}");
        StatusTxt.Text = "🌐 识别并翻译中...";
        try
        {
        // ═══ 2026-08-16 P2-13 修复: 后台初始化 ONNX 模型 (不阻塞 UI 线程) ═══
        await Task.Run(() =>
        {
            // 模型目录必须与启动期那两处走同一个解析函数：Initialize 只会生效一次，
            // 谁先跑就用谁的目录。原先这里硬编码 %LOCALAPPDATA%\TrueToneCap\onnx_models
            // ——那既不是发布路径(data\Models)也不是 Debug 路径(Models)，干净安装的机器上
            // 该目录是空的 ⇒ 这次调用一旦抢在启动初始化之前，ONNX 两档全部注册失败，
            // 只剩中文很弱的 Windows OCR，而且用户看不出自己降级了。
            MultiOcrService.Initialize(OnnxOcrEngine.ResolveModelDir());
        });
        LogService.Info("MainWindow", "OCR 引擎已就绪(翻译)");

        var ocrLang = _settings.OcrLanguage;
        var ocrResult = await MultiOcrService.RecognizeAsync(pixels, w, h, string.IsNullOrEmpty(ocrLang) ? null : ocrLang);

        if (!string.IsNullOrEmpty(ocrResult.Error) || string.IsNullOrWhiteSpace(ocrResult.Text) || (ocrResult.Lines is null or { Count: 0 }))
        {
            LogService.Warn("MainWindow", string.IsNullOrEmpty(ocrResult.Error) ? "OCR 未检测到文字" : $"OCR 错误: {ocrResult.Error}");
            StatusTxt.Text = string.IsNullOrEmpty(ocrResult.Error) ? "📝 未检测到文字" : $"❌ {ocrResult.Error}";
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            // 与识字那路同一条纪律：回调体不受外层 try/catch 保护，逃出去就是原生 fail-fast（台账 §70）。
            try
            {
                OpenOcrPreviewWindow(pixels, w, h, ocrResult, autoTranslate: true, regionDecision);
                StatusTxt.Text = "🌐 已打开翻译预览窗口";
            }
            catch (Exception ex)
            { LogService.Error("MainWindow", $"打开翻译预览窗失败: {ex.Message}", ex); StatusTxt.Text = $"❌ {ex.Message}"; }
        });
        }
        catch (Exception ex) { LogService.Error("MainWindow", $"翻译识别失败: {ex.Message}", ex); StatusTxt.Text = $"❌ {ex.Message}"; }
    }

    /// <summary>打开 OCR/翻译独立预览窗口（截图 + 文字点对点覆盖）。
    /// <para>2026-11-02（多屏同源 P0-3）：像素来自选区 ⇒ regionDecision 随链传递，
    /// 预览窗里的"另存为"按选区覆盖屏算声明，不退回光标屏。</para></summary>
    private void OpenOcrPreviewWindow(byte[] pixels, int w, int h, OcrResult ocr, bool autoTranslate,
        ColorDecision? regionDecision = null)
    {
        var cfg = new LlmConfig
        {
            UseCustomLlm = _settings.UseCustomLlm,
            ApiEndpoint = _settings.LlmEndpoint,
            ApiType = _settings.LlmApiType,
            ApiKey = _settings.LlmApiKey,
            ModelName = _settings.LlmModel,
            SystemPrompt = _settings.LlmSystemPrompt,
            TargetLanguage = _settings.TargetLanguage,
            // ═══ 2026-09-15 修复：有道凭据从未注入 ═══
            // LlmConfig 本就有这两个属性（TranslationService.cs:413/416），但构造时从未赋值
            // ⇒ TranslationService.cs:88 的判空【必然成立】⇒ 有道后端永不执行：
            // 用户填了 AppKey/AppSecret 也毫无作用，还被静默降级到 Google，界面无任何提示。
            YoudaoAppKey = _settings.YoudaoAppKey,
            YoudaoAppSecret = _settings.YoudaoAppSecret,
            // Google 的非官方端点默认不启用（ToS + 不外发 OCR 原文），仅当用户在设置里勾选
            AllowUnofficialTranslateEndpoints = _settings.AllowUnofficialTranslateEndpoints,
            // 视觉模式：整图直传给支持图片的端点，不经 OCR 文本（实现在
            // TranslationService.TranslateImageWithVisionAsync —— 这条曾经是零实现的死开关）
            UseVision = _settings.TranslationMode == "Vision",
            // 离线模式（2026-11-11 离线翻译包方案）：本地 Argos 模型，文本不出本机。
            // 源语言提示用 OCR 语言设置（"zh-en" 混合等形态由 NormalizeLang 归一）。
            UseOfflineArgos = _settings.TranslationMode == "Offline",
            OfflineSourceLangHint = _settings.OcrLanguage
        };
        var win = new OcrPreviewWindow(pixels, w, h, ocr, cfg, autoTranslate)
        {
            // 预览窗口的复制/翻译/保存是各自独立的 UI 根 ⇒ 把这一拍的 ID 交下去，让它们续到同一条时间线
            CaptureOpId = _captureOpId,
            SaveHandler = async (pixels, w, h) =>
            {
                await EncodeAndSaveAsync(pixels, w, h, null, regionDecision);
            }
        };
        // ═══ 2026-08-16 P3-20 修复: 登记 OCR 预览窗口, 应用退出时强制关闭 ═══
        // OcrPreviewWindow 与 AnnotationWindow 同属预览窗口族, 用独立字段跟踪。
        _activeOcrPreview = win;
        win.Closed += (_, _) => { if (ReferenceEquals(_activeOcrPreview, win)) _activeOcrPreview = null; };
        win.Activate();
    }

    // ── 二维码识别（2026-10-26）──

    private async Task CaptureAndQrFromPixelsAsync(byte[] pixels, int w, int h)
    {
        // ⚠ 日志纪律与 OCR 同一条：只记尺寸/数量，payload 文本禁止落日志（PRIVACY.md 口径）。
        LogService.Info("MainWindow", $"二维码识别启动: {w}x{h}");
        StatusTxt.Text = "🔎 二维码识别中...";
        try
        {
            var report = await Task.Run(() => TrueToneCap.Core.Services.QrDecodeService.Decode(pixels, w, h));

            if (!report.Any)
            {
                LogService.Info("MainWindow", "二维码未检测到");
                StatusTxt.Text = "🔎 未检测到二维码";
                return;
            }
            LogService.Info("MainWindow", $"二维码解码完成: {report.Payloads.Count} 个");

            DispatcherQueue.TryEnqueue(() =>
            {
                // 与识字/翻译同一条纪律：回调体不受外层 try/catch 保护，逃出去就是原生 fail-fast（台账 §70）。
                try
                {
                    OpenQrResultWindow(pixels, w, h, report);
                    StatusTxt.Text = "🔎 已打开二维码窗口";
                }
                catch (Exception ex)
                { LogService.Error("MainWindow", $"打开二维码窗失败: {ex.Message}", ex); StatusTxt.Text = $"❌ {ex.Message}"; }
            });
        }
        catch (Exception ex) { LogService.Error("MainWindow", $"二维码识别失败: {ex.Message}", ex); StatusTxt.Text = $"❌ {ex.Message}"; }
    }

    /// <summary>打开二维码结果窗口（截图区域 + 载荷明文列表）。</summary>
    private void OpenQrResultWindow(byte[] pixels, int w, int h, TrueToneCap.Core.Services.QrScanReport report)
    {
        var win = new QrResultWindow(pixels, w, h, report)
        {
            // 同 OCR 预览窗：把这一拍的 ID 交下去，复制/打开动作续到同一条时间线
            CaptureOpId = _captureOpId,
        };
        // 登记 → 退出时强制关闭（与 _activeOcrPreview 同一套纪律）
        _activeQrWindow = win;
        win.Closed += (_, _) => { if (ReferenceEquals(_activeQrWindow, win)) _activeQrWindow = null; };
        win.Activate();
    }

    // ── 截图按钮（选区模式） ──

    private void OnCaptureBtn(object sender, RoutedEventArgs e) => StartSelectionCapture();


    /// <summary>编码所需的 UI 状态快照。
    /// <para>
    /// ⚠ 必须在 UI 线程构造（见 <see cref="CaptureEncodingUiState"/>）。
    /// </para>
    /// <para>
    /// 背景：此前后台编码线程直接读取 ComboBox / ToggleSwitch / Slider 等 WinUI 控件。
    /// 跨线程访问 WinUI 依赖属性会抛异常，而 <c>GetSelectedColorSpaceTag()</c> 内的空
    /// <c>catch {}</c> 把异常吞掉后静默返回 "System" —— 用户选了 Display P3 / BT.2020，
    /// 无感截图却输出 System 色域，且界面无任何提示。ICC 烘焙同理被静默关闭。
    /// 改为在 UI 线程一次性快照取值，后台线程只读取不可变快照。
    /// </para>
    /// </summary>
    private sealed record EncodingUiState(
        OutputFormat Format,
        bool HdrEnabled,
        string ColorSpaceTag,
        bool AvifPngSuffix,
        bool JxlPngSuffix,
        // 按下那一刻的整份设置快照：管线要从中读每格式位深/色度/编码器选择，
        // 不得回落到活的 SettingsService.Current（见 AppSettingsData.Snapshot 的说明）。
        // ⚠ 这里【不再】单列一个从 AvifCodecCbo 解析的 AvifEncoderKind —— 它曾只进日志、
        //   从不参与编码，等于"编码器选择"同时存在两个事实源（控件 / settings.AvifEncoder）。
        //   现已统一由管线从本快照的 Settings.AvifEncoder 解析（§26.4 P1）。
        // ⚠ 这里【不再】单列质量滑块值（2026-11-06 单一事实源收口）—— 旧字段 Quality 曾被
        //   BuildEncodingSettings 无条件覆盖进编码设置（"滑块值 = 第二事实源"）。滑块是全局
        //   单值、随格式换区间，与每格式独立质量字段不同步的时刻（贴图窗 forceFormat
        //   "保存为 AVIF"但当前格式是 WebP）会把 WebP 区间的滑块值灌进 AVIF 的 CRF ——
        //   量纲错位。质量的唯一来源 = 管线 GetPerFormatQuality（ui.Settings.GetQuality(format)），
        //   滑块只经 OnQualityChanged → SetQuality 写每格式字段，不再直接进编码快照。
        AppSettingsData Settings);

    /// <summary>
    /// 当前该编成哪个格式：<b>唯一</b>把"下拉选择 + 增益图开关"翻译成 <see cref="OutputFormat"/> 的地方。
    /// <para>JPEG LI 且增益图开关打开 ⇒ 内部仍走 <see cref="OutputFormat.JPEG_GAINMAP"/> 那条编码路径
    /// （base JPEG + 增益图、扩展名 .jpg、强制 HDR）。翻译只允许发生在本函数：
    /// 若日志、快照、面板各自再判一次开关，就会出现"界面显示 JPEG LI、实际按 GainMap 编"这类对不上账。</para>
    /// </summary>
    private OutputFormat CurrentFormat()
    {
        var f = _formats[Math.Clamp(FormatCbo.SelectedIndex, 0, _formats.Count - 1)];
        return f == OutputFormat.JPEG_LI && _settings.GainMapEnabled
            ? OutputFormat.JPEG_GAINMAP : f;
    }

    /// <summary>
    /// 格式下拉的<b>唯一</b>构建口：项序、项数、标签全在这里决定一次；
    /// 构造期与 <c>ApplyLocale()</c> 走的是同一个函数 ⇒ 两条路不可能给出两份清单。
    /// <para>为什么要有它（2026-09-26，交接 §54.1）：本地化过去自己抄了一份 7 项标签数组去
    /// 覆盖 <c>ItemsSource</c>，而编码侧按 <c>_formats</c> 解释索引。摘掉增益图那一项之后
    /// 整列错位，且这条数组在构造期末尾就执行一次 —— 每个用户每次开机看到的都是错标签。</para>
    /// </summary>
    private void RebuildFormatCombo()
    {
        // ⚠ 换 ItemsSource 会把 SelectedIndex 打回 -1（WinUI 的行为），而本函数每次
        //    ApplyLocale() 都会跑一次 —— 构造期它排在 ApplySettingsToUI()【之后】，
        //    于是"刚按设置选好的格式"被抹成空白：2026-09-26 用户报的"默认选项缺失"就是这个。
        //    所以选中项必须由本函数自己取回来，不能指望调用顺序。
        int keep = FormatCbo.SelectedIndex;
        // 中间态（SelectedIndex=-1）不许被当成用户选择写进盘 —— 判据在 OnFormatChanged。
        _formatComboRebuilding = true;
        try
        {
            FormatCbo.ItemsSource = _formats
                .Select(f => LocaleManager.GetFormatLabel(f))
                .ToList();
            // keep<0 的回落必须取 _settings.FormatIndex，不能取 DefaultIndex：
            // 构造期第一次调用（LoadSettings 之前）控件尚未实化，SelectedIndex 就是 -1，
            // 那时盘上读进来的用户选择还在 _settings 里 ⇒ 拿 DefaultIndex 会把它抹成 PNG；
            // 而下面这一次赋值会触发 OnFormatChanged（此刻 _uiReady 已是 true）。
            // 2026-10-01 的教训是"界面显示 PNG 之外还连带把 FormatIndex 改掉并写盘"，回落取值
            // 修的是那一半；2026-10-31 补的是另一半 —— 事件本身在重建期内不许落盘（见 OnFormatChanged）。
            FormatCbo.SelectedIndex = Math.Clamp(
                keep < 0 ? _settings.FormatIndex : keep, 0, FormatOrder.MaxIndex);
        }
        finally
        {
            // 必须 finally 放：中途抛异常却把闩锁留着，之后所有真实的用户选择都不会再落盘，
            // 而那表现与"实时保存坏了"完全一样、日志里一个字都不写。
            _formatComboRebuilding = false;
        }
        CheckFormatComboContract();
    }

    /// <summary>
    /// 显示层 ↔ 编码层 ↔ 持久化契约的<b>三方一致性自检</b>。
    /// <para>只在运行时兜底，<b>不静默修复</b>：不一致就往默认日志档留一条 Error（带两边实际读数），
    /// 因为"悄悄改回来"正是这类缺陷能活很多轮的原因 —— 界面上后来是对的，日志里没人看。</para>
    /// <para>三格里第 ②③ 格与 UI 实化时机无关，构造期就能判；第 ① 格要等 <c>Items</c> 真的生成，
    /// 未实化（Count 为 0）时跳过而不报错 —— 否则这个自检自己就是个假红灯源。</para>
    /// </summary>
    private void CheckFormatComboContract()
    {
        // ② App 的项序必须逐项等于 Core 的顺序表：这两张表一个是界面、一个是 FormatIndex 的
        //    持久化契约，谁漂了都会在老配置上"静默指向别的格式"（§52 已经栽过一次）。
        if (_formats.Count != FormatOrder.UiFormats.Length)
            LogService.Error("MainWindow",
                $"界面格式数 {_formats.Count} 与 Core FormatOrder.UiFormats "
                + $"{FormatOrder.UiFormats.Length} 不一致 ⇒ FormatIndex 的解释已开始分叉");
        else
            for (int i = 0; i < _formats.Count; i++)
                if (_formats[i] != FormatOrder.UiFormats[i])
                    LogService.Error("MainWindow",
                        $"格式表第 {i} 项分叉：界面是 {_formats[i]}、Core 契约是 {FormatOrder.UiFormats[i]}"
                        + $" ⇒ 老配置存的 FormatIndex={_settings.FormatIndex} 会按另一张表解释");

        // ③ 配置里的索引落到两张表上必须给出同一个格式（LoadSettings 之后才有意义）
        var byIndex = FormatOrder.FormatAt(_settings.FormatIndex);
        var byList = _formats[Math.Clamp(FormatCbo.SelectedIndex, 0, _formats.Count - 1)];
        if (FormatCbo.SelectedIndex >= 0 && byList != byIndex && !(byList == OutputFormat.JPEG_LI && _settings.GainMapEnabled))
            LogService.Error("MainWindow",
                $"FormatIndex={_settings.FormatIndex} 按 Core 契约是 {byIndex}、按下拉选中项却是 {byList}"
                + "（增益图开关打开时 JPEG 这一格会翻译成增益图，属预期，不报）");

        // ① 显示项与 `_formats` 逐项对得上（抓"又冒出一份清单"）
        var items = FormatCbo.Items;
        if (items.Count == 0) return;             // 未实化：不据此报错
        if (items.Count != _formats.Count)
        {
            LogService.Error("MainWindow",
                $"格式下拉项数 {items.Count} 与编码侧 {_formats.Count} 不一致（{string.Join("/", _formats)}）"
                + " ⇒ 选中项会被解释成别的格式，检查 RebuildFormatCombo 的调用点");
            return;
        }
        for (int i = 0; i < _formats.Count; i++)
        {
            var shown = items[i] as string;
            var want = LocaleManager.GetFormatLabel(_formats[i]);
            if (shown == want) continue;
            LogService.Error("MainWindow",
                $"格式下拉第 {i} 项错位：显示「{shown}」、应为「{want}」（该位置编码为 {_formats[i]}）"
                + " ⇒ 有第二份格式清单冒出来了");
        }
    }

    /// <summary>在 UI 线程采集当前编码相关的 UI 状态。仅供 UI 线程调用。</summary>
    private EncodingUiState CaptureEncodingUiState() => new(
        Format: CurrentFormat(),
        // 增益图态必然出 HDR：开关就是"HDR 的 JPEG 载体"，与面板上把 HDR 置灰强制打开是同一口径，
        // 在这里再兜一次，避免任何没走 UI 那条路径的入口（粘贴/剪贴板另存）漏掉。
        HdrEnabled: (HdrSwitch.IsOn && HdrSwitch.IsEnabled) || CurrentFormat() == OutputFormat.JPEG_GAINMAP,
        ColorSpaceTag: GetSelectedColorSpaceTag(),

        AvifPngSuffix: AvifPngSuffixChk.IsChecked == true,
        JxlPngSuffix: JxlPngSuffixChk.IsChecked == true,
        Settings: _settings.Snapshot());

    /// <summary>构建编码设置（委托给 CapturePipelineService，减少重复逻辑）。
    /// <para><paramref name="ui"/> 必须是 UI 线程采集的快照（见 <see cref="CaptureEncodingUiState"/>）；
    /// 本方法可能运行在后台编码线程，不得直接访问任何 WinUI 控件。</para></summary>
    /// <summary>
    /// 为<b>没有</b> <see cref="CaptureResult"/> 的入口（粘贴/预览/剪贴板另存）按光标屏构造色彩决定。
    /// <para>有捕获结果的入口一律走 <see cref="DecisionFor"/>，用被截那块屏 —— 光标屏顶替源屏是
    /// 2026-09-22 审查轮记在案的缺口（交接 §41.4）。这里保留光标语义只是因为这些入口本来就没有源屏概念，
    /// 且它与"用户正在看哪块屏"在这些场景下确实同义。全窗口只有这一处猜光标屏。</para>
    /// </summary>
    private ColorDecision DecisionForCursorScreen(EncodingUiState ui, bool hdrOutput)
        => DecisionForDisplay(null, ui, hdrOutput, ui.Format);

    /// <summary>色彩决定按<b>给定的那块屏</b>算一次；<paramref name="source"/> 为 null 才退回光标屏。
    /// <para>像素在进程外绕了一圈回来的入口（VS-Cap 侧车）手里可能带着源屏（截图路），也可能真没有
    /// （剪贴板贴图路）。两条路必须共用同一个 <c>Build</c> 调用点，且 <paramref name="format"/> 由调用方给
    /// —— 侧车工具栏点名要 PNG/AVIF，跟 <c>ui.Format</c> 不是一回事，用后者会让决定与容器不同源。</para></summary>
    private ColorDecision DecisionForDisplay(DisplayInfo? source, EncodingUiState ui, bool hdrOutput, OutputFormat format)
        => ColorDecision.Build(
            source ?? DisplayEnumerator.FindDisplayByMonitor(DisplayEnumerator.GetMonitorUnderCursor()),
            ui.ColorSpaceTag, hdrOutput, ui.Settings.AcmeDetected, format);

    /// <summary>有捕获结果时：色彩决定按<b>被截那块屏</b>算一次，像素路与声明路共用同一份。
    /// <para><paramref name="format"/> 是本次要落盘的那个格式，必须由调用方给：JPEG 家族 / WebP
    /// 的"默认档 = Rec.709"是<b>格式口径</b>（Core 的 <c>ColorDecision.DefaultsToRec709</c>），
    /// 与源屏证据无关。每个调用点手里的 <c>format</c> 都是同一个 <c>ui.Format</c> 快照 ——
    /// 也正是随后 BuildEncodingSettings 收下的那一个 ⇒ 决定与容器同源。</para></summary>
    private static ColorDecision DecisionFor(CaptureResult captureResult, string? tag, bool hdrOutput,
        bool acm, OutputFormat format)
        => ColorDecision.Build(captureResult.SourceDisplay, tag, hdrOutput, acm, format);

    private EncodingSettings BuildEncodingSettings(OutputFormat format, bool hdrOutput, ImageMetadata? meta,
        EncodingUiState ui, ColorDecision? decision = null)
    {
        // ⚠ 位深/色度/AVIF 编码器选择/每格式质量等参数由管线从【快照】里读，不能再给它活的设置对象：
        //   本方法常在后台编码线程执行，而 UI 事件会在这一秒内就地改写字段（原实现正是如此）。
        var settings = AppServices.Pipeline.BuildEncodingSettings(
            format, hdrOutput, meta, ui.Settings, ui.ColorSpaceTag, ui.Settings.AcmeDetected, decision);
        // 覆盖 UI 特有的设置（全部取自快照，不读控件）
        // ═══ 2026-11-06 单一事实源收口：质量不再在此覆盖 ═══
        // 原实现 `settings.Quality = ui.Quality;` 把滑块当前值无条件灌回编码设置（二源覆盖）：
        // 滑块随格式换区间、每格式质量是独立持久化字段，二者不同步的时刻（贴图窗 forceFormat
        // "保存为 AVIF"但当前格式是 WebP）就是量纲错位 —— WebP 区间 50-100 灌进 AVIF 的 CRF
        // 0-63 ⇒ -q 0~20 极差画质；JPEG LI 区间 0.5-3.0 灌进 WebP ⇒ -q 0~3 全糊
        // （2026-11-06 质量链路实证报告 裁决②/§1.3）。管线 BuildEncodingSettings 已按
        // ui.Settings.GetQuality(format)（GetPerFormatQuality）取好【本次落盘格式】的每格式
        // 质量 —— 本方法的 format 实参恒为 ui.Format（forceFormat 已在采集后改写快照的
        // Format），删掉覆盖即收口：质量唯一来源 = GetQuality 表（与 OnQualityChanged →
        // SetQuality 同一张键）。常规时刻（滑块与字段同步）行为逐值不变；仅 forceFormat /
        // 越界回落时刻被修正，且 Pipeline 与 MainWindow 两行质量日志从此恒一致。
        LogService.Info("MainWindow",
            $"BuildEncodingSettings: 质量={settings.Quality:F2} 色域={ui.ColorSpaceTag} AVIF编码器={settings.AvifEncoderKind}");
        settings.AvifPngSuffix = ui.AvifPngSuffix;
        settings.JxlPngSuffix = ui.JxlPngSuffix;
        return settings;
    }

    // ── 快捷键录制 ──

    private bool _uiReady; // InitializeComponent 完成后才响应 UI 事件
    
    // ═══ WCAG 2.1 AA: Apply accessibility properties to all controls (2026-11-08) ═══
    private void ApplyAccessibilityProperties(FrameworkElement? rootElement)
    {
        if (rootElement is null) return;
        
        try
        {
            // Recursively apply automation properties to all elements in the tree
            ApplyToElement(rootElement);
            
            LogService.Debug("Accessibility", "✓ WCAG 2.1 AA properties applied to MainWindow");
        }
        catch (Exception ex)
        {
            LogService.Warn("Accessibility", $"Failed to apply accessibility properties: {ex.Message}");
        }
    }
    
    private void ApplyToElement(UIElement element)
    {
        if (element is FrameworkElement fe && !string.IsNullOrEmpty(fe.Name))
        {
            // Apply accessibility mappings by control ID
            Services.AccessibilityMapper.ApplyToControl(element);
        }
        
        // Recurse into children
        if (element is DependencyObject obj && VisualTreeHelper.GetChildrenCount(obj) > 0)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(obj); i++)
            {
                var child = VisualTreeHelper.GetChild(obj, i);
                if (child is UIElement childElement)
                    ApplyToElement(childElement);
            }
        }
    }
    // =======================================================================

    /// <summary>
    /// 质量面板正在被<b>程序</b>刷新（启动、切格式、切 HDR、切编码器）。
    /// <para>为什么必须有它：<c>RangeBase</c> 在赋 <c>Minimum</c>/<c>Maximum</c> 时会就地钳制
    /// <c>Value</c> 并抛 <c>ValueChanged</c>，而 <c>OnQualityChanged</c> 把每一次 ValueChanged
    /// 都当成"用户拖了滑块"去写 <c>_settings.SetQuality(...)</c>。于是
    /// <c>UpdateQualityPanelCore</c> 后半段"从 _settings 读回用户值"（<c>GetQuality</c>）
    /// 读到的已经是它自己前半段写进去的钳制结果 —— 实机：存 <c>QualityGainMap=2.0</c>
    /// （区间 0.5–3.0 的中段，既非端点也越界），启动后界面与文件双双变成 0.5。
    /// 一个方法的前半段把自己的输入改掉了，这正是"靠调用顺序才正确"的那类隐性耦合。</para>
    /// <para>与 <c>_avifOptionsUpdating</c> 同一手法：只挡程序赋值，用户拖动时该标志恒为 false。</para>
    /// </summary>
    private bool _qualityPanelUpdating;

    /// <summary>格式下拉正在重建 —— 期间 <c>SelectedIndex</c> 会短暂变成 -1（换 ItemsSource 的
    /// WinUI 行为），那道中间态不能被 <see cref="OnFormatChanged"/> 当成用户选择写进设置。
    /// 形状照 <see cref="_qualityPanelUpdating"/>：程序性刷新只拦持久化，不拦界面刷新。</summary>
    private bool _formatComboRebuilding;
    // 程序性置位 HDR 开关时置真：Toggled 在程序赋值时也会触发，不挡就会把 UI 约束写成用户偏好。
    private bool _hdrSwitchUpdating;

    private void OnOcrEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return; // XAML 初始化期间忽略
        var tag = (OcrEngineCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "OnnxGpu";
        _settings.OcrEngineMode = tag;

        // 直接设置选中的引擎，无自动降级
        if (Enum.TryParse<OcrEngineType>(tag, out var engineType))
        {
            MultiOcrService.SelectedEngineType = engineType;
        }

        // 切换引擎 → 刷新语言列表并重置为默认语言
        PopulateOcrLanguages();
        UpdateOcrLanguageVisibility(engineType);
        UpdateOcrEngineStatus();
        try { SaveSettingsQuiet(); } catch { }
    }

    // 注: UpdateOcrLanguageVisibility 已迁移至 MainWindow.OcrSettings.cs

    private void OnCategoryChanged(Microsoft.UI.Xaml.Controls.NavigationView sender, Microsoft.UI.Xaml.Controls.NavigationViewSelectionChangedEventArgs args)
    {
        if (!_uiReady) return;
        var tag = (args.SelectedItem as Microsoft.UI.Xaml.Controls.NavigationViewItem)?.Tag as string ?? "Output";

        PageOutput.Visibility = tag == "Output" ? Visibility.Visible : Visibility.Collapsed;
        PageCapture.Visibility = tag == "Capture" ? Visibility.Visible : Visibility.Collapsed;
        PageAI.Visibility = tag == "AI" ? Visibility.Visible : Visibility.Collapsed;
        PageSystem.Visibility = tag == "System" ? Visibility.Visible : Visibility.Collapsed;
        PageLog.Visibility = tag == "Log" ? Visibility.Visible : Visibility.Collapsed;

        // ═══ 2026-08-25 任务6: 页面切换过渡动画 ═══
        var activePage = tag switch
        {
            "Output" => PageOutput,
            "Capture" => PageCapture,
            "AI" => PageAI,
            "System" => PageSystem,
            "Log" => PageLog,
            _ => null
        };
        if (activePage is not null)
            Services.AnimationHelper.PageTransition(activePage);

        // 切到日志页时刷新
        if (tag == "Log")
            RefreshLogView();

        // 默认选中第一项
        if (!_uiReady && MainNav.SelectedItem is null)
            MainNav.SelectedItem = MainNav.MenuItems[0];
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        var tag = (ThemeCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Default";
        _settings.ThemeMode = tag;
        var mode = tag switch
        {
            "Light" => AppThemeMode.Light,
            "Dark" => AppThemeMode.Dark,
            "OLED" => AppThemeMode.OLED,
            _ => AppThemeMode.Default,
        };
        App.ApplyTheme(mode);
        SyncWindowTheme();
        try { SaveSettingsQuiet(); } catch { }
    }

    private void OnToastPositionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.ToastPosition = (ToastPositionCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "BottomRight";
        try { SaveSettingsQuiet(); } catch { }
    }

    /// <summary>格式选项实时保存（位深/色度/后缀等每格式设置变更时触发）。</summary>
    private void OnPerFormatChanged(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        // 直接从事件源读取当前值，避免全量 SaveSettings 的开销
        if (sender is CheckBox cb)
        {
            if (cb.Name == nameof(AvifPngSuffixChk)) _settings.AvifPngSuffix = cb.IsChecked == true;
            else if (cb.Name == nameof(JxlPngSuffixChk)) _settings.JxlPngSuffix = cb.IsChecked == true;
            else if (cb.Name == nameof(ToastCaptureChk)) _settings.ToastOnCapture = cb.IsChecked == true;
            else if (cb.Name == nameof(ToastSilentChk)) _settings.ToastOnSilentCapture = cb.IsChecked == true;
            else if (cb.Name == nameof(ToastRecordChk)) _settings.ToastOnRecording = cb.IsChecked == true;
            else if (cb.Name == nameof(AutoStartChk)) _settings.AutoStart = cb.IsChecked == true;
            else if (cb.Name == nameof(MinimizeTrayChk)) _settings.MinimizeToTray = cb.IsChecked == true;
            else if (cb.Name == nameof(UiAnimationsChk)) _settings.EnableUiAnimations = cb.IsChecked == true;
            else if (cb.Name == nameof(PngFallbackChk)) _settings.PngFallbackEnabled = cb.IsChecked == true;
            else if (cb.Name == nameof(PreviewChk)) _settings.ShowPreview = cb.IsChecked == true;
        }
        try { SaveSettingsQuiet(); } catch { }
    }

    /// <summary>格式选项 ComboBox 选择变更实时保存。</summary>
    private void OnPerFormatSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        // 直接从事件源 ComboBox 读取值，避免全量 SaveSettings 的开销
        if (sender is ComboBox cb && cb.SelectedItem is ComboBoxItem item)
        {
            var tag = item.Tag as string ?? "";
            if (cb.Name == nameof(BdPngCbo)) _settings.BitDepthPng = int.TryParse(tag, out var v) ? v : 8;
            else if (cb.Name == nameof(BdAvifCbo)) _settings.BitDepthAvif = int.TryParse(tag, out var v) ? v : 10;
            else if (cb.Name == nameof(Avif16BitRecipeCbo)) _settings.Avif16BitRecipe = Avif16BitRecipePolicy.Normalize(tag);
            else if (cb.Name == nameof(BdJpegXlCbo)) _settings.BitDepthJpegXl = int.TryParse(tag, out var v) ? v : 10;
            else if (cb.Name == nameof(BdTiffCbo)) _settings.BitDepthTiff = int.TryParse(tag, out var v) ? v : 8;
            // ═══ 2026-09-17 修复：必须写 ChromaAvif（管线读取的字段）═══
            // 原写 AvifChroma，而 CapturePipelineService 读的是 ChromaAvif
            // ⇒ 改了色度后实时保存不生效（要等到全量 SaveSettings 才写入），
            //   且界面回显读的又是 AvifChroma，看起来"改成功了"——最难察觉的一类失效。
            else if (cb.Name == nameof(AvifChromaCbo)) _settings.ChromaAvif = tag;
            else if (cb.Name == nameof(ChromaJpegXlCbo)) _settings.ChromaJpegXl = tag;
            else if (cb.Name == nameof(ChromaJpegLiCbo)) _settings.ChromaJpegLi = tag;
            // ═══ 2026-10-07：压缩强度三档（AVIF / JPEG XL / WebP）
            //     2026-10-29 扩到 PNG / TIFF ═══
            // ⚠ 必须写管线真正读的那几个字段（EffortAvif / EffortJpegXl / EffortWebp /
            //   EffortPng / EffortTiff）—— 写个同义的别名字段就会重现上面 ChromaAvif 那次
            //   "改成功了但不生效"的失效。
            //   写坏值不抛：CompressionEffortMap.Parse 回落到均衡档，不会变成最慢档。
            //   JPEG LI 的压缩强度栏已删（2026-11-12 用户拍板：xyb 不属于压缩强度，
            //   cjpegli 也无别的 effort 旋钮 ⇒ 该栏对它从来只有一个开关的两半），
            //   改走下方 JpegLiColorModelCbo 独立开关。
            else if (cb.Name == nameof(EffortAvifCbo)) _settings.EffortAvif = tag;
            else if (cb.Name == nameof(EffortJpegXlCbo)) _settings.EffortJpegXl = tag;
            else if (cb.Name == nameof(EffortWebpCbo)) _settings.EffortWebp = tag;
            else if (cb.Name == nameof(EffortPngCbo)) _settings.EffortPng = tag;
            else if (cb.Name == nameof(EffortTiffCbo)) _settings.EffortTiff = tag;
            // JPEG LI 色彩空间（传统/XYB）：底图与增益图底图同用；增益图层恒传统。
            else if (cb.Name == nameof(JpegLiColorModelCbo)) _settings.JpegLiColorModel = tag;
            // 2026-09-26：原 GainMapChromaCbo 分支已删除 —— 增益图并入 JPEG LI 后不再另设色度下拉。
            //   2026-11-04 更新：增益图态底图【恒 444，由管线硬编码】，ChromaJpegLiCbo 这一条
            //   只服务普通 JPEG LI 照片档（开启增益图时该下拉被禁用，见 UpdateQualityPanelCore）。
            //   两个下拉写同一个字段 = 刚被合并掉的那种分裂。
            // 2026-09-19：原 nameof(ChromaWebPCbo) 分支已删除 —— WebP 色度下拉撤掉了
            //   （有损 WebP 恒 4:2:0 由格式定义，cwebp 侧没有色度参数 ⇒ 选了也不生效）。
            else if (cb.Name == nameof(ArchiveModeCbo)) _settings.ArchiveMode = tag;
            if (cb.Name == nameof(BdAvifCbo)) UpdateAvif16BitRecipeVisibility();
        }
        try { SaveSettingsQuiet(); } catch { }
    }

    /// <summary>将当前主题同步到窗口内容元素（fe.RequestedTheme 控制 WinUI 控件实际渲染）。</summary>
    private void SyncWindowTheme()
    {
        var mode = App.CurrentTheme;
        var effective = App.ResolveEffectiveTheme(mode);
        if (Content is FrameworkElement fe)
        {
            fe.RequestedTheme = effective switch
            {
                AppThemeMode.Light => ElementTheme.Light,
                AppThemeMode.Dark or AppThemeMode.OLED => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }
    }

    /// <summary>语言设置值 → AppLanguage。2026-11-11 语言自动化：
    /// "zh"/"en" 为用户显式选择，照旧直译；"auto"（新默认）与其余未知值交给
    /// <see cref="LocaleManager.SystemLanguageIsChinese"/> 判定——系统 UI 语言
    /// 是中文（简/繁，zh* 全命中）出中文，其余出英文。</summary>
    private static AppLanguage ResolveUiLanguage(string setting) => setting switch
    {
        "en" => AppLanguage.English,
        "zh" => AppLanguage.Chinese,
        _ => LocaleManager.SystemLanguageIsChinese() ? AppLanguage.Chinese : AppLanguage.English,
    };

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        var tag = (LanguageCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
        LocaleManager.SetLanguage(ResolveUiLanguage(tag));
        _settings.Language = tag;
        ApplyLocale();
        UpdateQualityPanel();
        try { SaveSettingsQuiet(); } catch { }
    }

    private void OnFontChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        var tag = (FontCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        // 显示/隐藏自定义输入框
        FontCustomPanel.Visibility = tag == "CUSTOM" ? Visibility.Visible : Visibility.Collapsed;
        if (tag != "CUSTOM")
        {
            _settings.FontFamily = tag;
            ApplyFontToUI();
            try { SaveSettingsQuiet(); } catch { }
        }
    }

    private void OnFontCustomTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiReady) return;
        _settings.FontFamily = FontCustomTxt.Text.Trim();
        ApplyFontToUI();
        try { SaveSettingsQuiet(); } catch { }
    }

    /// <summary>将当前字体设置应用到整个 UI（递归遍历可视化树）。</summary>
    private void ApplyFontToUI()
    {
        string fontFamily = FontLoader.GetEffectiveFontFamily(_settings.FontFamily);
        if (this.Content is FrameworkElement fe)
            FontHelper.ApplyFontToVisualTree(fe, fontFamily);
    }

    // 注: 字体方法（RestoreFontSelection / PopulateFontComboBox）与本地化方法
    // （ApplyLocale / SetComboItemText）已迁移至 MainWindow.Localization.cs

    private void OnCaptureHotkeyRecordClick(object sender, RoutedEventArgs e)
        => StartHotkeyRecording(HotkeyTxt);

    // 注: OCR/翻译 UI 方法（UpdateOcrEngineStatus / PopulateOcrLanguages / OnOcrLangChanged /
    // OnLlmProviderChanged / OnLlmModelChanged / OnTranslationModeChanged）
    // 已迁移至 MainWindow.OcrSettings.cs

    private void OnRecordHotkeyClick(object sender, RoutedEventArgs e)
        => StartHotkeyRecording(RecordHotkeyTxt);

    private void OnSilentHotkeyRecordClick(object sender, RoutedEventArgs e)
        => StartHotkeyRecording(SilentHotkeyTxt);

    private void OnSaveShortcutRecordClick(object sender, RoutedEventArgs e)
        => StartHotkeyRecording(SaveShortcutTxt);

    private void OnCancelShortcutRecordClick(object sender, RoutedEventArgs e)
        => StartHotkeyRecording(CancelShortcutTxt);

    /// <summary>解析快捷键字符串为 VirtualKey + 修饰键 (供覆盖层/标注窗口匹配按键)。</summary>
    public static (Windows.System.VirtualKey Key, bool Ctrl, bool Shift, bool Alt)? ParseShortcut(string? shortcut)
    {
        if (string.IsNullOrWhiteSpace(shortcut)) return null;
        var parts = shortcut.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return null;
        bool ctrl = false, shift = false, alt = false;
        Windows.System.VirtualKey? key = null;
        foreach (var p in parts)
        {
            switch (p.ToUpperInvariant())
            {
                case "CTRL": ctrl = true; break;
                case "SHIFT": shift = true; break;
                case "ALT": alt = true; break;
                case "WIN": break;
                default:
                    if (!TryMapKey(p, out var vk)) return null;
                    key = vk;
                    break;
            }
        }
        return key is not null ? (key.Value, ctrl, shift, alt) : null;
    }

    private static bool TryMapKey(string name, out Windows.System.VirtualKey key)
    {
        switch (name.ToUpperInvariant())
        {
            case "ESC" or "ESCAPE": key = Windows.System.VirtualKey.Escape; return true;
            case "ENTER": key = Windows.System.VirtualKey.Enter; return true;
            case "SPACE": key = Windows.System.VirtualKey.Space; return true;
            case "TAB": key = Windows.System.VirtualKey.Tab; return true;
            case "DELETE" or "DEL": key = Windows.System.VirtualKey.Delete; return true;
            case "INSERT" or "INS": key = Windows.System.VirtualKey.Insert; return true;
            case "HOME": key = Windows.System.VirtualKey.Home; return true;
            case "END": key = Windows.System.VirtualKey.End; return true;
            case "PAGEUP": key = Windows.System.VirtualKey.PageUp; return true;
            case "PAGEDOWN": key = Windows.System.VirtualKey.PageDown; return true;
            default: break;
        }
        // 字母
        if (name.Length == 1 && char.IsAsciiLetter(name[0]))
        { key = Windows.System.VirtualKey.A + (char.ToUpperInvariant(name[0]) - 'A'); return true; }
        // 数字
        if (name.Length == 1 && char.IsDigit(name[0]))
        { key = Windows.System.VirtualKey.Number0 + (name[0] - '0'); return true; }
        // F1-F12
        if (name.Length <= 3 && name[0] == 'F' &&
            int.TryParse(name[1..], out var fnum) && fnum >= 1 && fnum <= 12)
        { key = Windows.System.VirtualKey.F1 + (fnum - 1); return true; }
        key = default;
        return false;
    }

    private void StartHotkeyRecording(TextBox target)
    {
        _recordingTarget = target;
        target.Text = "";
        target.PlaceholderText = "按下组合键...";
        target.Focus(FocusState.Keyboard);
    }

    private void OnHotkeyRecordKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (_recordingTarget is null) return;
        if (!ReferenceEquals(sender, _recordingTarget)) return;

        // 忽略单独的修饰键按下
        var key = e.Key;
        if (key is Windows.System.VirtualKey.Control or Windows.System.VirtualKey.Shift
            or Windows.System.VirtualKey.Menu or Windows.System.VirtualKey.LeftWindows
            or Windows.System.VirtualKey.RightWindows)
            return;

        // 构建快捷键字符串
        var parts = new List<string>();
        var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        var shiftState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift);
        var altState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu);
        var winState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.LeftWindows);

        if ((ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0) parts.Add("Ctrl");
        if ((shiftState & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0) parts.Add("Shift");
        if ((altState & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0) parts.Add("Alt");
        if ((winState & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0) parts.Add("Win");

        string keyName = KeyToString(key);
        if (string.IsNullOrEmpty(keyName)) return;
        parts.Add(keyName);

        string result = string.Join("+", parts);

        // 更新文本框 + 立即重新注册热键
        _recordingTarget.Text = result;
        _recordingTarget.PlaceholderText = "";
        var recordedBox = _recordingTarget;
        _recordingTarget = null;

        e.Handled = true;

        // 根据哪个 TextBox 来更新对应热键
        if (recordedBox == HotkeyTxt)
        {
            _settings.Hotkey = result;
            try { _trayIcon?.RegisterCaptureHotkey(result); } catch { }
        }
        else if (recordedBox == RecordHotkeyTxt)
        {
            _settings.RecordHotkey = result;
            // 2026-11-02（D 流第 6 步）：录制热键激活后与 silent 同权 —— 改键立即重注册，
            // 不再是"只存盘、要重启才生效"的半断点。
            try { HotkeyManager.RegisterNamed(this, "record", result, () => DispatcherQueue.TryEnqueue(() => ToggleRecording()), ["Ctrl+Alt+G", "Alt+Shift+G"]); } catch { }
        }
        else if (recordedBox == SilentHotkeyTxt)
        {
            _settings.SilentHotkey = result;
            try { HotkeyManager.RegisterNamed(this, "silent", result, () => DispatcherQueue.TryEnqueue(() => SilentCapture()), ["Ctrl+Alt+Q", "Alt+Shift+Q"]); } catch { }
        }
        else if (recordedBox == SaveShortcutTxt)
        {
            _settings.SaveShortcut = result;
        }
        else if (recordedBox == CancelShortcutTxt)
        {
            _settings.CancelShortcut = result;
        }
        try { SaveSettingsQuiet(); } catch { }
    }

    private static string KeyToString(Windows.System.VirtualKey key) => key switch
    {
        >= Windows.System.VirtualKey.A and <= Windows.System.VirtualKey.Z => key.ToString().ToUpper(),
        >= Windows.System.VirtualKey.Number0 and <= Windows.System.VirtualKey.Number9 => ((int)(key - Windows.System.VirtualKey.Number0)).ToString(),
        >= Windows.System.VirtualKey.NumberPad0 and <= Windows.System.VirtualKey.NumberPad9 => "NumPad" + ((int)(key - Windows.System.VirtualKey.NumberPad0)),
        Windows.System.VirtualKey.F1 => "F1", Windows.System.VirtualKey.F2 => "F2",
        Windows.System.VirtualKey.F3 => "F3", Windows.System.VirtualKey.F4 => "F4",
        Windows.System.VirtualKey.F5 => "F5", Windows.System.VirtualKey.F6 => "F6",
        Windows.System.VirtualKey.F7 => "F7", Windows.System.VirtualKey.F8 => "F8",
        Windows.System.VirtualKey.F9 => "F9", Windows.System.VirtualKey.F10 => "F10",
        Windows.System.VirtualKey.F11 => "F11", Windows.System.VirtualKey.F12 => "F12",
        Windows.System.VirtualKey.Space => "Space",
        Windows.System.VirtualKey.Print => "Print",
        Windows.System.VirtualKey.Snapshot => "PrtSc",
        Windows.System.VirtualKey.Tab => "Tab",
        Windows.System.VirtualKey.Insert => "Insert",
        Windows.System.VirtualKey.Delete => "Delete",
        Windows.System.VirtualKey.Home => "Home",
        Windows.System.VirtualKey.End => "End",
        Windows.System.VirtualKey.PageUp => "PageUp",
        Windows.System.VirtualKey.PageDown => "PageDown",
        Windows.System.VirtualKey.Left => "Left",
        Windows.System.VirtualKey.Right => "Right",
        Windows.System.VirtualKey.Up => "Up",
        Windows.System.VirtualKey.Down => "Down",
        _ => ((int)key).ToString()  // 其他键用数字代码兜底
    };

    // ── 窗口事件 ──

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        // ── 应用退出：强制关闭可能仍打开的全屏选区窗（避免残留遮挡屏幕/挂起）──
        try { _activeHdrWindow?.RequestCancel(); } catch { }
        try { _activeAnnotationWindow?.Close(); } catch { }
        try { _activeOcrPreview?.Close(); } catch { } // ═══ 2026-08-16 P3-20: OCR 预览窗口一并关闭 ═══
        try { _activeQrWindow?.Close(); } catch { }   // ═══ 2026-10-26: 二维码结果窗口一并关闭 ═══
        _activeHdrWindow = null;
        _activeAnnotationWindow = null;
        _activeOcrPreview = null;
        _activeQrWindow = null;

        // ═══ 2026-11-03（审查轮 R1-P2-2）：退出时终止录制会话 ═══
        // 不做这步，录制/编码线程在 shutdown 后继续跑，可能留下孤儿 ffmpeg 进程与 %TEMP% 帧目录。
        try { _recorder?.Cancel(); } catch { }
        try { _recorder?.Dispose(); } catch { }
        _recorder = null;

        // ═══ 2026-08-16 P2-6 修复: 退出时取消在途编码并短等完成 (防截断文件) ═══
        // ═══ 2026-08-25 发布版修复: 等待全部后台编码任务 (旧任务不再被 Cancel) ═══
        try
        {
            _captureCts?.Cancel();
            // 等待所有后台编码任务完成 (最多 5s, 避免 JXL 24s 卡死退出)
            Task[] pending;
            lock (_pendingLock) { pending = [.. _pendingEncodeTasks]; }
            if (pending.Length > 0)
                Task.WaitAll(pending, TimeSpan.FromSeconds(5));
            if (_captureTask is not null)
                _captureTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch { /* 退出路径不抛异常 */ }
        try { _captureCts?.Dispose(); } catch { }
        _captureCts = null;

        // 自动保存设置
        try { SaveSettings(); } catch { }

        // 如果走到这里，说明 AppWindow.Closing 未被取消（用户选择了真正退出）
        _trayIcon?.RemoveIcon();
        _trayIcon?.Dispose();

        // 确保所有服务正确释放
        AppServices.Shutdown();
    }

    private void OnSaveSettings(object sender, RoutedEventArgs e) => SaveSettings();

    // ── 文本框失焦保存（自动保存）──

    private void OnPathLostFocus(object sender, RoutedEventArgs e)
    {
        _settings.OutputPath = PathTxt.Text;
        AppServices.Settings.SaveQuiet();
    }

    private void OnPrefixLostFocus(object sender, RoutedEventArgs e)
    {
        _settings.FileNamePrefix = PrefixTxt.Text;
        AppServices.Settings.SaveQuiet();
    }

    // ── Win32 窗口子类化（托盘消息处理）──
    [LibraryImport("user32.dll")]
    private static partial nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);
    [LibraryImport("user32.dll")]
    private static partial nint CallWindowProcW(nint lpPrevWndFunc, nint hWnd, uint msg, nint wParam, nint lParam);
    private const int GWLP_WNDPROC = -4;

    private nint _originalWndProc;
    private Win32WndProc? _wndProcDelegate;
    private nint _mainWindowHwnd;

    private delegate nint Win32WndProc(nint hWnd, uint msg, nint wParam, nint lParam);

    // ── Win32 消息常量 ──
    private const uint WM_DISPLAYCHANGE = 0x007E;
    private const uint WM_SETTINGCHANGE = 0x001A;

    private void SubclassWindowForTray(nint hwnd)
    {
        _mainWindowHwnd = hwnd;
        _wndProcDelegate = WndProcHook;
        _originalWndProc = SetWindowLongPtrW(hwnd, GWLP_WNDPROC,
            Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));
    }

    private nint WndProcHook(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        // 统一消息转发：托盘 + 热键（避免双重子类化冲突）
        _trayIcon?.HandleTrayMessage(msg, lParam);
        HotkeyManager.HandleHotKeyMessage(msg, wParam);

        // ═══ 单实例激活：第二个实例经 HWND_BROADCAST 发来 ═══
        if (App.ActivateMessage != 0 && msg == App.ActivateMessage)
        {
            ActivateFromOtherInstance();
            return 0;
        }

        // ═══ 显示器配置变更（分辨率/方向/连接/断开）═══
        if (msg == WM_DISPLAYCHANGE)
        {
            LogService.Info("MainWindow", "显示器配置变更 (WM_DISPLAYCHANGE)");
            _ = HandleDisplayChangeAsync();
        }

        // ═══ 系统设置变更（HDR 开关/ACM 开关等）═══
        if (msg == WM_SETTINGCHANGE)
        {
            // wParam 为 SPI_SET* 可区分设置类型，但 HDR 开关不在此列
            // 简单处理：非频繁触发时重新检测
            LogService.Info("MainWindow", "系统设置变更 (WM_SETTINGCHANGE)");
            _ = HandleDisplayChangeAsync();
        }

        return CallWindowProcW(_originalWndProc, hWnd, msg, wParam, lParam);
    }

    /// <summary>
    /// Win32 <c>FLASHWINFO</c> 的逐字镜像。<b>首字段必须是 cbSize</b>，且要等于结构体大小。
    /// <para>这里原先漏了 cbSize，直接从 hWnd 开始 ⇒ 整块自 offset 0 错位：系统把句柄低位
    /// 当成 cbSize、把它自己 offset 8 处的 hwnd 读成我写的 dwFlags/uCount、
    /// 把它 offset 16 处的 dwFlags 读成 0（= FLASHW_STOP，"停止闪烁"），
    /// 并按 32 字节去读一个 24 字节的结构 ⇒ 越界多读 8 字节。
    /// 结果是 FlashWindowEx 在任何机器上都必返 FALSE，而 FALSE 被 `_ =` 吞掉
    /// ——这条改动此前被记成"本机不可验"，实际是【改动本身无效】，与硬件无关。</para>
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWinInfo
    {
        public uint cbSize;
        public nint hWnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    private const uint FLASHW_ALL = 3, FLASHW_TIMERNOFG = 12;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref FlashWinInfo pwfi);

    /// <summary>响应第二个实例的激活广播：恢复并前置主窗口。
    /// 在窗口过程（UI 线程）中执行，可直接操作 WinUI 控件。</summary>
    private void ActivateFromOtherInstance()
    {
        try
        {
            // 这行原本是 Debug ⇒ 默认 Brief 档根本不落盘，"广播没收到"与"收到了但被前台锁拒绝"
            // 这两种故障在日志里长得一模一样。要判 F3 必须先能区分它们。
            LogService.Info("MainWindow", "收到单实例激活广播");
            DispatcherQueue.TryEnqueue(() =>
            {
                // 最小化/隐藏时先恢复
                if (AppWindow.Presenter is OverlappedPresenter p &&
                    p.State == OverlappedPresenterState.Minimized)
                    p.Restore();
                AppWindow.Show();
                AppWindow.MoveInZOrderAtTop();
                this.Activate();
                // 即使发送侧已经 AllowSetForegroundWindow，系统仍可能拒绝后台进程的前台切换。
                // 闪任务栏是文档允许的兜底：抢不到前台时至少让用户知道该点哪里 ——
                // "没抢到"和"什么都没发生"对用户是两回事。
                var fhwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                var fi = new FlashWinInfo
                {
                    cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FlashWinInfo>(),
                    hWnd = fhwnd,
                    dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG,
                    uCount = 0,          // 带 FLASHW_TIMERNOFG 时系统忽略 uCount
                    dwTimeout = 0,       // 0 ⇒ 用光标闪烁频率
                };
                // 返回值必须落盘：它就是"这处改动到底生效没有"的唯一焦点无关读数。
                // 修结构体之前它恒为 False（且没人看），修之后应当为 True。
                var flashed = FlashWindowEx(ref fi);
                LogService.Info("MainWindow",
                    $"FlashWindowEx ok={flashed} cbSize={fi.cbSize} hwnd=0x{fhwnd:X}");
            });
        }
        catch (Exception ex)
        {
            LogService.Warn("MainWindow", $"单实例激活失败: {ex.Message}");
        }
    }

    // ═══ 2026-08-16 P3-18 修复: 显示器变更信号量去重 (WM_DISPLAYCHANGE 风暴防并发) ═══
    private int _displayChangeRunning;

    /// <summary>显示器配置变更处理：重新检测能力并更新 UI。</summary>
    private async Task HandleDisplayChangeAsync()
    {
        // 并发去重: 前一个还在执行则直接跳过 (旧实现风暴时并发执行, 竞争写 _settings/缓存)
        if (Interlocked.CompareExchange(ref _displayChangeRunning, 1, 0) != 0)
        {
            LogService.Debug("MainWindow", "显示器变更处理已在运行，跳过重复触发");
            return;
        }
        try
        {
            // 显示器拓扑变了：先关掉正在使用 WGC 共享帧的选区窗，再清会话和旧 D3D 设备。
            // 旧实现只 InvalidateSessions、复用设备；实测每次变更仍会留下约 190MB 4K 帧池（GPU Local 45.8→253.7→444.9）。
            try { _activeHdrWindow?.RequestCancel(); } catch { }
            if (_wgcService is not null)
                await _wgcService.ResetForDisplayChangeAsync();

            // 清除旧的 ICC 缓存、显示器枚举缓存和 WGC 会话
            ColorProfileProvider.InvalidateCache();
            Core.Capture.DisplayEnumerator.InvalidateCache();

            // 重新检测
            await DetectAndApplySystemCapabilitiesAsync();

            // 源色域与映射说明：一次刷新、一份决定（换屏后光标屏的分类可能整个变档）
            DispatcherQueue.TryEnqueue(RefreshColorMappingUi);
        }
        catch (Exception ex)
        {
            LogService.Error("MainWindow", $"显示器变更处理失败: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _displayChangeRunning, 0); // 允许下一次变更处理
        }
    }

    // ═══════════════════════════════════════════════════════════════
    //  运行日志面板
    // ═══════════════════════════════════════════════════════════════

    private string _logFilter = "All";
    private string _logCategoryFilter = "All";
    private string _logSearch = "";
    private readonly List<LogEntry> _logEntries = [];
    private const int MaxUiLogEntries = 2000; // 与 LogService 的 UI 环形缓冲同量级
    private int _logRefreshScheduled;

    /// <summary>日志到达时合并刷新：150ms 内多条只重建一次列表（每条都重建会把 UI 拖死）。</summary>
    private void ScheduleLogRefresh()
    {
        if (Interlocked.CompareExchange(ref _logRefreshScheduled, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150).ConfigureAwait(false);
                DispatcherQueue.TryEnqueue(() =>
                {
                    Interlocked.Exchange(ref _logRefreshScheduled, 0);
                    if (PageLog.Visibility == Visibility.Visible)
                    {
                        ApplyLogFilter();
                        UpdateLogStatus();
                    }
                });
            }
            catch
            {
                Interlocked.Exchange(ref _logRefreshScheduled, 0);
            }
        });
    }
    // 2026-08-11: 显示顺序 + 自动滚动开关
    private bool _logNewestFirst = true;   // 最新在前 (默认)
    private bool _logAutoScroll = true;    // 自动滚动到最新 (默认)

    /// <summary>刷新日志列表视图。</summary>
    private void RefreshLogView()
    {
        var all = LogService.GetUiEntries();
        _logEntries.Clear();
        _logEntries.AddRange(all);

        ApplyLogFilter();
        UpdateLogStatus();
    }

    private void ApplyLogFilter()
    {
        // 修复: XAML 初始化期间 SelectionChanged 事件触发时控件尚未创建
        if (LogListView is null) return;

        IEnumerable<LogEntry> filtered = _logEntries.AsEnumerable();

        // 级别筛选
        if (_logFilter != "All")
        {
            var level = _logFilter switch
            {
                "Debug" => LogLevel.Debug,
                "Info" => LogLevel.Info,
                "Warning" => LogLevel.Warning,
                "Error" => LogLevel.Error,
                _ => (LogLevel?)null,
            };
            if (level.HasValue)
                filtered = filtered.Where(e => e.Level == level.Value);
        }

        // 分类筛选
        if (_logCategoryFilter != "All")
        {
            var cat = _logCategoryFilter switch
            {
                "System" => LogCategory.System,
                "Capture" => LogCategory.Capture,
                "Encoding" => LogCategory.Encoding,
                "UI" => LogCategory.UI,
                "OCR" => LogCategory.OCR,
                "Network" => LogCategory.Network,
                _ => (LogCategory?)null,
            };
            if (cat.HasValue)
                filtered = filtered.Where(e => e.Category == cat.Value);
        }

        // 文本搜索
        if (!string.IsNullOrEmpty(_logSearch))
            filtered = filtered.Where(e =>
                e.Message.Contains(_logSearch, StringComparison.OrdinalIgnoreCase) ||
                e.Tag.Contains(_logSearch, StringComparison.OrdinalIgnoreCase) ||
                e.CallerDisplay.Contains(_logSearch, StringComparison.OrdinalIgnoreCase));

        // 2026-08-11: 最新在前 — 逆序显示 (最新一条在顶部)
        var list = filtered.ToList();
        if (_logNewestFirst)
            list.Reverse();

        bool atBottom = _logAutoScroll; // 记录当前是否应保持在最新位置
        var scrollViewer = FindScrollViewer(LogListView);
        double oldOffset = scrollViewer?.VerticalOffset ?? 0;
        double oldExtent = scrollViewer?.ScrollableHeight ?? 0;
        bool wasAtEnd = oldOffset >= oldExtent - 2; // 之前在底部

        LogListView.ItemsSource = list;

        // 自动滚动: 开关开 且 (之前就在底部 或 首次加载) → 滚到最新位置
        if (_logAutoScroll && scrollViewer is not null && list.Count > 0)
        {
            bool shouldScroll = wasAtEnd || _logNewestFirst; // 最新在前时总是保持顶部
            if (shouldScroll)
                scrollViewer.ChangeView(null, _logNewestFirst ? 0 : scrollViewer.ScrollableHeight, null);
        }
        _ = atBottom;
    }

    /// <summary>查找 ListView 内部的 ScrollViewer。</summary>
    private static Microsoft.UI.Xaml.Controls.ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Microsoft.UI.Xaml.Controls.ScrollViewer sv) return sv;
            var found = FindScrollViewer(child);
            if (found is not null) return found;
        }
        return null;
    }

    private void OnLogOrderChanged(object sender, RoutedEventArgs e)
    {
        if (LogNewestFirstSwitch is null) return;
        _logNewestFirst = LogNewestFirstSwitch.IsOn;
        ApplyLogFilter();
    }

    private void OnLogAutoScrollChanged(object sender, RoutedEventArgs e)
    {
        if (LogAutoScrollSwitch is null) return;
        _logAutoScroll = LogAutoScrollSwitch.IsOn;
        ApplyLogFilter();
    }

    private void UpdateLogStatus()
    {
        if (LogStatusTxt is not null)
            LogStatusTxt.Text = $"共 {LogService.GetUiEntries().Count} 条日志 | 目录: {LogService.LogDirectory}";
    }

    private void OnLogFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        // 修复: XAML 初始化期间 ComboBox 默认选中触发事件，此时其他控件可能尚未创建
        if (LogFilterCbo is null) return;
        _logFilter = (LogFilterCbo.SelectedItem as ComboBoxItem)?.Tag as string ?? "All";
        _logCategoryFilter = (LogCategoryCbo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "All";
        ApplyLogFilter();
    }

    private void OnLogSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (LogSearchTxt is null) return;
        _logSearch = LogSearchTxt.Text;
        ApplyLogFilter();
    }

    private void OnLogClear(object sender, RoutedEventArgs e)
    {
        LogListView.ItemsSource = null;
        _logEntries.Clear();
        if (LogStatusTxt is not null)
            LogStatusTxt.Text = "日志已清空";
    }

    private void OnLogOpenDir(object sender, RoutedEventArgs e)
    {
        LogService.OpenLogDirectory();
    }

    /// <summary>订阅实时日志推送（在 InitializeComponent 后调用）。</summary>
    private void SubscribeLogEvents()
    {
        // 初始填充（订阅前已产生的日志）
        try
        {
            _logEntries.AddRange(LogService.GetUiEntries());
        }
        catch { }

        LogService.OnLogEntry += entry =>
        {
            try
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    _logEntries.Add(entry);
                    // 长会话里日志只增不减会一直吃内存；以环形缓冲上限截断
                    if (_logEntries.Count > MaxUiLogEntries)
                        _logEntries.RemoveRange(0, _logEntries.Count - MaxUiLogEntries);
                    // 仅在日志页可见时刷新显示（150ms 合并，避免每条日志重建一次 ItemsSource）
                    if (PageLog.Visibility == Visibility.Visible)
                        ScheduleLogRefresh();
                });
            }
            catch { }
        };

        // 日志页首次打开时刷新（可能未经过实时推送的旧条目）
        NavLog.PointerPressed += (_, _) =>
        {
            if (PageLog.Visibility == Visibility.Visible)
                RefreshLogView();
        };
    }
}

// ── 字体工具：递归注入字体到所有控件 ──
/// <summary>遍历可视化树，为所有支持 FontFamily 的元素设置字体（绕过 XamlControlsResources 冲突）。</summary>
public static class FontHelper
{
    public static void ApplyFontToVisualTree(DependencyObject? parent, string fontFamily)
    {
        if (parent is null) return;
        // ⚠ 图标整棵子树都不进 —— 这是报告 §11-② 追了三天的根因，10-03 用三臂实测定死。
        //   FontIcon / SymbolIcon 派生自 Control，而字形是靠它【模板里那个内部 TextBlock】画的；
        //   这条 sweep 跑在 Loaded 上、写局部值（优先级高于样式），一路递归下去就把那个
        //   TextBlock 的字体换成界面字体（默认回退链 Microsoft YaHei, Segoe UI, sans-serif，
        //   里面没有 PUA 码位）⇒ 整窗图标全成豆腐块。
        //   三臂读数（同一枚 FontIcon，Segoe Fluent Icons U+E713）：
        //     ① 无守卫 → 方框            font-probe-before.png
        //     ② 只跳过 IconElement 本身、仍往下递归 → 仍是方框   font-probe-after.png
        //        那一臂同时量到图标自己的 FontFamily.Source 已经是 "Segoe Fluent Icons"
        //        （日志 FontProbe 14:10:26）⇒ 属性值没被改，坏在渲染它的那个内部 TextBlock。
        //        只看①②会把根因判错；是②这个"修了但没修对"的读数指到了模板内部。
        //     ③ 整棵子树 return → 真齿轮  font-probe-subtree.png
        //   这也解释了为什么 8 种 XAML 字体寻址全部失败：寻址写的是图标那一层，
        //   而每一臂都被 sweep 递归压到了里面那一层 TextBlock 上。
        if (parent is Microsoft.UI.Xaml.Controls.IconElement)
            return;   // 连子树一起跳过：只跳过 IconElement 本身等于没修
        else if (parent is Microsoft.UI.Xaml.Controls.Control ctrl)
            ctrl.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(fontFamily);
        else if (parent is TextBlock tb)
            tb.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily(fontFamily);

        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            ApplyFontToVisualTree(child, fontFamily);
        }
    }
}

// AppSettingsData 已移至 Models/AppSettingsData.cs
