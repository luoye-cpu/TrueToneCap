# 依赖与能力升级审计 — 2026-12-02

- 审计基线：`main @ c5d54dd`（0.3.20 + 黄框会话修复）
- 审计范围：工具链、NuGet 直接依赖、随包原生工具链、OCR 模型、外部服务、能力面（捕获/编码/OCR/翻译/录制）
- 方法：NuGet flat-container / registration API 取版本与发布日期；上游 release notes 核对变更；包内 DLL 的 `FileVersion` 实测；本机 SDK 实测。**审计轮只出结论；执行结果见 §10。**
- 口径：版本升级与"能力缺口"分开列，不把"没有的东西"算成"可升级的依赖"。

---

## 0. 结论（先看这一段）

**P0，现在就能做，风险最低**

1. **.NET 11 GA 收口**：`global.json` 还写着 `11.0.100-rc.2.26504.105`，但本机只装了 `11.0.100`（GA），实际构建解析到的就是 GA。把 `global.json` 改成 `11.0.100`、`allowPrerelease` 关掉；两个 `11.0.0-rc.3` 包换成 `11.0.0`。属于台账收口，不改行为。
2. **测试依赖同步**：`System.Drawing.Common 11.0.0-rc.3 → 11.0.0`（只影响 Test/Tools/探针，不进产品包）。

**P1，有实际收益，排期做**

3. **cwebp 1.5.0 → 1.6.0**：应用当前用 `-mt` 多线程（`NativeWebPEncoder.cs:81`），而 libwebp 1.5.0 的已知回归正是"`-mt` 的无损结果与单线程不一致"，1.6.0 修复。这不只是版本新，是**产物确定性 bug**。
4. **cjxl 0.12.0 → 0.13.0**（2026-11-11）：解码/编码/格式插件大轮安全加固 + 无损压缩改进。上游自称"evaluation release"，所以放 P1 而不是 P0，必须跑参数与产物回归。
5. **重建 avifenc**：外壳还是 libavif 1.4.2（最新，没问题），但内部三个关键组件落后：libaom `3.14.1 → 3.15.3`、SVT-AV1 `4.1.0 → 4.3.1`、zlib `1.3.2 → 1.4`。SVT 4.3 官方称同质量周期效率 +5–8%、多线程耗时 −10–11%；4.3.1 又把静图 preset 5–9 的 CPU 降 5–10%；zlib 1.4 带十余项安全修复。需要改 `scripts/build-avifenc.py` 的 pin，属中等工作量。
6. **Windows App SDK 2.6.5 → 2.7.0**（2026-11-17）：小版本，主要是 WinUI 修复 + ONNX Runtime 1.28.3 + ARM64EC 启动修复；对现产品收益有限，但 2.7.0 已是当前稳定推荐版本。必须整套回归（自包含运行时、MSIX、托盘/热键/Toast/Mica）。

**P2，观察或不急**

7. **WinML 2.5.96 → 2.5.103**：2026-12-02 刚发布（今天），内含 ORT 仍是 **1.28.3**（与 2.5.96 相同），属补丁级。建议放 1–2 周再升。
8. **Windows SDK BuildTools 10.0.26100.4654 → 10.0.26100.9457**：可选；28000 系列对应 Windows 11 26H1，当前基线 26100/26300 用不上，别为了"新"改 TFM。
9. **jpegli（ttc_jpegli.dll / cjpegli.exe）**：上游无 release，只能按 commit 重建；必须过现有 12 组逐字节对照门禁，收益不确定，非必要不动。

**确认不用动**

- Win2D `1.4.0`（最新）、Vortice `3.8.3`（最新）、ZXing.Net `0.16.11`（最新）、libavif `1.4.2`（最新）、libdeflate `1.27`（最新）、libpng `1.6.59`（最新）、PP-OCRv6 medium（PaddleOCR 3.7.0 仍是当前代）。

**能力缺口（不是升级项，单列）**

