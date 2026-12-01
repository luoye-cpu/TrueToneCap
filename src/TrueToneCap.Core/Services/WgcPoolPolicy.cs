// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 TrueToneCap contributors
namespace TrueToneCap.Core.Services;

/// <summary>
/// WGC 会话池的复用策略（纯判据，无 WinRT 依赖，可直接单测）。
/// <para>2026-11-30（0.3.20 捕获超时回归）：0.3.20 起空闲 20s 只 <c>Pause</c>、保留 4K 帧池，
/// 随后仍对同一个 D3D 设备调用 <c>IDXGIDevice3.Trim()</c>。驱动把这些帧池缓冲收走后，
/// WGC 不再往该池投帧；而 SDR 复用分支原来「已存在 ⇒ 无条件复用」，死会话永久留在池里
/// ⇒ 之后每一次截图都等满 3s 抛「SDR 捕获超时」，只能重启进程（真机 20:25–20:46 连续 5 次）。</para>
/// <para>判据的关键是把两种「没有帧」分开：</para>
/// <list type="bullet">
/// <item>刚建好、首帧还没到 —— 正常，继续等，不能重建（否则每张截图都重付 72ms 启动 + 首帧）。</item>
/// <item>曾经出过帧、现在没帧 —— 池已死（驱动回收/Trim/模式切换），只能淘汰重建。</item>
/// </list>
/// <para>WGC 已 <c>Closed</c> 的会话等价于后者：它永远不会再出帧。</para>
/// </summary>
public static class WgcPoolPolicy
{
    /// <summary>复用池里的 SDR 会话前，是否必须先淘汰重建。</summary>
    public static bool ShouldRebuildSdrOnReuse(bool hasFrame, bool everHadFrame, bool closed)
        => closed || (!hasFrame && everHadFrame);
}
