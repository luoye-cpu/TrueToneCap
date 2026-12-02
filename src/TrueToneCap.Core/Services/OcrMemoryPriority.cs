// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 TrueToneCap contributors
// TrueToneCap.Core/Services/OcrMemoryPriority.cs
//
// OCR 识别期间把当前进程的内存优先级降到 LOW，识别结束恢复原值。
//
// 目的：OCR 的 ONNX 会话 + 张量池常驻约 2.3–2.5 GB。保留它是为了反复识字时
// 不用每次重付 5.5–7 秒冷启动；但在系统内存吃紧时，这部分页应当最先被回收，
// 而不是和截图/预览管线抢内存。Windows 的 memory priority 正好表达这个取舍：
//   页在缺页时按当时线程的 memory priority 标记，LOW 页优先被 trim。
// 因此只在 OCR 真正执行的作用域内置 LOW；OCR 一结束立即恢复，截图/UI 新触页
// 仍是 NORMAL。s_ocrGate 已把 OCR 全局串行化，不存在多路 OCR 并发改优先级。
//
// 注意：这是“降低被回收优先级”，不是“限制 OCR 可用内存”。若系统内存充足，
// 2.5 GB 仍会驻留；只有发生内存压力时才会优先回收。符合 0.3.21 的发布口径。

using System.Runtime.InteropServices;
using TrueToneCap.Core.Logging;

namespace TrueToneCap.Core.Services;

/// <summary>
/// OCR 作用域内的进程内存优先级开关。仅 Windows 支持；调用失败时静默降级，
/// 不影响 OCR 主流程。
/// </summary>
internal static class OcrMemoryPriority
{
    private const int ProcessMemoryPriorityClass = 0; // PROCESS_INFORMATION_CLASS.ProcessMemoryPriority
    internal const uint Low = 2;                      // MEMORY_PRIORITY_LOW
    internal const uint Normal = 5;                   // MEMORY_PRIORITY_NORMAL

    private static readonly object s_gate = new();
    private static int s_depth;
    private static uint s_saved = Normal;
    private static bool s_disabled;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryPriorityInformation
    {
        public uint MemoryPriority;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(
        IntPtr hProcess, int processInformationClass,
        out MemoryPriorityInformation processInformation, int processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess, int processInformationClass,
        ref MemoryPriorityInformation processInformation, int processInformationSize);

    /// <summary>当前进程内存优先级；查询失败返回 0。供诊断与测试使用。</summary>
    internal static uint CurrentPriority
        => TryGet(out var value) ? value : 0;

    /// <summary>
    /// 进入 OCR 低内存优先级作用域。返回 null 表示当前系统不支持或设置失败，
    /// 调用方无需特殊处理；支持时 Dispose 恢复进入前的优先级。
    /// </summary>
    internal static IDisposable? EnterLow()
    {
        lock (s_gate)
        {
            if (s_disabled) return null;

            if (!TryGet(out var current))
            {
                s_disabled = true;
                CoreLog.Warn("OCR", "内存优先级 API 不可用，OCR 期间保持默认优先级", LogCategory.OCR);
                return null;
            }

            if (s_depth == 0)
            {
                s_saved = current;
                if (current != Low && !TrySet(Low))
                {
                    s_disabled = true;
                    CoreLog.Warn("OCR", "设置 OCR 低内存优先级失败，保持默认优先级", LogCategory.OCR);
                    return null;
                }
                CoreLog.Debug("OCR", $"OCR 内存优先级 {current} → {Low}（LOW）", LogCategory.OCR);
            }

            s_depth++;
            return new Scope();
        }
    }

    private static void Exit()
    {
        lock (s_gate)
        {
            if (s_depth == 0) return;
            s_depth--;
            if (s_depth != 0) return;

            if (s_saved != Low && !TrySet(s_saved))
                CoreLog.Warn("OCR", $"恢复内存优先级 {s_saved} 失败，保持 LOW", LogCategory.OCR);
            else
                CoreLog.Debug("OCR", $"OCR 内存优先级恢复 {s_saved}", LogCategory.OCR);
        }
    }

    private static bool TryGet(out uint priority)
    {
        priority = 0;
        if (!GetProcessInformation(GetCurrentProcess(), ProcessMemoryPriorityClass,
                out var info, Marshal.SizeOf<MemoryPriorityInformation>()))
            return false;
        priority = info.MemoryPriority;
        return true;
    }

    private static bool TrySet(uint priority)
    {
        var info = new MemoryPriorityInformation { MemoryPriority = priority };
        return SetProcessInformation(GetCurrentProcess(), ProcessMemoryPriorityClass,
            ref info, Marshal.SizeOf<MemoryPriorityInformation>());
    }

    private sealed class Scope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Exit();
        }
    }
}
