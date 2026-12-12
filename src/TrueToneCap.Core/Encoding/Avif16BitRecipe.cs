// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 TrueToneCap contributors
// TrueToneCap.Core/Encoding/Avif16BitRecipe.cs
// AVIF 16-bit Sample Transform recipe：avifenc --depth 的两个合法组合

namespace TrueToneCap.Core.Encoding;

/// <summary>
/// AVIF 16-bit 的 Sample Transform recipe。
/// <para>16-bit 不是单码流 AV1：avifenc 用主图 + 隐藏残差图两条 8/12-bit 码流，
/// 由容器里的 <c>sato</c> 还原 16-bit。本枚举只决定 <c>--depth</c> 的组合，
/// 输入始终是 16-bit PNG，不改变源精度。</para>
/// <para><see cref="Depth12Plus4"/> = 12-bit 主图 + 4-bit 残差，主图是
/// <b>AV1 Professional profile（Profile 2）</b>，是默认；<see cref="Depth8Plus8"/> =
/// 8-bit 主图 + 8-bit 残差，主图 profile 随色度变化：4:2:0 = Main(0)、
/// 4:4:4 = High(1)、4:2:2 = Professional(2)，给只认 8-bit 的旧解码器留基础主图。</para>
/// </summary>
public enum Avif16BitRecipe
{
    /// <summary>12-bit 主图 + 8-bit 隐藏码流（取高 4-bit 残差），默认；主图 AV1 Profile 2。</summary>
    Depth12Plus4,

    /// <summary>8-bit 主图 + 8-bit 隐藏码流；主图 Profile 4:2:0=Main(0) / 4:4:4=High(1) / 4:2:2=Professional(2)。</summary>
    Depth8Plus8,
}

/// <summary>
/// <see cref="Avif16BitRecipe"/> 的持久化/命令行收口。
/// <para>设置里存 Tag（"12+4" / "8+8"），旧配置里的 "12,4" / "8,8" 也接受；
/// 未知值回落默认，不把坏值带到编码器。</para>
/// </summary>
public static class Avif16BitRecipePolicy
{
    public const string DefaultTag = "12+4";

    /// <summary>把设置值归一成稳定 Tag；空值/未知值回落 "12+4"。</summary>
    public static string Normalize(string? raw) => Parse(raw) switch
    {
        Avif16BitRecipe.Depth8Plus8 => "8+8",
        _ => DefaultTag,
    };

    /// <summary>解析为枚举；空值/未知值回落 <see cref="Avif16BitRecipe.Depth12Plus4"/>。</summary>
    public static Avif16BitRecipe Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "8+8" or "8,8" => Avif16BitRecipe.Depth8Plus8,
        _ => Avif16BitRecipe.Depth12Plus4,
    };

    /// <summary>枚举 → 设置 Tag。</summary>
    public static string ToTag(this Avif16BitRecipe recipe) =>
        recipe == Avif16BitRecipe.Depth8Plus8 ? "8+8" : DefaultTag;
}
