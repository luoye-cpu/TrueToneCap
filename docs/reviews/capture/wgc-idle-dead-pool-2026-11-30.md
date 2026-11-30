# 空闲恢复后 SDR 捕获永久超时（0.3.20 回归）

- 日期：2026-11-30
- 版本：商店版 `0.3.20 / 0.3.20.0`（进程 11-28 16:20 启动，PID 46760）
- 现场：单屏 3840×2160，HDR 开启
- 结论：**结构性缺陷在 SDR 复用路径**（无存活判定、无重建）；最可能的触发点是空闲回收里的 `IDXGIDevice3.Trim()`。

## 现象

20:17–20:21 四次截图正常，SDR/HDR 首帧都在 20ms 内到。20:22:19 触发一次空闲回收，此后六次截图全部失败，模式完全一致：

```
[WGC] 空闲超时：所有会话已暂停并释放 CPU/纹理缓存（4K 帧池保留）
[Pool] 10001: 从空闲暂停恢复 3840x2160（帧池未重建）
[WGC] SDR 池状态: HasFrame=False Age=无帧
[WGC] SDR 槽不可用（未建好/尺寸不符）⇒ 本次照常整帧回读
[WGC] SDR 等待首帧 (timeout=3000ms)...
TimeoutException: SDR 捕获超时（3000ms）。
```

失败时刻：20:25:14、20:25:18、20:26:43、20:27:51、20:29:48、20:46:42。**同一进程内不可能自愈**，只能重启。

对照组：同一时刻 HDR 会话也无帧，但 20:25:18 出现

```
方法0(CsWinRT CreateForMonitor) 0x10001: hr=0
[Pool] 10001: 会话启动 72ms (3840x2160) HDR
[WGC] 首帧就绪 … HDR
```

即 HDR 有「无帧 ⇒ 淘汰重建」逻辑，3ms 内恢复；差别只在 SDR。

## 根因

1. `0.3.19` 的空闲回收是 **Dispose 会话**，下一张截图必然新建，天然自愈。
2. `0.3.20` 改成 **只 Pause、保留 4K 帧池**（为省 190MB/轮重建），但回收尾巴上仍执行 `TrimGpuAllocations()`（`IDXGIDevice3.Trim()`）。
3. Trim 让驱动归还帧池背后的视频内存后，WGC 不再往该池投帧；会话仍处于 `IsIdle=false`、`HasFrame=false`。
4. `GetOrCreateSdrSession` 的复用分支是 `else { return existing; }` —— **无条件复用**，不看 `HasFrame`，也没有 Closed 订阅 ⇒ 死会话永久留在池里，之后每次截图都等满 `FrameTimeoutMs` 再抛异常。

为什么不是每次空闲都中招：驱动何时真的回收分配取决于显存压力/驱动策略，当天前 8 次「暂停 → 恢复 → 截图」都正常，第 9 次才命中。**但结构缺陷是确定的**：只要会话进入「曾经出过帧、现在没有帧」，旧代码就永远不会重建它。

已排除：HDR 本身（失败前后都是 HDR）、显示器变更（当天三次 `WM_DISPLAYCHANGE` 都在 03–05 点，且尺寸未变走保留路径）、OCR/翻译链路。

## 修复

| 位置 | 改动 |
| --- | --- |
| `WgcPoolPolicy.ShouldRebuildSdrOnReuse`（Core，新增） | 纯判据：`closed \|\| (!hasFrame && everHadFrame)`。把「首帧还没到」（继续等）与「曾出帧后失帧」（重建）分开 |
| `PooledSession` | 新增 `_everHadFrame` / `_closed` / `_resumeTick`；`OnFrameArrived` 成功处理帧后置位；订阅 `GraphicsCaptureItem.Closed` 标记失效；`Resume()` 对 Closed 会话返回 false |
| `GetOrCreateSdrSession` | 复用前过判据，命中即移出池、锁外 Dispose、新建 |
| `TryGetSdrFirstFrame`（新增） | 首帧失败 ⇒ 淘汰重建 ⇒ 按完整超时再等一次；单屏与多屏拼接共用 |
| 空闲恢复探测 | `ResumeProbeMs = 500`：刚从空闲恢复的会话先等 500ms，死池快速暴露，不白等 3s |
| HDR 路径 | 探测失败时主动 `GetOrCreateHdrSession` 重建重试，避免本次静默降级为 SDR |
| `ScheduleIdleStop` | **删除 `TrimGpuAllocations()`**：「保留 4K 帧池」与「把帧池交给驱动回收」互斥。Trim 只保留在设备/会话真正 Dispose 的路径上 |

## 验证

- `--unit-tests`：**2286 通过 / 0 失败 / 1 跳过**（新增 `Test_WgcIdleDeadPool_SelfHeals`，含 4 条真值表 + 7 条源码形态）
- 全量 `scripts/verify.ps1`：见提交说明（8 套件）
- 真机复现路径：空闲 20s 后连续截图，不再出现「SDR 捕获超时」；即使驱动仍然收走帧池，500ms 探测 + 一次重建即可恢复
- 现场可用性：已运行的 0.3.20 实例仍带缺陷，重启进程即恢复；修复随后续版本发布
