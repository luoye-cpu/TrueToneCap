// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 TrueToneCap contributors
// TrueToneCap.Core/Encoding/AvifEncoderCapabilities.cs
// AVIF 编码器能力表 —— 集中声明各编码器"能做什么"。
//
// 为什么需要它：
//   重构前，各编码器的能力边界**散落在注释与实现细节里**（NVENC 走 NV12/ARGB 输入、MFT 转 NV12、
//   avifenc 的 --yuv 参数、HDR 路径硬编码 --depth 10），没有任何一处能回答"这个编码器支持 444 吗？支持 10-bit 吗？"。
//   结果是：用户选了硬件加速 + 444，代码默默忽略请求，出来的东西与预期不符且无提示。
//
//   现在统一到这张表：UI 依据它决定哪些选项可用、选择器依据它协商实际使用的色度/位深、
//   Auto 模式依据它挑选"既可用、又满足当前需求"的编码器（硬件优先）。

namespace TrueToneCap.Core.Encoding;

/// <summary>AVIF 编码器种类（对应设置里的单一"AVIF 编码器"下拉）。</summary>
public enum AvifEncoderKind
{
    /// <summary>自动：优先硬件，其次软件；并兼顾色度/位深需求。</summary>
    Auto,
    /// <summary>avifenc 软件路径（其内部编码器交给 avifenc 自己挑，通常即 libaom）。</summary>
    Avifenc,
    /// <summary>Intel QSV / Windows MFT 硬件路径（经 NV12，仅 4:2:0）。</summary>
    Qsv,
    /// <summary>libaom：参考实现，兼容性最好，支持全色度。</summary>
    LibAom,
    /// <summary>SVT-AV1：面向多核优化，同画质通常快于 libaom（需 avifenc 编译时启用）。</summary>
    SvtAv1,
    /// <summary>NVIDIA NVENC 硬件路径。</summary>
    Nvenc,
}

/// <summary>一个 AVIF 编码器的能力。</summary>
/// <param name="Kind">编码器种类。</param>
/// <param name="DisplayName">UI 显示名。</param>
/// <param name="IsHardware">是否硬件加速。</param>
/// <param name="Supports420">是否支持 4:2:0。</param>
/// <param name="Supports422">是否支持 4:2:2。</param>
/// <param name="Supports444">是否支持 4:4:4。</param>
/// <param name="MaxBitDepth">该编码器可达的位深上限。SDR 路径取 min(MaxBitDepth, 16)；
/// HDR 路径以 <see cref="AvifEncoderCapabilities.HdrBitDepth"/> 为**下限**、以本值为上限
/// （见 <see cref="AvifEncoderCapabilities.HdrBitDepthFor"/>）—— 2026-09-25 前 HDR 被无条件钉在 10，
/// 于是声明了 12 的软件编码器在 HDR 下永远选不到 12。软件 16 走 AVIF 1.2 的
/// Sample Transform（12+4 默认 / 8+8 8-bit 基础主图）。</param>
/// <param name="UiNote">只有这个编码器才成立的使用限制，供<b>灰字提示行</b>显示。
/// 2026-09-25（用户口径）：下拉项文字只留编码器名，"软件/硬件""固定码率"这类说明一律走灰字，
/// 所以它们必须有个结构化的存放处，而不是塞回 <paramref name="DisplayName"/> 的括号里。</param>
public sealed record AvifEncoderCaps(
    AvifEncoderKind Kind,
    string DisplayName,
    bool IsHardware,
    bool Supports420,
    bool Supports422,
    bool Supports444,
    int MaxBitDepth,
    string UiNote = "");