- 韩文 ONNX 识别 0%：字典 18,708 字里没有谚文，模型结构上不可能识别；现在靠 Windows OCR 兜底。要真支持，得加一份韩文 rec 模型（换字典+权重），不是调参。
- 没有 HEIC/HEIF 导出（全仓 0 处实现）；要不要做是产品决策，依赖系统 HEIF 扩展。
- 仅 x64；无 ARM64 构建（原生工具链、MSIX、ONNX 都要另出）。
- 录制依赖用户自备 ffmpeg（PATH 或设置项），没有最低版本校验；FFmpeg 已到 9.1。

---

## 1. 工具链与框架

| 项目 | 仓库现值 | 上游最新（2026-12-02） | 判定 |
|---|---|---|---|
| .NET SDK | `global.json`: `11.0.100-rc.2.26504.105`（实际解析 `11.0.100`） | `11.0.100`（2026-11-10 GA） | **P0 改文件** |
| .NET 包 | `11.0.0-rc.3.26522.148` | `11.0.0` | **P0** |
| .NET 运行时 | 本机 `11.0.0` | `11.0.0`（暂无 11.0.x 补丁） | 已最新 |
| TFM | `net11.0-windows10.0.26100.0` | — | 保持 |
| Windows SDK BuildTools | `10.0.26100.4654`（由 WinAppSDK.Base 传递） | `10.0.26100.9457`；`28000.2957`（26H1） | P2，可选 |
| Windows App SDK | `2.6.5` | `2.7.0`（2026-11-17） | **P1** |
| 清单最低系统 | `MinVersion 10.0.26100.0`；`MaxVersionTested 26100` | 机器实跑 26300 | 见 §6 |

> 说明：`global.json` 的 rc.2 与实际解析的 11.0.100 不一致，是上一轮 RC3 迁移留下的台账失真；构建没有受影响，但会误导后来者。

---

## 2. NuGet 直接依赖

| 包 | 现值 | 最新稳定 | 发布 | 结论 | 风险 |
|---|---|---|---|---|---|
| Microsoft.WindowsAppSDK | 2.6.5 | **2.7.0** | 2026-11-17 | 升级（P1） | 中：WinUI/运行时整体替换，需全量回归 |
| Microsoft.Graphics.Win2D | 1.4.0 | 1.4.0 | — | 不动 | — |
| Microsoft.Extensions.DependencyInjection | 11.0.0-rc.3 | **11.0.0** | 2026-11-10 | 升级（P0） | 低 |
| Microsoft.Windows.AI.MachineLearning | 2.5.96 | **2.5.103**（2.6.74-rc 为预览） | 2026-12-02 | 观察 1–2 周（P2） | 低：同 ORT 1.28.3 |
| Vortice.Direct3D11 / DXGI | 3.8.3 | 3.8.3 | — | 不动 | — |
| ZXing.Net | 0.16.11 | 0.16.11 | — | 不动（维护模式） | — |
| System.Drawing.Common（仅测试） | 11.0.0-rc.3 | **11.0.0** | 2026-11-10 | 升级（P0） | 低 |
| Microsoft.Windows.SDK.BuildTools（传递） | 10.0.26100.4654 | 10.0.26100.9457 / 28000.2957 | 2026-09 | 可选（P2） | 低–中：打包工具行为 |

补充事实：

- 项目注释里写 WinML 2.5.96 "内含 ORT 1.27"，**实测是 ORT `1.28.3.20261013.1`**（`onnxruntime.dll` 文件版本），注释已过期。
- WinAppSDK 2.7.0 的 `Microsoft.WindowsAppSDK.ML` 依赖区间是 `[2.5.96, 3.0.0)`，与 2.5.103 兼容，不会打架。
- WinAppSDK 2.7.0 仍把 BuildTools 钉在 `10.0.26100.4654`；想用 9457 要显式加包版本。

---

## 3. 随包原生工具链

| 工具 | 当前版本（`tools-manifest.json`） | 上游最新 | 结论 |
|---|---|---|---|
| avifenc.exe | libavif **1.4.2**；aom **3.14.1**；SVT-AV1 **4.1.0**；zlib **1.3.2**；libpng 1.6.59 | libavif 1.4.2（已最新）；aom **3.15.3**；SVT-AV1 **4.3.0**；zlib **1.4** | **重建（P1）** |
| cjxl.exe | **0.12.0**（2026-07） | **0.13.0**（2026-11-11） | 升级（P1） |
| cwebp.exe | **1.5.0** | **1.6.0**（2025-06-30） | 升级（P1，修 `-mt` 回归） |
| cjpegli.exe | **0.11.2**（jpegli 自编译） | 无 release，仅 commit | 可选重建（P2） |
| ttc_jpegli.dll | jpegli commit `031a007`（2026-06） | google/jpegli HEAD（无 release） | 可选重建（P2） |
| deflate.dll | libdeflate **1.26** | 1.26 | 不动 |

