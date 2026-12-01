# 屏幕四边常驻黄色边框（截屏边框 / Borderless 许可）— 复盘

- 日期：2026-12-01
- 版本：0.3.20（Store 包）
- 现象：屏幕四边一条 3px 直角黄边常驻，截图/空闲/重启界面都不消失，只有退出 TrueToneCap 才消失
- 结论：**不是授权没给**，是"没拿到无边框的会话被长期保留"——授权侧所有开关都是允许

## 1. 现场取证

### 1.1 黄框是 WGC 捕获提示框

像素采样（`R>180 && G>130 && B<100`，顶边 + 左边共 5600 个采样点）：

| 位置 | 颜色 | 说明 |
| --- | --- | --- |
| 顶边 y=0/1 | RGB(234,209,43) | 系统黄 |
| 顶边 y=2 | RGB(202,177,12) | 描边内圈 |
| 左边 x=0..2 | RGB(253,229,63) | 3px 粗、直角 |
| x≥3 | 正常内容 | — |

基线（无框）采样 0/5600，有框 2408/5600。

### 1.2 进程对照

1. 先杀掉 SnippingTool 两个后台进程（Win11 截屏工具也会残留黄框）→ 采样仍 2408/5600，**排除**。
2. 再杀 TrueToneCap（PID 8064，11-30 21:47 启动）→ **立刻 0/5600**。
3. 重启 Store 版（新 PID），启动即采样 0 黄边；用 `keybd_event` 带扫描码触发一次真实截图（选区窗正常打开/关闭），随后连续 6 次采样（每 8s）**全 0**，其间日志有「空闲暂停…4K 帧池保留」。

⇒ 黄框由 TrueToneCap 的**存活 WGC 会话**画出；同一份 0.3.20，新进程截图后不出框，旧进程出框。

## 2. 授权侧核查（全部允许）

- 清单：`<uap11:Capability Name="graphicsCaptureWithoutBorder" />` + `runFullTrust`（`uap11` 是正确写法）。
- 注册表 `CapabilityAccessManager\ConsentStore\graphicsCaptureWithoutBorder`：机器级 / 用户级根值均 `Allow`；本包子键 `luoye-cpu.TrueToneCap_rrpeabkhf7w70` = `Allow`（`LastSetTime` = 2026-11-23 20:16:10）；`NonPackaged` = `Allow`。
- 组策略 `LetAppsAccessGraphicsCaptureWithoutBorder`：未配置。
- 日志：11-23 起每天每次截图前都是 `[WGC] Borderless 许可: Allowed`，历史 0 条 Denied / 失败 / Prompt。

⇒ 用户所说"授权问题"在授权侧并不成立；黄框来自**会话状态**。

## 3. 机制

`GraphicsCaptureSession.IsBorderRequired = false` 有两个坑：

1. **未授权时不抛异常，只被忽略**。所以 `try { set } catch { }` 无法判断是否真的生效。
2. **对已经启动的会话改这个属性，系统可能忽略**；可靠生效的是新会话。

0.3.19：空闲回收 Dispose 会话 ⇒ 每次截图都是新会话，边框设置每次都重新生效，最多闪一下。
0.3.20：空闲只 `Pause()`、保留 4K 帧池 ⇒ 一条"创建时没拿到无边框"的会话活到进程退出，黄框也就一直挂着。

旧实例为何会有一条没拿到无边框的会话，现有日志定不了案（旧代码把异常吞了、也不记生效结果）。可能与当时的许可时序/会话重建时机有关；新实例复现不出。修复不依赖这个成因：只要**保证带边框的会话不会长期存活**，黄框就不可能常驻。

## 4. 修复（`WgcCaptureService.cs`）

- 每条会话新增 `_borderlessApplied`（只在 `IsBorderRequired=false` 设置成功时置真）；`Start()` 与 `SetBorderRequired()` 失败都写日志（`0x{HRESULT}`），不再 `catch { }`。
- `ApplyBorderlessPolicyToSessions()`：许可翻转为允许时**淘汰重建**池内会话，而不是改属性（改已启动会话可能被忽略）。
- `ScheduleIdleStop()`：空闲回收时销毁 `BorderlessApplied == false` 的会话（锁外 Dispose），并记一条指向"设置 → 隐私和安全性 → 截屏边框"的日志。拿到许可的会话仍然保留帧池，0.3.20 的内存收益不受影响。

## 5. 验证

- Debug 构建：0 警告 / 0 错误。
- `--unit-tests`：2291 通过 / 0 失败 / 1 跳过。
- 全量 8 套件：**3020 断言全部通过**（`scripts/verify.ps1 -SkipPublishGates`）。
- 新增 `Test_WgcBorderless_StaleSessionsDropped`：钉住"生效才算数""失败必落日志""空闲销毁带框会话""许可翻转淘汰重建"。

## 6. 仍然存在的边界

- 若用户在系统设置里关闭"允许应用关闭截屏边框"，截图过程中边框仍会显示（这是系统设计），但现在**空闲 20 秒后自动消失**，不会挂到进程退出。
- 无法事后判定某条会话是否真的无边框（系统不提供回读），所以用"设置成功"作为判据；被静默忽略时由空闲回收兜底。