public static class AvifEncoderCapabilities
{
    public static readonly IReadOnlyDictionary<AvifEncoderKind, AvifEncoderCaps> Table =
        new Dictionary<AvifEncoderKind, AvifEncoderCaps>
        {
            // 软件：色度与位深最灵活，代价是速度
            // 注：MaxBitDepth 是"该编码器可达的位深上限"，两条路径的实际取值不同：
            //   · SDR：min(MaxBitDepth, 16)。软件 8/10/12 用 avifenc 的 --depth；
            //     16 用 AVIF 1.2 的 Sample Transform（--depth 12,4 默认 / 8,8 兼容档，
            //     12-bit 或 8-bit 主图 + 隐藏残差图，解码合成 16-bit）；
            //     NVENC 靠 outputBitDepth（2026-09-17 接通，8-bit 输入由硬件升到 10-bit）；
            //     QSV/MFT 仍受 NV12 输入限制 → 8。
            //   · HDR：至少 10，上限同样由软件 12/16、硬件 10 决定。
            // 分场景协商见 SdrBitDepthFor / HdrBitDepth。
            [AvifEncoderKind.LibAom] = new(
                AvifEncoderKind.LibAom, "libaom", IsHardware: false,
                Supports420: true, Supports422: true, Supports444: true, MaxBitDepth: 16),

            // ═══ SVT-AV1：本机【实测】能力（2026-09-19，内嵌 avifenc 换成自编译的 aom+svt 构建）═══
            // 判据（两条互相独立，都要求"读回 == 请求"）：
            //   ① 本仓库 AvifEncoderProbe：真编码 → 解析产物 av1C；
            //   ② scripts/precision/svt_caps_matrix.py：色度 × 位深九宫格 → 外部 ffprobe 读回 pix_fmt。
            // 实测矩阵（codec=svt，输入为管线真实使用的 8-bit / 16-bit PNG）：
            //            8-bit        10-bit       12-bit
            //   4:2:0    yuv420p ✅   yuv420p10le ✅   ❌
            //   4:2:2    ❌           ❌                ❌     全部 "Failed to encode image:
            //   4:4:4    ❌           ❌                ❌     Encoding of color planes failed"
            //   同一输入的 codec=aom 九宫格全绿 ⇒ 不是输入或容器的问题，是 SVT 这条路本身只到 4:2:0/10-bit。
            // ⇒ 声明必须是 420-only / ≤10-bit：若继续声明 422/444，协商会把广色度请求派给 SvtAv1，
            //   而 `--codec svt` 现在【真的】会下发（此前内嵌二进制没有 svt，GetCodecArg 静默回落 aom，
            //   所以声明错了也看不出来）。失败的编码会走 AvifFallbackHelper 回退 libaom，但那只是兜底，
            //   不是"选项可用"。
            // 与官方来源的口径差异（记录以免有人又把它改回全色度）：
            //   · libavif src/codec_svt.c 确实为 444/422 与 >10-bit 写了映射（444→HIGH_PROFILE，
            //     422 或 depth>10→PROFESSIONAL_PROFILE），SVT-AV1 User Guide 只声明独立 app 的 y4m 输入；
            //   · 本构建以 AVIF_LIBYUV=OFF 编译，libavif 交给 SVT 的输入格式因此受限。
            //   哪个是主因未定论 —— 但"本机产出什么"以实测为准（交接 §3 纪律：以独立实现读回的事实为准）。
            [AvifEncoderKind.SvtAv1] = new(
                AvifEncoderKind.SvtAv1, "SVT-AV1", IsHardware: false,
                Supports420: true, Supports422: false, Supports444: false, MaxBitDepth: 10),

            // avifenc 通用软件入口：不传 --codec，由 avifenc 自选（本机解析到 aom）
            // ⇒ 实测与 LibAom 同档：420/422/444 全色度、≤12-bit 单码流；16-bit 走 12+4/8+8 Sample Transform
            [AvifEncoderKind.Avifenc] = new(
                AvifEncoderKind.Avifenc, "avifenc（软件 · 由 avifenc 自选编码器）", IsHardware: false,
                Supports420: true, Supports422: true, Supports444: true, MaxBitDepth: 16),

            // 硬件：快，但受输入格式限制
            // NVENC：AV1 硬件编码器仅支持 4:2:0（NVENC Application Note 官方能力表：
            // 4:2:2 编码仅 H.264/HEVC 在 Blackwell 支持，AV1 任何代际都无 422 管线；
            // 实测 RTX 5080 EncodePicture 返回 0x0C UNSUPPORTED_PARAM）。4:2:2 请求
            // 由协商直接落到 libaom（软件真 422），不再白走 NVENC 失败回退。
            // ═══ 位深：10-bit 已于 2026-09-17 接通 ═══
            // 输出位深由 NV_ENC_CONFIG_AV1.outputBitDepth（NV_ENC_CONFIG + 280，
            // 由 MSVC offsetof 实测）决定，与输入 bufferFormat 无关。
            // nvEncodeAPI.h 原文："HW will do the bitdepth conversion internally from
            // inputBitDepth -> outputBitDepth if bit depths differ. Support for 8 bit
            // input to 10 bit encode conversion only"
            // ⇒ 输入仍是 8-bit ARGB，硬件内部升到 10-bit，不必改用 ARGB10/P010 输入。
            // 🔬 实测（RTX 5080 / 驱动 616.56，Test_Nvenc_Av1TenBit）：
            //   8-bit 输入 + outputBitDepth=10 → AV1 序列头 bitDepth=10，
            //   经 ffprobe 独立确认 pix_fmt=yuv420p10le。
            // 🔬 实测（RTX 5080 / SDK 13.1，交接文档 §3 阶梯判据）：
            //   · 8-bit 输入 + outputBitDepth=10 → 序列头确实写 10-bit，但解码亮度是
            //     **完美的 4 级台阶** ⇒ 只是容器级升位深，源精度仍 8-bit。
            //   · ARGB10 输入 + inputBitDepth = outputBitDepth = 10 → 解码出**真 10-bit 斜坡**
            //     （64 带源还原 60 级、同值平均连续带 1.07）⇒ 硬件吃得了真 10-bit 输入。
            // ⚠ 勘误：本文件曾据"只换 bufferFormat 为 ARGB10 → 序列头仍 8-bit"判定
            //   "ARGB10 无效"。该推论**错误**（当时 outputBitDepth 还是 preset 默认的 8，
            //   inputBitDepth / outputBitDepth 必须配套），已由交接文档 §3 推翻。
            //   本仓库任何位置再出现"ARGB10 无效"一律以 §3 为准。
            // 真 10-bit 输入通路见 NvencAvifBackend.EncodeArgb10Async（SupportsTrue10BitInput）。
            [AvifEncoderKind.Nvenc] = new(
                AvifEncoderKind.Nvenc, "NVIDIA NVENC", IsHardware: true,
                Supports420: true, Supports422: false, Supports444: false, MaxBitDepth: 10),

            // QSV / MFT：输入被转成 NV12（8-bit 4:2:0）。改用 P010 即具备 10-bit 能力，
            // 同样属于"实现未接线"而非硬件限制。
            // ═══ 2026-09-19：显示名必须写清"质量滑块在这条路上不起作用"═══
            // 依据（MftEncoderNative.ConfigureMft）：输出媒体类型恒写
            // MF_MT_AVG_BITRATE = 10_000_000，且从不设置码率控制模式 / 质量类属性，
            // 而调用方传下来的 crf 只用于回退 libaom 那一次（MftAvifEncode 里 crf 不进 MFT）。
            // ⇒ 能力表/UI 若不声明，用户拖质量滑块以为在调硬件编码，实际产物与滑块无关 ——
            //   正是本仓库反复出现的"参数写了没人读"。先由显示名如实声明（行为未变），
            //   真要接通见 MftEncoderNative 那条"何时该按 crf 推导码率"的注释。
            [AvifEncoderKind.Qsv] = new(
                AvifEncoderKind.Qsv, "Intel QSV / 系统 MFT", IsHardware: true,
                Supports420: true, Supports422: false, Supports444: false, MaxBitDepth: 8,
                UiNote: "走系统 MFT，码率固定 10 Mbps ⇒ 质量滑块对它不适用。"),
        };