### 3.1 为什么 avifenc 值得重建

- **libaom 3.15.x**：ABI 兼容 3.14，官方 CHANGELOG 提到分层图像编码的压缩效率与感知质量改进；AVIF 静图正是这条路径。
- **SVT-AV1 4.3.0**：官方 release notes 明确"同质量下周期效率 +5–8%、多线程运行时间 −10–11%"，另有屏幕内容工具和低延迟 tile 并行。应用的 `--codec svt` 是真实在用的。
- **zlib 1.4**：修复 `CVE-2026-85091` 等十余项问题；avifenc 读 PNG 时走 zlib 解码路径。虽然输入是自产 PNG（可信），但这是随包二进制的卫生问题。
- 现有 `scripts/build-avifenc.py` 把 libavif 1.4.2 的 pin 写死（SVT 4.1.0、aom 3.14.1、zlib 1.3.2），libavif 的 CMake 用 `LocalSvt.cmake` 一类文件钉 tag；升级要么改 libavif 的 pin，要么走 `ext/` 覆盖旁路（libpng 已经这么干过）。
- 升级后必须更新 `tools-manifest.json` 的 `version/versionDetail/sha256/sizeBytes`，并确认许可证集合没变。

### 3.2 cwebp 的具体证据

`NativeWebPEncoder.cs:81` 的实参：

```
{qualityArg} {methodArg} {iccArg} -mt "{tmpPng}" -o "{path}"
```

libwebp 1.6.0 的 NEWS 原文：`-mt returns same results as single-threaded lossless (regressed in 1.5.0)`。也就是说 1.5.0 + `-mt` 的产物可能随线程数变化；同一张图两次编码可能不是逐字节相同。升级后建议加一条"同输入连续 N 次编码 SHA256 相同"的判据。

### 3.3 cjxl 0.13 的取舍

- 收益：安全加固（解码/编码/插件）、无损压缩改进、JPEG 重建控制。
- 风险：上游把 0.13 标为 "evaluation release"；`--resampling` 等 CLI 参数面要实测（当前代码注释还写着"cjxl v0.11.2 只支持 1/2 两档"）。
- 升级动作：替换 `Resources/cjxl.exe` → 更新 manifest 哈希/版本 → 跑编码矩阵（quality 0.1–4.0、lossless、ICC、HDR）→ 对比体积/PSNR/耗时。

---

## 4. 模型与外部服务

| 项 | 现状 | 上游 | 结论 |
|---|---|---|---|
| PP-OCRv6 det/rec | medium，FP16 ONNX（29.7/36.6 MB），PaddleOCR **3.7.0** 产物 | 3.7.0（2026-06-11）仍是最新 tag；PP-OCRv6 是最新一代 | 不动 |
| PP-OCRv6 small / tiny | 未随包 | 官方有 9.6/20.4 MB（det/rec）档 | 可选：低配机加速档，不是升级 |
| PaddleOCR-VL-1.6 | 未使用 | 0.9B VLM，文档解析 SOTA | 不适合即时截图，暂不考虑 |
| Windows OCR | 系统兜底 | 随 OS | 保持 |
| 翻译 | LLM（OpenAI 兼容）→ 有道 → Edge/必应/MyMemory/Google | 服务端，无包版本 | 定期复测端点 |
| ffmpeg | 用户自备（PATH/设置项） | **9.1**（2026-11-20） | 加最低版本探测/文档说明 |
| 二维码 | ZXing.Net 0.16.11 | 最新 | 不动 |

> OCR 模型没有"新版本"可升：PP-OCRv6 就是 2026 年的当前代，3.7.0 是最后一个 release tag。真正的缺口是**韩文**（字典无谚文）和**低配机速度**（small/tiny 档），属能力扩展。

---

