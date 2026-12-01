# ARM64（Windows on ARM）可行性评估 — 2026-12-02

- 评估对象：`main @ c5d54dd`（0.3.20）
- 评估方式：真实交叉编译 spike（独立 git worktree，不改仓库）＋ NuGet 包内架构资产核对＋ Store/WACK 规则核对＋上游 ARM64 构建能力检索
- 结论先行：**App 本身能编译出 ARM64；但"能发布到商店的 ARM64"不是加一个 RID 的事。WACK 规定 ARM 包只能含 ARM 二进制，5 个随包原生工具必须全部重编。技术上可行，工程量大，建议先做 2–3 天 spike，再决定是否立项。**

---

## 1. 已经证实的部分（可编译）

在 `HEAD=c5d54dd` 的独立 worktree 里做交叉编译，不改工作区：

| 项目 | 结果 |
|---|---|
| `TrueToneCap.Core`（`-p:PlatformTarget=arm64`） | **0 警告 / 0 错误** |
| `TrueToneCap.App`（`-p:Platform=arm64 -p:RuntimeIdentifier=win-arm64 -p:SelfContained=true -p:WindowsAppSDKSelfContained=true`，Debug） | **0 警告 / 0 错误**，耗时 5m54s |
| 产物 PE 架构 | `TrueToneCap.exe` / `TrueToneCap.dll` 均为 `0xAA64` |
| HLSL 着色器 | 用 x64 `fxc.exe` 正常编译（字节码与架构无关） |
| PRI / XAML 资源 | 正常生成，无 XAML 编译器架构报错 |

依赖包本身已经带 ARM64 资产（本机 NuGet 缓存实测）：

| 包 | ARM64 资产 |
|---|---|
| `Microsoft.Windows.AI.MachineLearning 2.5.96` | `runtimes/win-arm64`：`onnxruntime.dll` 22.78 MB、`DirectML.dll` 17.75 MB、`Microsoft.Windows.AI.MachineLearning.dll` |
| `Microsoft.Graphics.Win2D 1.4.0` | `runtimes/win-arm64/native/Microsoft.Graphics.Canvas.dll` 2.19 MB |
| `Microsoft.WindowsAppSDK.Runtime 2.6.5` | `tools/MSIX/win10-arm64`：WindowsAppRuntime 2 的 4 个 MSIX（主包 47.24 MB） |
| `Vortice.Direct3D11 / DXGI` | 纯托管，无 `runtimes/` 架构资产 |
| PaddleOCR ONNX 模型 | 与架构无关 |

代码侧的两个好消息：

- `PixelOps` 已有 `AdvSimd`（NEON）分支（至少 Alpha 修复路径），不是纯 x64 intrinsics；其余路径走 `Vector<T>` 的 JIT 自动向量化。
- `NvEncoderNative.IsAvailable` 对 `NativeLibrary.Load("nvEncodeAPI64.dll")` 有 `try/catch`，ARM64 上会自然返回 false；`MftEncoderNative` 走 COM，探不到 AVIF MFT 也会 false；`JpegLiNative` 对 DLL 装载失败有回退到 `cjpegli.exe` 的 catch。

---

## 2. 真正卡住的是什么

### 2.1 Store 认证：ARM 包不能带 x64 二进制

这是最硬的一条。Windows App Certification Kit 的 **Platform appropriate files** 测试原文：

> If the Target Processor Architecture for your app is Arm processor type, the app package must only contain Arm binary or image type files. If the package contains x64 or x86 binary or image type files, it will fail the test.

所以"ARM64 包 + x64 小工具靠 Prism 跑"这条捷径**不能上商店**。现在 `native/` 下的 5 个文件全是 x64：

| 文件 | 现状 | ARM64 需要 |
|---|---|---|
| `avifenc.exe` | x64，自编译 libavif 1.4.2 + aom 3.14.1 + SVT 4.1.0 | ARM64 重编（最难） |
| `cjxl.exe` | x64，官方 0.12.0 预编译 | ARM64 重编（需自建 libjxl） |
| `cwebp.exe` | x64，官方 1.5.0 | ARM64 重编（libwebp CMake 支持） |
| `cjpegli.exe` | x64，自编译 jpegli | ARM64 重编 |
| `ttc_jpegli.dll` | x64，自编译 shim | ARM64 重编（ARM64 进程不能加载 x64 DLL） |
| `deflate.dll` | x64，libdeflate 1.26 | 可 ARM64 重编，或直接不带（回退 zlib-ng） |