    public static AvifEncoderCaps Caps(AvifEncoderKind kind) =>
        Table.TryGetValue(kind, out var c) ? c : Table[AvifEncoderKind.LibAom];

    /// <summary>把设置字符串解析为编码器种类；未知/空值回落 Auto（与 SettingsService 白名单一致）。</summary>
    public static AvifEncoderKind Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "avifenc" => AvifEncoderKind.Avifenc,
        "qsv" => AvifEncoderKind.Qsv,
        "libaom" => AvifEncoderKind.LibAom,
        "svtav1" => AvifEncoderKind.SvtAv1,
        "nvenc" => AvifEncoderKind.Nvenc,
        _ => AvifEncoderKind.Auto,
    };

    /// <summary>
    /// 把任意色度字符串收敛到 420/422/444；未知值按 420 处理。
    /// <para>为什么必须收敛：若把 "400" 之类的非法值原样透传，它会被一路带到
    /// avifenc 的 <c>--yuv</c> 参数上（原生侧行为未定义）。收敛后，
    /// 协商的返回值【恒为合法值】，调用方不必再自行校验。</para>
    /// </summary>
    private static string NormalizeChroma(string? chroma) =>
        chroma is "420" or "422" or "444" ? chroma : "420";

    private static bool SupportsChroma(AvifEncoderCaps c, string chroma) => chroma switch
    {
        "420" => c.Supports420,
        "422" => c.Supports422,
        "444" => c.Supports444,
        _ => false,   // 未知色度一律视为"不支持"，交由协商降级到 420
    };

    /// <summary>把期望色度协商到该编码器实际支持的范围内（444 → 422 → 420 依次降级）。</summary>
    public static string NegotiateChroma(AvifEncoderKind kind, string want)
    {
        var c = Caps(kind);
        want = NormalizeChroma(want);
        if (SupportsChroma(c, want)) return want;
        foreach (var fallback in new[] { "422", "420" })
            if (SupportsChroma(c, fallback)) return fallback;
        return "420";
    }

    // ═══ 2026-09-17 修复：位深协商必须区分 SDR / HDR，不能按编码器种类一刀切 ═══
    // 原实现是 Math.Min(want, MaxBitDepth)，与两条真实路径都不符：
    //   · SDR：软件输入虽是 8-bit PNG，但 avifenc 的 --depth 支持对 PNG 输入升采样 ⇒ 可达 10 / 12；
    //     硬件 NVENC 自 2026-09-17 起也支持 10-bit（outputBitDepth，输入仍是 8-bit ARGB），
    //     QSV / MFT 仍受 NV12 输入限制 ⇒ 8。
    //     旧代码对软件也按"恒 8"处理，于是请求 10-bit 时协商前后相等、连降级提示都不触发，
    //     日志却打"位深=10" —— 真正的静默改参数。
    //   · HDR：10-bit 是**下限**（PQ 的分层要求），上限仍由编码器能力决定（libaom 可到 12）。
    //     2026-09-25 之前这里与实现都写成"恒 10"，与能力表给 libAom 声明的 MaxBitDepth:12 矛盾
    //     ⇒ 用户想要更高精度时没有任何入口。现统一走 NegotiateBitDepth(hdr: true)。
    // 故改为按场景协商：SDR 取 SdrBitDepthFor（NVENC 10 / QSV 8 / 软件 10·12），
    // HDR 钳进 [HdrBitDepth, HdrBitDepthFor(kind)]。
    //
    // ⚠ 历史坑：本段注释曾长期写成"SDR 恒 8-bit"，而实现早已放开软件的 10/12-bit
    // （NativeAvifEncoder.GetDepthArg + SDR 路径拼 --depth）。注释与实现相反比没注释更危险 ——
    // 后来者会按注释去"修正"正确代码。改位深相关实现时必须同步本段。

    /// <summary>SDR 路径位深的**全局上限**：软件 avifenc 8/10/12，16 走 AVIF 1.2 的
    /// <c>--depth 12,4</c> Sample Transform；硬件 NVENC 10、QSV 8 由各自能力表钳制。</summary>
    public const int SdrMaxBitDepth = 16;

    /// <summary>
    /// HDR 路径位深的<b>下限</b>（不是恒定值）：PQ 曲线在 8/10-bit 下会明显分层，故 HDR 至少 10-bit。
    /// <para>2026-09-25 前它被当作"HDR 恒 10"用（<c>NegotiateBitDepth</c> 无条件返回本常数、
    /// 管线与 avifenc 命令行也各写一个字面量 10），于是<b>软件编码器可达的 12-bit 在 HDR 下根本选不到</b>
    /// —— 而 12-bit 对 HDR 不是噱头：Float16 采集的有效精度约 11-bit（见 ToneMapper 注释），
    /// 钉在 10-bit 等于每次截图都把它截掉一截。上限按编码器取，见 <see cref="HdrBitDepthFor"/>。</para>
    /// </summary>
    public const int HdrBitDepth = 10;

    /// <summary>
    /// SDR 路径下该编码器**真实可达**的位深上限。
    /// <para>硬件 NVENC：10-bit 已接通（见能力表 Nvenc 条目）⇒ 取能力表的 10。
    /// QSV / MFT 仍走 NV12（8-bit）输入 ⇒ 能力表仍为 8，见下方注释。</para>
    /// <para>软件（avifenc / libaom / svt）：输入是 PNG，而 avifenc 的 <c>--depth</c>
    /// 支持对 PNG/JPEG 输入做位深转换（8-bit 源会被升采样）⇒ 取能力表与 12 的较小值
    ///（libaom 12、svt/avifenc 10）。</para>
    /// </summary>
    public static int SdrBitDepthFor(AvifEncoderKind kind)
        => Math.Min(Caps(kind).MaxBitDepth, SdrMaxBitDepth);

    /// <summary>
    /// HDR 路径下该编码器可达的位深<b>上限</b>：不低于 <see cref="HdrBitDepth"/>，
    /// 且不超过该编码器的能力（libaom 12；NVENC / SVT 10；QSV 无 HDR 路，取 10 也无害）。
    /// <para>刻意复用 <see cref="SdrBitDepthFor"/> 而不是另列一张 HDR 表：HDR 与 SDR 的差别只在
    /// "有下限 10"，上限都由编码器本身决定 —— 两处各写一份就会漂（本文件上方那段历史即为此）。</para>
    /// </summary>
    public static int HdrBitDepthFor(AvifEncoderKind kind) =>
        Math.Max(HdrBitDepth, SdrBitDepthFor(kind));

    /// <summary>
    /// 按场景把期望位深协商到**实际会产出**的值。
    /// <para>HDR：钳进 [<see cref="HdrBitDepth"/>, <see cref="HdrBitDepthFor"/>]
    /// —— 下限是 PQ 的精度要求，上限是该编码器的能力（libaom 可选到 12）；
    /// SDR：不超过 <see cref="SdrBitDepthFor"/>（软件 10/12，硬件 8）。</para>
    /// </summary>
    public static int NegotiateBitDepth(AvifEncoderKind kind, int want, bool hdr) =>
        hdr ? Math.Clamp(want, HdrBitDepth, HdrBitDepthFor(kind))
            : Math.Min(want, SdrBitDepthFor(kind));

    /// <summary>
    /// Auto 模式挑编码器：按 <b>NVENC → QSV → libaom → SVT-AV1 → avifenc</b> 的顺序，
    /// 取第一个【可用且能把所请求的色度原样编出来】的；无人能满足时退回"第一个可用的"。
    /// <para>═══ 2026-09-19 产品决定（用户）：默认色度回到 4:2:0，Auto 从此按色度过滤 ═══
    /// 420 ⇒ 硬件（NVENC / QSV）；422、444 ⇒ libaom。也就是"选一个不必降级的编码器"，
    /// 不再"用最快的编码器然后告知降级"。</para>
    /// <para><b>为什么这与 2026-09-17 那条相反的决定不矛盾</b>：那次的失败模式是
    /// <b>默认 444</b> 时硬件被过滤掉、Auto 恒落到 libaom（4K 约 22s vs 硬件约 0.7s），
    /// "硬件优先"形同虚设。默认改回 420 之后默认路径照样命中硬件，被过滤掉的只剩
    /// "用户主动要 422/444"这一种情形 —— 而那种情形下硬件本来也给不出 422/444
    /// （NVENC 恒 4:2:0，见交接 §26.7；QSV 输入是 NV12）。届时慢是软件编码器的固有代价，
    /// 快与广色度不可兼得，交给用户在下拉里选，而不是 Auto 替他悄悄砍掉一半色度。</para>
    /// <para><b>位深参与第一轮过滤</b>（2026-12-06 用户口径：高精度优先）：请求 12/16-bit 时，
    /// 不把只能到 10-bit 的 NVENC 选成 Auto 落点；否则管线只能在事后把 12 协商成 10，
    /// 用户看到的是“选了高精度、实际被降了一档”。请求 ≤10-bit 时硬件仍优先。
    /// 若没有后端能满足请求（例如只有 NVENC 可用），仍按第二轮兜底并在管线层如实提示，
    /// Auto 绝不因为参数高而失败。</para>
    /// <param name="isAvailable">外部提供的可用性探测（通常是各后端的 IsAvailable）。</param>
    /// <param name="wantChroma">期望色度；用于过滤 —— 只保留 <see cref="NegotiateChroma"/> 不会改动它的那些种类。</param>
    /// <param name="wantBitDepth">期望位深；第一轮要求后端上限 ≥ min(请求, 12)，避免高精度请求落到低上限后端。</param>
    public static AvifEncoderKind PickAuto(
        Func<AvifEncoderKind, bool> isAvailable, string wantChroma, int wantBitDepth)
    {
        static IEnumerable<AvifEncoderKind> Order() =>
        [
            AvifEncoderKind.Nvenc,          // 硬件优先
            AvifEncoderKind.Qsv,
            // ═══ 软件兜底：libaom 在前、SVT-AV1 在后（2026-09-19 依实测调整）═══
            // 换上带 svt 的自编译 avifenc 之后，IsKindAvailable(SvtAv1) 第一次真的为 true，
            // 于是这条顺序会在【无硬件编码器】的机器上决定默认走谁 —— 不再是纸面问题。
            // 实测（1280x720 16-bit PNG 输入、-q 80、420/10-bit、各点 3 次取中位，
            //   scripts/precision/svt_preset_sweep.py）：
            //   -s 0  aom 1.78s / svt 1.23s   -30%
            //   -s 2  aom 0.74s / svt 0.29s   -60%     ⇒ "SVT 更快"在【慢速档】确实成立
            //   -s 4  aom 0.34s / svt 0.21s   -39%
            //   -s 6  aom 0.13s / svt 0.13s    ≈ 持平，且 svt 体积更大   ← 管线唯一在用的档位
            //   -s 8  aom 0.10s / svt 0.11s   +7%，svt 体积大 28%
            // SpeedArg 是常量 `-s 6`（见 NativeAvifEncoder 的实测甜点注记），SVT 的优势档本产品
            // 永远走不到；而 SVT 实测只有 4:2:0 与 ≤10-bit，Auto 选它等于把 422/444/12-bit 无谓降级。
            // ⇒ 兜底仍是 libaom；用户在下拉里【手动】选 SVT-AV1 不受影响。
            //    若将来把 SpeedArg 挪到 -s ≤4，这条顺序值得用同一脚本重测后再议。
            AvifEncoderKind.LibAom,
            AvifEncoderKind.SvtAv1,
            AvifEncoderKind.Avifenc,
        ];

        // 与协商同源：未知/缺失色度按 420 处理（否则"未知值"会把所有编码器都过滤光）。
        var want = NormalizeChroma(wantChroma);
        // 请求 16 时目标仍是 avifenc 的 12 上限；不能因为 16 > 所有后端就直接进入兜底。
        int wantDepth = Math.Min(wantBitDepth, SdrMaxBitDepth);

        // 第一轮：可用 且 色度/位深都能原样编出来 ⇒ 才是"不需要降级"的选择。
        foreach (var kind in Order())
            if (isAvailable(kind)
                && NegotiateChroma(kind, want) == want
                && SdrBitDepthFor(kind) >= wantDepth)
                return kind;

        // 第二轮：没有后端同时满足色度+位深（例如只装了 QSV 却请求 444/12）⇒
        // 仍取第一个可用的，由 NegotiateChroma / NegotiateBitDepth 降级、上层如实提示。
        // Auto 从不因"参数太高"而失败，只是不再"无条件优先硬件"。
        foreach (var kind in Order())
            if (isAvailable(kind)) return kind;

        return AvifEncoderKind.LibAom;   // 一个都不可用时的兜底
    }

    /// <summary>
    /// 把用户显式选择的编码器解析成“能不降请求位深就尽量不降”的落点。
    /// <para>与 <see cref="PickAuto"/> 的区别：Auto 本来就没有“用户指定”语义，
    /// 而手动选中 NVENC/QSV/SVT 后，如果它的位深上限低于请求值，不能直接让
    /// <see cref="NegotiateBitDepth"/> 把 12 钳成 10 —— 那正是本轮要消灭的静默降精度。
    /// 优先换到能覆盖请求位深的软件后端；若本机确实没有这样的后端，则保留原选择，
    /// 由管线按真实上限协商并明确提示。</para>
    /// <para>只处理位深，不改色度：色度仍由调用方的 NegotiateChroma 负责，
    /// 以免这里和既有色度协商各算一次。</para>
    /// </summary>
    public static AvifEncoderKind ResolveForDepth(
        AvifEncoderKind kind, Func<AvifEncoderKind, bool> isAvailable, string wantChroma, int wantBitDepth)
    {
        if (kind == AvifEncoderKind.Auto)
            return PickAuto(isAvailable, wantChroma, wantBitDepth);

        // 软件全精度后端：不做位深替换（16 由 avifenc 的 --depth 12,4 兑现，不按单码流 12 协商）
        if (kind is AvifEncoderKind.LibAom or AvifEncoderKind.Avifenc)
            return kind;

        int wantDepth = Math.Min(wantBitDepth, SdrMaxBitDepth);
        if (SdrBitDepthFor(kind) >= wantDepth)
            return kind;

        var replacement = PickAuto(isAvailable, wantChroma, wantBitDepth);
        return replacement != kind && SdrBitDepthFor(replacement) >= wantDepth
            ? replacement
            : kind;
    }

    /// <summary>
    /// ═══ 该编码器种类能否用于 **HDR 路径** ═══
    /// <para>2026-09-18 更新：**只剩 QSV·MFT 不可用**。NVENC 的 HDR 10-bit 直通已接通
    /// （<c>ToneMapper.HdrToArgb10Pq</c> 产出 PQ 10-bit 输入 → NVENC → 容器 colr 按
    /// transfer=16(PQ) 声明；码流级 <c>color_description_present_flag</c> 驱动不写，已实测）。
    /// 失败时回退 avifenc 软件路径，对外行为不变。</para>
    /// <para>QSV·MFT 不可用是三条代码层面的硬约束，不是策略选择：
    /// <b>① 输入契约</b>：<c>IAvifEncoder.EncodeAsync</c> 只接受 8-bit BGRA（每像素 4 字节）。
    ///   NVENC 走 <c>NV_ENC_BUFFER_FORMAT_ARGB</c>（8-bit 打包），MFT 走 <c>BgraToNv12</c>（8-bit 4:2:0）；
    ///   10-bit 输出是靠 <c>NV_ENC_CONFIG_AV1.outputBitDepth</c> 让硬件把 8-bit 输入升到
    ///   10-bit，输入契约本身<b>仍然只有 8-bit BGRA</b>。
    ///   HDR 分支的数据是 16-bit 容器的 PQ 像素（每像素 8 字节），根本喂不进去。
    /// <b>② 容器层</b>：硬件路径用 <c>IvfWriter.WriteAvif</c> 自写 ISOBMFF，其 colr(nclx)
    ///   <b>已按场景分派</b>（2026-09-19 更正：旧述"硬编码 transfer=13/matrix=1"已失效 ——
    ///   现在 SDR 写 13/1、HDR 写 16/9，且三字段按 16-bit 大端写，见 <c>NvEncoderNative</c> 的
    ///   colr 段；仍缺 <b>clli/mdcv</b>，见交接 §26.4 第 4 项）
    ///   ⇒ 本条不再构成 HDR 障碍，QSV·MFT 被排除的真实原因是 ① 与 ③。
    /// <b>③ 色彩描述</b>：硬件序列头里 <c>color_description_present_flag=0</c>（即 BT.709+sRGB+
    ///   Identity 默认），无法表达 PQ/BT.2020 —— 这是比位深更硬的约束
    ///   （位深 10 自 2026-09-17 起对 SDR 已不是障碍）。</para>
    /// <para>Auto 视为可用（它会由管线解析后再判定）。</para>
    /// </summary>
    public static bool SupportsHdrPath(AvifEncoderKind kind) =>
        kind is not AvifEncoderKind.Qsv;

    /// <summary>该后端有没有「压缩强度」这个旋钮。
    /// <para><b>为什么 QSV 没有</b>：它经 <c>MftAvifEncode</c> 走系统 MFT，而那条腿整个类
    /// 没有任何档位/preset 落点（见 <see cref="MftEffortSupport.HardwareLegAcceptsEffort"/> 里逐条核对的
    /// 构造函数、<c>ConfigureMft</c> 与 <c>Encode</c>）⇒ 选了这个后端再调档位，界面在改一个没人读的字段。</para>
    /// <para><b>为什么这里不另写一份 <c>kind is not Qsv</c> 了事</b>：档位能不能下发是 MFT 那条腿的事实，
    /// 判据只有 <see cref="MftEffortSupport.HardwareLegAcceptsEffort"/> 一处。等哪天有人给 MFT 接上档位、
    /// 把那个属性翻成 true，这条就自动放行——两处各写一遍正是本仓反复修的那类分叉。</para>
    /// <para>Auto 视为有旋钮：它由管线在编码时才解析，选中那一刻判不了落点；
    /// 事后通道只剩 <c>MftEffortSupport.NoteHardwareLegIgnored</c> 那条每进程一次的 Warn 日志
    ///（2026-10-31 撤掉了与它并存的逐张状态位：写了没人读的事实必然烂掉，而界面禁用一直问的是本方法）。</para></summary>
    public static bool EffortApplies(AvifEncoderKind kind) =>
        kind is not AvifEncoderKind.Qsv || MftEffortSupport.HardwareLegAcceptsEffort;

    /// <summary>该编码器允许的 <b>CRF 下限</b>（软件档 0，硬件档 1）。</summary>
    /// <remarks>
    /// <para><b>为什么硬件到不了 0</b>：NVENC 侧把 CRF 直接写进
    /// <c>NV_ENC_CONFIG.rcParams.constQP</c>（CONSTQP 模式），而 AV1 的 QP0 语义就是
    /// "请求 lossless"。本机 RTX 4060 实测：<c>InitEncoder hr=0x00000008
    /// lastErr="Lossless Coding mode not supported"</c> ⇒ 编不出来，只能回退软件。
    /// <b>这条结论有两个独立来源</b>（2026-09-24，防止有人误判成"产品接线错了"）：
    /// ① ffmpeg 自己的 <c>av1_nvenc -rc constqp -qp 0</c> 报<b>逐字相同</b>的驱动错误；
    /// ② 换码控也救不回来 —— <c>av1_nvenc -rc lossless</c>（专门的无损模式，枚举值 4）
    /// 对 AV1 直接被拒（"Error applying encoder options: Invalid argument"）。
    /// 另实测：CONSTQP 与 VBR+target-quality 两种接法在本内容上【同样平坦】
    /// （QP2→30 分块 p1 只从 40.29 掉到 39.94，体积却差 2.5 倍）⇒ 硬件档的 CRF 本质上是
    /// 体积滑块，这不是偏移量写错，别再去翻 <c>RcConstQp</c> 的地址。
    /// QSV 走 MFT，同样没有无损档。</para>
    /// <para><b>为什么这是一张表而不是一句 <c>kind is Nvenc or Qsv</c></b>：这条约束有三个
    /// 消费点 —— ① UI 抬 <c>QualitySld.Minimum</c>；② <c>NvEncoderNative</c> 写 constQP 前的
    /// 最后一道兜底（<c>settings.json</c> 里遗留的 0、或 Auto 在设值之后才解析成硬件时，
    /// 会绕过滑块直达这里）；③ 测试。分三处各写一遍必然出现"界面划不到 0、管线却仍会送 0"
    /// —— 那正是本仓库反复修过的那类"两处各算一次"。</para>
    /// <para>⚠ 与"逐位无损"不是一回事：软件档的 CRF 0 目前是 <c>-q 100</c>，因 matrix 恒非
    /// identity（见 <see cref="FormatHelper.AvifMatrixCoefficients"/>，2026-08-10 为兼容
    /// Windows 照片而定的口径）实测仍有 ±1 LSB 的往返误差。本函数只管"下限能不能到 0"。</para>
    /// </remarks>
    public static int MinCrf(AvifEncoderKind kind) =>
        kind is AvifEncoderKind.Nvenc or AvifEncoderKind.Qsv ? 1 : 0;

    /// <summary>该编码器在给定场景下是否满足需求（供 UI 判断选项是否可用）。</summary>
    /// <param name="hdr">是否为 HDR 路径。位深的合法集合在两个场景下不同，必须显式指定。</param>
    /// <remarks>
    /// ⚠ 旧签名没有 <c>hdr</c>，恒按 <c>MaxBitDepth</c>（HDR 语义）判断位深，
    /// 与 <see cref="NegotiateBitDepth"/> 的分场景语义不一致 —— 两者一旦分歧，
    /// UI 就会暴露出管线实际产不出的选项。现改为直接复用协商结果，
    /// 从根本上保证"UI 判断"与"实际产出"同源。
    /// </remarks>
    public static bool Satisfies(AvifEncoderKind kind, string chroma, int bitDepth, bool hdr)
    {
        var c = Caps(kind);
        return SupportsChroma(c, NormalizeChroma(chroma))
            && bitDepth == NegotiateBitDepth(kind, bitDepth, hdr);
    }
}