## 5. 能力面（当前实现 × 依赖 × 可升级点）

| 能力 | 当前实现 | 依赖 | 可升级点 |
|---|---|---|---|
| 屏幕捕获 | WGC + D3D11，FP16 HDR / BGRA8 SDR，多屏拼接，无边框，空闲池 | OS WGC API | 无第三方版本；随 OS 走 |
| 色彩管理 | 逐屏 ACM/ICC 探测、ICC 烘焙、scRGB/PQ、Rec.709/2020 | 自研 + OS | 无 |
| PNG | 自研 16-bit 编码 + zlib-ng，可选 libdeflate 1.26 | .NET / libdeflate | libdeflate 已最新 |
| JPEG LI | `ttc_jpegli.dll` 进程内主路径 + `cjpegli.exe` 回退 | jpegli commit | 可选重建（P2） |
| JPEG XL | `cjxl.exe` 子进程 | libjxl 0.12.0 | **0.13.0（P1）** |
| AVIF | NVENC 10-bit 直通 / MFT(QSV) / libaom / SVT-AV1；PQ 与 GainMap 两档 | NVENC 13.1 API、avifenc 内部组件 | **重建 avifenc（P1）** |
| WebP | `cwebp.exe` 子进程，`-mt` | libwebp 1.5.0 | **1.6.0（P1）** |
| TIFF | 自研托管编码 | — | 无 |
| HDR 增益图 | ISO 21496-1 + XMP，JPEG/AVIF 两路 | 自研 | 无 |
| OCR | PP-OCRv6 ONNX（WinML ORT 1.28.3，DirectML/CPU）+ Windows OCR 兜底 | WinML 2.5.96 / 模型 | WinML 2.5.103（P2） |
| 翻译 | LLM / 有道 / 四条免费端点，可全部关闭 | 外部 HTTP | 端点复测 |
| 二维码 | ZXing 多码解码 | ZXing 0.16.11 | 无 |
| 录制 | ffmpeg 子进程（GIF/WebP/APNG/MP4） | 用户 ffmpeg | 9.1 兼容验证 |
| UI | WinUI 3 / WinAppSDK 2.6.5 | WinAppSDK | **2.7.0（P1）** |
| 分发 | MSIX（x64，自包含）+ 便携 7z | BuildTools / MSIX | 9457（P2） |

---

## 6. 支持边界（不是"升级"，但会影响升级决策）

1. **最低系统 10.0.26100（24H2）**。WinAppSDK 本身支持到 Win10 1809，但产品用了 WGC HDR、`IsBorderRequired`、`graphicsCaptureWithoutBorder` 等 Win11 能力，降门槛要逐 API 加守卫并做真机矩阵，属产品决策，不建议混进本轮升级。
2. **MaxVersionTested 仍是 26100**，而实机是 26300（26H2）。这不影响运行，但商店的"兼容性"信号落后一档；可随下一次发版改成 26300（需要真机回归）。
3. **仅 x64**。ARM64 需要：原生编码器四件套 + jpegli/libdeflate 的 arm64 构建、MSIX arm64 包、WinML/ORT arm64 验证。收益是 Windows on ARM 市场，成本不低，单独立项。
4. **UI 只有 zh-CN / en-US 两套资源**；翻译语言与 UI 语言是两件事，别混。

---

## 7. 建议路线与验收判据

### P0（半天，独立提交）

- 改 `global.json` → `11.0.100`、`allowPrerelease: false`。
- 改 `Directory.Packages.props`：DI `11.0.0`、System.Drawing.Common `11.0.0`。
- `dotnet restore --force-evaluate` 刷新锁文件；构建 0 警告；`scripts/verify.ps1 -SkipPublishGates` 8 套件全绿。
- 预期：无行为变化，只是把"实际已在跑的 GA"写进台账。

### P1-1 cwebp 1.6.0（1 天）

- 替换 exe → 更新 `tools-manifest.json` 的版本/哈希/大小。
- 判据：`--encoding-tests` 全绿；同输入连续 5 次 `-mt` 编码 SHA256 一致；与 1.5.0 的体积差记录在案。

### P1-2 cjxl 0.13.0（1–2 天）