本机交叉编译 App 时，`CopyNativeToolsToDevOutput` 已经把上面这批 x64 文件原样复制进 ARM64 输出目录——**能编译，但装到 ARM 机上这些功能会逐个失败或走到 x64 子进程（商店不允许）**。

### 2.2 本机工具链缺 ARM64 编译器

- VS 18 已装，但 `VC\Tools\MSVC\14.51.36231\bin\Hostx64\` 下只有 `x64`、`x86`，**没有 `arm64`**。
- `HostArm64\arm64` 只有 ASAN 运行库与 `llvm-symbolizer.exe`，没有 `cl.exe`。
- Windows SDK 的 arm64 库和工具是齐的（`Lib\10.0.26100.0\um\arm64`、`bin\10.0.26100.0\arm64`）。
- 需要装 VS Installer 的 **MSVC ARM64 生成工具**（`Microsoft.VisualStudio.Component.VC.Tools.ARM64`）组件，约 2 GB。

### 2.3 原生工具链的 ARM64 构建难度

| 组件 | 难度 | 说明 |
|---|---|---|
| libdeflate | 低 | 纯 C，CMake，可选；不带也能跑 |
| libwebp / cwebp | 低–中 | CMake `-A ARM64`，NEON 支持成熟 |
| libjxl / cjxl | 中 | ConanCenter 已有 `Windows armv8 / msvc` 的 0.13.0 包，说明可建；但需要自建 brotli/highway/lcms/libpng 依赖链 |
| jpegli + ttc_jpegli.dll | 中 | highway 支持 ARM64；难点是**逐字节对照门禁必须在 ARM64 机器上跑**（x64 机器加载不了 ARM64 DLL） |
| avifenc | **高** | libavif + libaom + SVT-AV1 三套；aom 官方 MSVC 文档只给 x64 示例，ARM64 需自行调 CMake；SVT 的 vcpkg 端口声明支持 arm64，但 VS 2026 + SVT 在 Windows 上已有"高失真"问题记录，优先做 **aom-only** 版本 |

### 2.4 本机没有 ARM64 实机

- 当前只有 x64 台式机；ARM64 产物无法在本机运行。
- 单元测试可以交叉编译，但**不能在 x64 上跑 ARM64 测试**。
- GitHub Actions 的 `windows-11-arm`（若可用）只能覆盖构建与无 GUI 单测；WGC 捕获、HDR、无边框、Win2D 合成、DirectML OCR 都必须真机。
- 最低验证硬件：Snapdragon X Elite / X2 笔记本，或二手 Windows Dev Kit 2023（8cx Gen 3）。后者便宜，但 HDR/GPU 能力更弱，只能做功能验证。

### 2.5 MSIX / 发布链的硬编码

| 位置 | 现状 | ARM64 要改 |
|---|---|---|
| `Directory.Build.props:34` | 全局 `PlatformTarget=x64` | 按 `$(Platform)` 映射 |
| `TrueToneCap.App.csproj:7,11` | 写死 `win-x64` / `x64` | 条件 RID / Platform |
| `Package.appxmanifest:34` | `ProcessorArchitecture="x64"` | 按架构生成 manifest（不能靠 MSBuild 展开） |
| `Publish.ps1:25` | 默认 `win-x64`；打包名/校验按 x64 | `-Arch`，原生件按架构校验 |
| `pack.ps1:99` | 文件名写死 `win-x64` | 架构参数 |
| `verify-msix.ps1:48,61,69` | 找 `\x64\makeappx.exe` | 宿主机 x64 工具可用，但产物架构要区分 |
| `packages.lock.json` | 只有 x64 目标段 | 增加 `win-arm64` 段；`--locked-mode` 需同步 |
| CI `.github/workflows` | `runs-on: [self-hosted, Windows, X64]` | 增加 ARM64 runner 或 build-only job |
| 符号包 | `MsPdbCmf.exe` x64 宿主工具 | 预计可用（PDB 与架构无关），需实测 |

### 2.6 功能面对 ARM64 的天然退化

| 能力 | ARM64 现实 |
|---|---|
| NVENC 10-bit AVIF | **没有**。NVIDIA 没有 Windows ARM64 GPU/驱动；`nvEncodeAPI64.dll` 不存在 |
| Intel QSV | **没有**。ARM 机器没有 Intel 核显 |
| 系统 MFT 硬件 AVIF | 取决于 Qualcomm 是否注册 AV1 编码 MFT；不能假设有 |
| 软件 AVIF | 唯一可靠路径；4K HDR 编码会比 x64 dGPU 慢很多，除非 aom ARM64 NEON 调好 |
| OCR | WinML 有 ARM64 ORT/DirectML；DirectML 在 Adreno 上是否可用未验证，最坏回退 CPU（PP-OCRv6 medium 单张可能 0.3–1s+） |
| WGC HDR 捕获 | 理论可行，但 Adreno + 特定面板组合未验证；无边框许可同样未验证 |
| Win2D 合成 | 有 ARM64 原生 DLL，风险低 |
| 录制 | 依赖外部 ffmpeg；ARM64 ffmpeg 需用户自备，或用 x64 版跑 Prism（商店不管外部工具，但体验差） |

---

## 3. 工作量与路线

### 方案 A：只做"能跑"的 ARM64 预览（不上商店）

- ARM64 托管 App + x64 原生工具靠 Prism 子进程跑；`ttc_jpegli.dll` 禁用，走 `cjpegli.exe`。
- 1–2 周可出 sideload 包。
- **不能提交商店**（WACK 架构规则），只能内部/预览渠道；不建议作为产品路线。

### 方案 B：可上商店的原生 ARM64（推荐先 spike 再决定）

| 阶段 | 内容 | 工期（1 人） |
|---|---|---|
| S0 Spike | 装 VS ARM64 工具链；编 libdeflate + libwebp；编 jpegli shim 并在 ARM64 上跑字节门禁；编 aom-only avifenc | 2–3 天（有实机）/ 1 周（等设备） |
| S1 构建系统 | Platform/RID/manifest/publish/pack/CI 多架构化 | 3–5 天 |
| S2 原生工具 | cjxl、cwebp、cjpegli、ttc_jpegli、avifenc 全量 ARM64；manifest 双架构哈希/许可 | 10–15 天 |
| S3 代码守卫 | NVENC/QSV 早退、jpegli 架构判断、日志记录架构、测试补判据 | 3–5 天 |
| S4 真机验收 | 捕获/HDR/无边框/OCR/编码/托盘/热键/Toast/长稳 | 5–10 天 |
| S5 商店 | msixbundle（x64+arm64）、符号、Partner Center 校验、灰度 | 2–3 天 |
| **合计** | | **4–6 周**（顺利）／6–8 周（含 avifenc/SVT 踩坑） |

### 方案 C：不做原生，继续发 x64

Windows 11 ARM 自带 x64 仿真（24H2 起 Prism 还支持 AVX/AVX2），现有 x64 MSIX 在 ARM 设备上**按机制可以安装运行**，代价是 CPU 密集路径（OCR、AVIF 编码、启动）变慢、耗电增加。若没有大量 ARM 用户投诉，这是成本最低的现状。

> ⚠️ "x64 包在 ARM 上可运行"目前是机制推断，未实机验证；商店是否向 ARM 设备下发 x64 包也需在 Partner Center 确认。

---

## 4. 风险清单（按严重度）

| 风险 | 概率 | 影响 | 缓解 |
|---|---|---|---|
| WACK 拒绝 ARM 包内的 x64 二进制 | 确定 | 阻断商店 | 必须原生 ARM64 工具，无捷径 |
| 没有 ARM64 实机，验收做不了 | 高 | 阻断发布 | 借/买 Snapdragon 设备；先做 build-only |
| aom/SVT ARM64 MSVC 构建失败或性能差 | 中高 | AVIF 不可用/很慢 | 先 aom-only；SVT 作为可选后端；保留 x64 版给 x64 用户 |
| jpegli ARM64 字节门禁无法在 x64 上跑 | 高 | 无法确认产物一致 | 必须在 ARM64 设备上跑门禁；或先禁用进程内 DLL，仅用 exe |
| DirectML 在 Adreno 不可用 | 中 | OCR 变慢 | CPU EP 兜底 + Windows OCR；后续接 QNN EP |
| WGC HDR / 无边框在 ARM 上异常 | 中 | 核心卖点缺失 | 真机验证；失败则明确降级 SDR，不带病发布 |
| 双工具链维护成本 | 高 | 长期拖慢每次升级 | 只维护 aom-only avifenc；脚本参数化；CI 矩阵 |
| MSIX/manifest/锁文件/CI 改造遗漏 | 中 | 包装不上/CI 红 | 按 §2.5 清单逐项改；先出未签名包本地装 |
| 体积与上传 | 低 | 商店包更大 | msixbundle 按架构分发；arm64 包不带 x64 工具 |

---

## 5. 建议

**不建议现在直接立项"完整 ARM64 支持"。** 理由：

1. 现有 x64 包在 Windows on ARM 上可通过 Prism 运行，原生 ARM64 主要收益是性能/续航，不是"从不能用到能用"。
2. 商店认证把 x64 助手这条路堵死，5 个原生工具必须全部重编；其中 avifenc（aom/SVT）是明显的长尾。
3. 本机没有 ARM64 实机，连 jpegli 的字节门禁都跑不了；没有真机就无法按项目一贯的"真机验收"标准交付。
4. 产品的差异化能力（NVENC 10-bit HDR AVIF、x64 dGPU 加速）在 ARM 上本来就不存在，移植后是"功能打折版"。

**建议动作（低成本、可逆）：**

1. **2–3 天桌面 spike**：安装 VS ARM64 工具链，先编 `libdeflate` + `libwebp`（最快验证工具链），再编 jpegli shim；只编不发布。
2. **借一台 Snapdragon X 设备**跑现有 x64 包，记录启动、截图、OCR、AVIF 编码耗时；同时验证 WGC HDR/无边框。
3. 若 spike 全过且实机数据说明"值得"，再按方案 B 立项；否则把 ARM64 记为"已评估、暂不支持"，在 README/商店页写清"Windows on ARM 通过 x64 仿真运行"。

**Go / No-Go 判据（spike 结束时就该有答案）：**

- libwebp/libdeflate ARM64 能否在 1 天内编出并跑通 `-version` / 编码样例？
- jpegli shim ARM64 的 12 组逐字节门禁能否在实机上全过？
- aom-only avifenc ARM64 编一张 4K HDR AVIF 能否在可接受时间（比如 < 8s）完成？
- WGC HDR 捕获 + 无边框在目标设备上是否正常？
- PP-OCRv6 在 CPU/DirectML 下单张是否 < 1.5s？
- 以上任意两项为否 ⇒ 不做原生 ARM64，继续 x64 + 仿真。

---

## 6. 参考

- WACK Platform appropriate files（Arm 包只能含 Arm 二进制）：https://learn.microsoft.com/en-us/windows/uwp/debug-test-perf/windows-app-certification-kit-tests
- MSIX 多架构与 bundle：https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/app-package-requirements
- Prism x64 仿真与 AVX/AVX2（24H2+）：https://learn.microsoft.com/en-us/training/modules/introducton-to-arm-surface/3-how-surface-with-arm-works
- libjxl 0.13.0 的 Windows armv8 MSVC 构建记录（ConanCenter）：https://conan.io/center/recipes/libjxl
- SVT-AV1 vcpkg 端口支持 arm64：https://vcpkg.io/en/package/svt-av1
- MSVC ARM64 工具链与 `/arch:armv8.x`：https://learn.microsoft.com/en-us/cpp/build/reference/arch-arm64
- libaom MSVC 构建文档（x64 示例，ARM64 需自行配置）：https://aomedia.googlesource.com/aom.git/
