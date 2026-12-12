// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 TrueToneCap contributors
// TrueToneCap.App/Services/ProcessTuningService.cs
//
// 进程 CPU 优先级的唯一状态机。
//
// 2026-12-05 之前 App.OnLaunched 无条件把进程设成 High，连 --autostart 隐藏启动也一样。
// 空闲时它不耗 CPU，但编码/后台线程一活动就会和前台程序抢调度；截图工具不需要这个特权。
// 这里改成“按当前工作状态升降”，并用深度计数保证嵌套作用域（例如捕获期间又启动编码）
// 不会把优先级恢复错：
//   TrayHidden        -> BelowNormal
//   VisibleIdle       -> Normal
//   Capture/Overlay   -> AboveNormal
//   BackgroundEncode  -> Normal（高性能档可在后续接 AboveNormal）
//
// 内存优先级不在这里管：OCR 的 OcrMemoryPriority 已有自己的作用域；把两者混成一个
// “进程优先级”会让 OCR 结束时的恢复覆盖托盘状态。CPU 与内存是两根轴，分开。

using System.Diagnostics;
using TrueToneCap.Core.Logging;

namespace TrueToneCap.App.Services;

public static class ProcessTuningService
{
    private static readonly object s_lock = new();
    private static int s_captureDepth;
    private static int s_encodeDepth;
    private static bool s_trayHidden;
    private static ProcessPriorityClass s_applied = ProcessPriorityClass.Normal;
    private static bool s_disabled;

    /// <summary>当前是否处于托盘隐藏态（工作集收缩只在这个状态做）。</summary>
    public static bool IsTrayHidden
    {
        get { lock (s_lock) return s_trayHidden; }
    }

    /// <summary>进入捕获/覆盖层作用域：捕获期间 AboveNormal，结束后自动回落到当前状态。</summary>
    public static IDisposable EnterCapture()
    {
        lock (s_lock) { s_captureDepth++; ApplyLocked(); }
        return new Scope(ScopeKind.Capture);
    }

    /// <summary>进入后台编码作用域：默认 Normal，不与前台抢；捕获作用域仍优先。</summary>
    public static IDisposable EnterEncode()
    {
        lock (s_lock) { s_encodeDepth++; ApplyLocked(); }
        return new Scope(ScopeKind.Encode);
    }

    /// <summary>托盘隐藏/恢复。隐藏且没有捕获/编码时才降到 BelowNormal。</summary>
    public static void SetTrayHidden(bool hidden)
    {
        lock (s_lock)
        {
            if (s_trayHidden == hidden) return;
            s_trayHidden = hidden;
            ApplyLocked();
        }
    }

    private static void ApplyLocked()
    {
        if (s_disabled) return;
        var target = s_captureDepth > 0
            ? ProcessPriorityClass.AboveNormal
            : s_encodeDepth > 0
                ? ProcessPriorityClass.Normal
                : s_trayHidden
                    ? ProcessPriorityClass.BelowNormal
                    : ProcessPriorityClass.Normal;

        if (target == s_applied) return;
        try
        {
            using var p = Process.GetCurrentProcess();
            p.PriorityClass = target;
            LogService.Debug("ProcessTuning",
                $"进程优先级 {s_applied} → {target}（capture={s_captureDepth}, encode={s_encodeDepth}, trayHidden={s_trayHidden}）");
            s_applied = target;
        }
        catch (Exception ex)
        {
            // 权限/系统策略拿不到优先级时静默降级：绝不能让截图主流程因此失败。
            s_disabled = true;
            LogService.Warn("ProcessTuning", $"设置进程优先级失败，保持当前值: {ex.Message}");
        }
    }

    private enum ScopeKind { Capture, Encode }

    private sealed class Scope : IDisposable
    {
        private readonly ScopeKind _kind;
        private bool _disposed;

        public Scope(ScopeKind kind) => _kind = kind;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (s_lock)
            {
                if (_kind == ScopeKind.Capture) s_captureDepth = Math.Max(0, s_captureDepth - 1);
                else s_encodeDepth = Math.Max(0, s_encodeDepth - 1);
                ApplyLocked();
            }
        }
    }
}