- 替换 exe；确认 `--version`、`--resampling`、`--effort`、`--lossless_jpeg` 等实参仍被接受。
- 判据：JXL 编码矩阵全过；同参数体积不劣化超过 2%；解码回读 PSNR/butteraugli 不低于基线。

### P1-3 avifenc 重建（2–3 天）

- 改 `scripts/build-avifenc.py` 的 aom/SVT/zlib pin（必要时用 `ext/` 覆盖）。
- 判据：SDR/HDR、aom/SVT、8/10-bit 全矩阵成功；同 CRF 体积与耗时对比表；`--codec svt` 真走到 SVT；更新 manifest 与许可证清单。

### P1-4 WinAppSDK 2.7.0（2–3 天）

- 只升这一个包，不同批其它改动。
- 判据：8 套件 + 发布门禁；MSIX 安装/启动/托盘/热键/Toast/Mica；包体积变化；商店本地校验（`verify-package.ps1`）。

### P2

- WinML 2.5.103：等 1–2 周，观察上游 issue；升级后只跑 OCR 套件 + 真机 OCR 样张。
- BuildTools 9457：与下一次 MSIX 发版一起试；重点看 makepri/PRI 与本地化显示名。
- SDK 28000：等目标系统真的到 26H1 再谈；现在升只会抬高编译面，拿不到运行时 API。

---

## 8. 台账/文档需要同步的失真点

| 位置 | 现在写的 | 实际 |
|---|---|---|
| `global.json` | SDK `11.0.100-rc.2...` | 实际解析 `11.0.100` GA |
| `Directory.Packages.props` WinML 注释 | "2.4.89 / ORT 1.27" | 版本 2.5.96，ORT **1.28.3** |
| `docs/architecture-design.md` | "WindowsAppSDK 2.5.1" | 2.6.5 |
| `README.md` | Windows 11 24H2+ | 与清单一致；但 MaxVersionTested 未跟进 26300 |
| `NativeJxlEncoder.cs` 注释 | "cjxl v0.11.2 只支持 1/2 两档" | 随包已是 0.12.0；升 0.13 前需重测 |

---

## 9. 来源

- .NET releases index：https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/releases-index.json
- NuGet flat-container / registration：`https://api.nuget.org/v3-flatcontainer/<id>/index.json`
- Windows App SDK 2.7.0 release notes：https://learn.microsoft.com/windows/apps/windows-app-sdk/release-notes/windows-app-sdk-2-0
- Windows SDK release notes：https://learn.microsoft.com/windows/apps/windows-sdk/release-notes
- libjxl 0.13.0：https://github.com/libjxl/libjxl/releases/tag/v0.13.0
- libwebp NEWS（1.6.0 的 `-mt` 回归修复）：https://chromium.googlesource.com/webm/libwebp/+/refs/heads/main/NEWS
- libavif CHANGELOG：https://aomedia.googlesource.com/libavif/+/refs/heads/main/CHANGELOG.md
- libaom tags（3.15.3）：https://gitlab.com/webmproject/libaom/-/tags
- SVT-AV1 CHANGELOG（4.3.0）：https://gitlab.com/AOMediaCodec/SVT-AV1/-/blob/master/CHANGELOG.md
- zlib 1.4：https://zlib.net/
- PaddleOCR / PP-OCRv6：https://www.paddleocr.ai/main/en/version3.x/algorithm/PP-OCRv6/PP-OCRv6.html
- FFmpeg 9.1：https://ffmpeg.org/download.html

---

## 10. 执行状态（2026-12-02）

已按本报告落地并验证：

- **.NET / NuGet**：`global.json` → `11.0.100`（`allowPrerelease: false`）；`Microsoft.Extensions.DependencyInjection`、`System.Drawing.Common` → `11.0.0`；`Microsoft.WindowsAppSDK` → `2.7.0`；`Microsoft.Windows.AI.MachineLearning` → `2.5.103`。5 个 `packages.lock.json` 已刷新并锁定。
- **原生工具**：
  - `cwebp.exe` 1.6.0（自编译，VS 18 x64 Release，SIMD；修复 1.5.0 `-mt` 无损结果回归）；
  - `cjxl.exe` 0.13.0（官方 `jxl-x64-windows-static.zip`）；
  - `avifenc.exe` 重建：libavif 1.4.2 + aom 3.15.3 + SVT-AV1 4.3.0 + zlib 1.4 + libpng 1.6.59。
  - `tools-manifest.json` 的 version/versionDetail/sha256/sizeBytes 已全部回填，6 个工具哈希与实文件一致。
- **验证**：Release 构建 0 警告 / 0 错误；全量 8 套件 **3020 断言通过 / 0 失败**（`--unit-tests` 2291、`--color-tests` 291、`--encoding-tests` 23、`--service-tests` 4、`--ocr-tests` 74、`--qr-tests` 47、`--format-tests` 52、`--usability-tests` 238）；`--avif-caps --ffprobe` 实测 LibAom 420/422/444 与 8/10/12-bit、SvtAv1 420/≤10-bit 全部符合声明；cwebp `-q 90 -m 4 -mt`、cjxl SDR/HDR、avifenc aom/svt 冒烟均成功；色彩管线判据 3/3 通过。3 处外部判据（ICC ProfileID、lcms2 读回、TIFF/PNG 外部裁判）因本机缺 numpy/lcms 夹具未判。
- **构建脚本修正**：`scripts/build-avifenc.py` 补 `__main__` 入口（原文件只有 `main()` 定义，按文档执行不会跑）；补 `-DFETCHCONTENT_SOURCE_DIR_LIBAOM` 覆盖（libavif 1.4.2 只设 `..._AOM`，ext/aom 会被静默忽略）；`vcvarsall` 探测改用短 PATH，避免长 PATH 触发 cmd 8191 字符上限。
- **遗留说明**：cwebp 构建时在构建树内给 libwebp `cmake/cpu.cmake` 的 SIMD 探测加了空列表保护（CMake 4.4 + MSVC 会把 `NOTFOUND` 当源文件）；SVT-AV1 4.3.0 仍只支持 4:2:0/≤10-bit，与现有能力表一致；cjxl 0.13.0 上游仍标 evaluation release，已按生产参数实测通过。

---

## 11. 收盘复核（2026-12-02，提交后）

- **NuGet 直接依赖**：除 WinML 外均为当前最新 stable。WinML 最新 stable 是 `2.6.93`（ORT 1.30.1），但 WindowsAppSDK `2.7.0` 的 `Microsoft.WindowsAppSDK.ML.targets` 有精确版本守卫，要求 `_WindowsAppSDKMLExpectedAIMLPackageVersion = 2.5.96`；实测升到 `2.6.93` 会在 App 构建阶段报 “requires ... 2.5.96, but 2.6.93 was resolved”。`2.5.103` 是当前构建链已验证可用的版本，不能仅凭 NuGet 最新版继续上调。
- **原生工具**：`libavif 1.4.2`、`libaom 3.15.3`、`zlib 1.4`、`libpng 1.6.59`、`libwebp 1.6.0`、`libjxl 0.13.0` 已是各自上游最新。收盘时曾有三项未跟进，均已在同日收尾完成（详见 §12）：
  - SVT-AV1 已从 `v4.3.0` 升到 `v4.3.1`，`avifenc.exe` 已 clean rebuild；
  - libdeflate 已从 `v1.26` 升到 `v1.27`，`deflate.dll` 已重建成 191,488 B；
  - google/jpegli 已按 HEAD `c7d342c` 重建 `cjpegli.exe` 与 `ttc_jpegli.dll`，逐字节门禁 15/15 通过。
- **清单元数据**：本轮修正 `tools-manifest.json` 的 `cjxl.exe.version`（`0.12.0` → `0.13.0`）及 avifenc/cjxl/cwebp 的 `licenseDetail` 版本串；三枚二进制未改动，SHA256/大小不变。

---

## 12. 三项原生依赖收尾（2026-12-02，同日晚间）

用户确认“直接更新、在新版本上构建”后，§11 列出的三项落后依赖已全部重建并替换进 `src/TrueToneCap.Core/Resources/`：

| 件 | 最终版本 | 大小 | SHA256 |
|---|---|---|---|
| `avifenc.exe` | libavif 1.4.2；aom 3.15.3；**SVT-AV1 4.3.1**；zlib 1.4；libpng 1.6.59 | 17,007,616 B | `11e4df12663eb871fe1f7eaf5acd3f1e17be05cc10886b3ec8806f3d5e2b6c10` |
| `deflate.dll` | **libdeflate 1.27**（commit `1b173899`） | 191,488 B | `fd57144c28dcc8735980049ccfee24a27a0794817a1fa3f0ce310c3f94889d5a` |
| `cjpegli.exe` | google/jpegli **HEAD `c7d342c`** | 760,320 B | `9a430b383016993650a338483bca1c34fd3487b10e5721211423139210228866` |
| `ttc_jpegli.dll` | google/jpegli **HEAD `c7d342c`**（shim `0.12.0-shim1`） | 732,672 B | `90e94a3cc7a7dad7707b068817c1e6277acd4792efdeaa3a7336d32168604a0f` |

**SVT-AV1 4.3.1 的构建坑（已写进 manifest）**：替换 `ext/SVT-AV1` 整树后，tar 内文件 mtime 早于旧 Ninja 对象，libavif 的 `codec_svt.c` 没有重编译，首次增量产物在 `--codec svt` 打印 config 后以 `0xC0000005` 崩溃。删除 `build/` 做 clean rebuild 后，`--version` 为 `1.4.2 (aom v3.15.3, svt v4.3.1)`，aom 4:4:4 与 SVT 4:2:0 冒烟均成功。SVT 仍只支持 4:2:0/≤10-bit，`--yuv 444` 仍报 `Only support 420 now`。

**libdeflate 1.27**：新增 `scripts/build-libdeflate.py`，从 `v1.27` 源码构建 `libdeflate_shared`；`dumpbin /exports` 已核对 `libdeflate_alloc_compressor` / `free_compressor` / `zlib_compress_bound` / `zlib_compress` 导出。旧件备份在 `.workbuddy-ai/native-2026-12-02/old/deflate-1.26.dll`。

**jpegli HEAD**：`cjpegli.exe` 与 `ttc_jpegli.dll` 同树同参重建；末尾逐字节门禁 **15/15 PASS**（12 参数组合 + ICC 回读 3 例）。二进制字符串扫描 0 处 `libpng` / `libjpeg-turbo` 版本串，链接闭包仍为 `jpegli-static + jpegli_extras-internal + jpegli_threads + jpegli_cms + hwy + lcms2`，没有把 jpegli 钉的旧版 libpng 1.6.47 / libjpeg-turbo 2.1.5.1 带进来。

**验证**：

- Release 构建 0 警告 / 0 错误。
- `TrueToneCap.Tools --avif-caps --ffprobe` 实测：`avifenc` 自报 `1.4.2 (aom [enc/dec]:v3.15.3, svt [enc]:v4.3.1)`，SVT-AV1 已编译进二进制；SvtAv1 实测 420 / ≤10-bit / HDR，LibAom 实测 420/422/444 / ≤12-bit / HDR，与静态能力表一致。
- 全量 8 套件 **3020 断言通过 / 0 失败**（unit 2291 / color 291 / encoding 23 / service 4 / OCR 74 / QR 47 / format 52 / usability 238；unit 套件 1 项跳过，本机无 AV1 MFT 编码器）。
- 外部判据：色度旋钮、参数扫描、色域深度、Ramp、CICP、JPEG ICC 回读、ICC 矩阵、AV1C、审计回环、自产 ICC lcms2 读回、NVENC 矩阵/摆幅均通过；`icc_profile_id_check.py` 因候选 ICC 无 ProfileID、`tiff_png_referee.py` 因本机缺 numpy 未判——**2 处未判，不是通过**。
- 测试宿主的 `native/` 里曾留有 2026-11-12 的旧 `ttc_jpegli.dll`（731,136 B）。`NativeLibraryResolver` 对已存在的 native 文件直接跳过，导致第一轮全量校验实际加载的是旧 DLL。删除所有与 `Resources/` 哈希不一致的 native 陈旧副本后重跑，Test Release 的 `native/ttc_jpegli.dll` 已为 732,672 B、SHA256 与 Resources 一致，第二轮全量校验才真正覆盖新 DLL。这正是 `scripts/build-cjpegli.py` 反复提示“删除 bin 下陈旧副本”的原因。

