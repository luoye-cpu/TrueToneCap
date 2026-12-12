// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 TrueToneCap contributors
// TrueToneCap.Core/Services/LlmApiProtocol.cs
// LLM 接入协议：地址归一、模型发现、请求体构造与响应取文。
//
// 2026-12-11：此前 LLM 只有一条 OpenAI 兼容 chat/completions 路。用户要求像各类
// agent 软件一样可选 API 类型，并能从上游拉模型列表。这里把协议差异集中到一处：
//   · OpenAI Chat Completions（默认，兼容 Ollama / LM Studio / one-api / new-api 等）
//   · OpenAI Responses（Codex 使用的新 API；输入输出形状不同）
//   · Anthropic Messages（x-api-key + anthropic-version，不是 OpenAI 兼容层）
//   · Gemini generateContent（x-goog-api-key，请求地址带模型名）
// 端点仍允许用户填 Base URL、/v1 或完整请求地址；模型列表按同一端点推导。

using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TrueToneCap.Core.Services;

/// <summary>LLM 接入协议类型。</summary>
public enum LlmApiType
{
    /// <summary>OpenAI Chat Completions（兼容大多数网关）。</summary>
    OpenAiChat,
    /// <summary>OpenAI Responses。</summary>
    OpenAiResponses,
    /// <summary>Anthropic Messages。</summary>
    AnthropicMessages,
    /// <summary>Google Gemini generateContent。</summary>
    Gemini,
}

/// <summary>模型发现结果。<see cref="Error"/> 非空时 <see cref="Models"/> 为空。</summary>
public sealed record LlmModelDiscoveryResult(IReadOnlyList<string> Models, string? Error);

/// <summary>LLM 协议与端点工具。所有差异只在这里落一次，翻译/视觉/模型发现共用。</summary>
public static class LlmApiProtocol
{
    public const string OpenAiChatTag = "OpenAiChat";
    public const string OpenAiResponsesTag = "OpenAiResponses";
    public const string AnthropicTag = "Anthropic";
    public const string GeminiTag = "Gemini";
    public const string DefaultType = OpenAiChatTag;

    private static readonly HttpClient s_modelHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>把持久化/界面上的类型串收口成四个 Tag 之一；空值按端点主机推断。</summary>
    public static string Normalize(string? apiType, string? endpoint = null) =>
        Tag(Parse(apiType, endpoint));

    /// <summary>解析类型；未知值不抛，按端点推断后回落到 OpenAI Chat。</summary>
    public static LlmApiType Parse(string? apiType, string? endpoint = null)
    {
        var raw = apiType?.Trim();
        if (!string.IsNullOrEmpty(raw))
        {
            switch (raw.ToLowerInvariant())
            {
                case "openaichat":
                case "openai":
                case "chat":
                case "chatcompletions":
                case "chat-completions":
                    return LlmApiType.OpenAiChat;
                case "openairesponses":
                case "responses":
                case "response":
                    return LlmApiType.OpenAiResponses;
                case "anthropic":
                case "anthropicmessages":
                case "messages":
                case "claude":
                    return LlmApiType.AnthropicMessages;
                case "gemini":
                case "google":
                case "generatecontent":
                    return LlmApiType.Gemini;
            }
        }

        return InferFromEndpoint(endpoint);
    }

    /// <summary>协议对应的稳定 Tag（写入 settings.json / XAML Tag）。</summary>
    public static string Tag(LlmApiType type) => type switch
    {
        LlmApiType.OpenAiResponses => OpenAiResponsesTag,
        LlmApiType.AnthropicMessages => AnthropicTag,
        LlmApiType.Gemini => GeminiTag,
        _ => OpenAiChatTag,
    };

    /// <summary>请求地址。OpenAI Chat 保持旧行为，避免改变已配置的兼容网关路径。</summary>
    public static string RequestUrl(string endpoint, string apiType, string model)
    {
        var type = Parse(apiType, endpoint);
        var b = Trim(endpoint);
        if (b.Length == 0) return "";

        switch (type)
        {
            case LlmApiType.OpenAiChat:
                b = EnsureOpenAiV1(StripSuffixes(b, "/responses", "/models"));
                return b.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                    ? b
                    : b + "/chat/completions";

            case LlmApiType.OpenAiResponses:
                b = EnsureOpenAiV1(StripSuffixes(b, "/chat/completions", "/responses", "/models"));
                return b + "/responses";

            case LlmApiType.AnthropicMessages:
                b = StripSuffixes(b, "/messages", "/models", "/chat/completions");
                return b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                    ? b + "/messages"
                    : b + "/v1/messages";

            case LlmApiType.Gemini:
                if (b.Contains(":generateContent", StringComparison.OrdinalIgnoreCase))
                {
                    int modelPath = b.IndexOf("/models/", StringComparison.OrdinalIgnoreCase);
                    if (modelPath >= 0) b = b[..modelPath];
                }
                // 兼容从其它协议地址直接切换：先把 OpenAI/Anthropic 的请求后缀去掉，
                // 再去掉 /v1、/v1beta，最后统一补 Gemini 的 /v1beta。
                // 否则 http://host/v1 会被拼成 /v1/v1beta/...，网关直接 404。
                b = StripSuffixes(b, "/chat/completions", "/responses", "/messages", "/models");
                b = StripGeminiVersion(b);
                return b + "/v1beta/models/" + Uri.EscapeDataString(StripModelsPrefix(model))
                    + ":generateContent";
        }

        return b + "/chat/completions";
    }

    /// <summary>模型列表地址。Base URL、/v1、完整请求地址都接受。</summary>
    public static string ModelsUrl(string endpoint, string apiType)
    {
        var type = Parse(apiType, endpoint);
        var b = Trim(endpoint);
        if (b.Length == 0) return "";

        b = StripSuffixes(b, "/chat/completions", "/responses", "/messages", "/models");
        if (b.Contains(":generateContent", StringComparison.OrdinalIgnoreCase))
        {
            int modelPath = b.IndexOf("/models/", StringComparison.OrdinalIgnoreCase);
            b = modelPath >= 0
                ? b[..modelPath]
                : b[..b.IndexOf(":generateContent", StringComparison.OrdinalIgnoreCase)];
        }

        switch (type)
        {
            case LlmApiType.AnthropicMessages:
                return b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                    ? b + "/models"
                    : b + "/v1/models";

            case LlmApiType.Gemini:
                // 与 RequestUrl 同口径：/v1 基址不能拼成 /v1/v1beta/models。
                b = StripGeminiVersion(b);
                return b + "/v1beta/models";

            default:
                // OpenAI 官方根地址没有 /v1；其余兼容网关通常自己带 /v1 或自定义前缀。
                if (b.Equals("https://api.openai.com", StringComparison.OrdinalIgnoreCase))
                    return b + "/v1/models";
                return b + "/models";
        }
    }

    /// <summary>文本路请求。所有协议都从同一份 <see cref="LlmChatRequest"/> 转写。</summary>
    internal static HttpRequestMessage CreateTextRequest(LlmConfig config, LlmChatRequest body)
    {
        var type = Parse(config.ApiType, config.ApiEndpoint);
        string url = RequestUrl(config.ApiEndpoint, Tag(type), body.Model);
        var request = new HttpRequestMessage(HttpMethod.Post, url);

        request.Content = type switch
        {
            LlmApiType.OpenAiChat =>
                JsonContent.Create(body, LlmJsonContext.Default.LlmChatRequest),
            LlmApiType.OpenAiResponses =>
                JsonContent.Create(BuildResponsesText(body)),
            LlmApiType.AnthropicMessages =>
                JsonContent.Create(BuildAnthropicText(body)),
            _ =>
                JsonContent.Create(BuildGeminiText(body)),
        };
        ApplyAuth(request, type, config.ApiKey);
        return request;
    }

    /// <summary>视觉路请求。OpenAI Chat 保持旧序列化形状，其余协议按各自原生形态构造。</summary>
    internal static HttpRequestMessage CreateVisionRequest(LlmConfig config, string model,
        string instruction, string dataUrl, double? temperature, int maxTokens)
    {
        var type = Parse(config.ApiType, config.ApiEndpoint);
        string url = RequestUrl(config.ApiEndpoint, Tag(type), model);
        var request = new HttpRequestMessage(HttpMethod.Post, url);

        if (type == LlmApiType.OpenAiChat)
        {
            var body = new LlmVisionRequest(
                Model: model,
                Messages:
                [
                    new LlmVisionMessage("user",
                    [
                        new LlmContentPart("text", instruction, null),
                        new LlmContentPart("image_url", null, new LlmImageUrl(dataUrl))
                    ])
                ],
                Temperature: temperature,
                MaxTokens: maxTokens);
            request.Content = JsonContent.Create(body, LlmJsonContext.Default.LlmVisionRequest);
        }
        else
        {
            request.Content = JsonContent.Create(type switch
            {
                LlmApiType.OpenAiResponses => BuildResponsesVision(model, instruction, dataUrl,
                    temperature, maxTokens),
                LlmApiType.AnthropicMessages => BuildAnthropicVision(model, instruction, dataUrl,
                    temperature, maxTokens),
                _ => BuildGeminiVision(model, instruction, dataUrl, temperature, maxTokens),
            });
        }

        ApplyAuth(request, type, config.ApiKey);
        return request;
    }

    /// <summary>从各协议的成功响应里取出正文；不再假设 choices[0].message.content。</summary>
    internal static string ExtractText(string apiType, string json)
    {
        var type = Parse(apiType);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        switch (type)
        {
            case LlmApiType.OpenAiChat:
                return ExtractOpenAi(root);

            case LlmApiType.OpenAiResponses:
                return ExtractResponses(root);

            case LlmApiType.AnthropicMessages:
                return ExtractAnthropic(root);

            case LlmApiType.Gemini:
                return ExtractGemini(root);
        }

        return "";
    }

    /// <summary>从上游 <c>/models</c> 拉取模型 ID。失败时把可读原因带回界面，不抛给调用方。</summary>
    public static async Task<LlmModelDiscoveryResult> FetchModelsAsync(string apiType,
        string endpoint, string apiKey, CancellationToken ct = default)
    {
        var type = Parse(apiType, endpoint);
        string url = ModelsUrl(endpoint, Tag(type));
        if (string.IsNullOrWhiteSpace(url))
            return new([], "端点地址为空");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return new([], "端点不是有效的 HTTP(S) 地址");

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(request, type, apiKey);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await s_modelHttp.SendAsync(request, linked.Token);
            if (!response.IsSuccessStatusCode)
                return new([], $"HTTP {(int)response.StatusCode}");

            string body = await response.Content.ReadAsStringAsync(linked.Token);
            var models = ParseModels(type, body);
            return models.Count == 0
                ? new([], "响应中没有模型列表")
                : new(models, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new([], "请求超时");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new([], ex.GetType().Name);
        }
    }

    /// <summary>解析模型列表；各协议都兼容 data/models 数组，Gemini 的 name 去掉 models/ 前缀。</summary>
    internal static List<string> ParseModels(LlmApiType type, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        JsonElement list = default;
        bool found = root.ValueKind == JsonValueKind.Array;
        if (found) list = root;
        else if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            list = data;
            found = true;
        }
        else if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
        {
            list = models;
            found = true;
        }

        var result = new List<string>();
        if (!found) return result;

        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            // Gemini 会列出 embedding 等不可用于 generateContent 的模型；有声明时按能力过滤。
            if (type == LlmApiType.Gemini &&
                item.TryGetProperty("supportedGenerationMethods", out var methods) &&
                methods.ValueKind == JsonValueKind.Array &&
                !methods.EnumerateArray().Any(m =>
                    m.ValueKind == JsonValueKind.String &&
                    string.Equals(m.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase)))
                continue;

            string? id = null;
            if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                id = idProp.GetString();
            else if (item.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                id = nameProp.GetString();
            else if (item.TryGetProperty("model", out var modelProp) && modelProp.ValueKind == JsonValueKind.String)
                id = modelProp.GetString();

            id = id?.Trim();
            if (type == LlmApiType.Gemini) id = StripModelsPrefix(id);
            if (!string.IsNullOrWhiteSpace(id)) result.Add(id);
        }

        return result
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static LlmApiType InferFromEndpoint(string? endpoint)
    {
        if (!Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri)) return LlmApiType.OpenAiChat;
        string host = uri.Host;
        string path = uri.AbsolutePath;

        if (host.Contains("anthropic.com", StringComparison.OrdinalIgnoreCase))
            return LlmApiType.AnthropicMessages;
        if (host.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase) &&
            !path.Contains("/openai", StringComparison.OrdinalIgnoreCase))
            return LlmApiType.Gemini;
        return LlmApiType.OpenAiChat;
    }

    private static string Trim(string endpoint) => endpoint.Trim().TrimEnd('/');

    /// <summary>OpenAI 官方根地址必须补 /v1；自建网关不擅自加版本前缀。</summary>
    private static string EnsureOpenAiV1(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)) return endpoint;
        if (!uri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase)) return endpoint;
        if (uri.AbsolutePath is "" or "/") return endpoint + "/v1";
        return endpoint;
    }

    private static string StripSuffixes(string endpoint, params string[] suffixes)
    {
        foreach (var suffix in suffixes)
        {
            if (endpoint.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return endpoint[..^suffix.Length].TrimEnd('/');
        }
        return endpoint;
    }

    /// <summary>Gemini 原生路径只保留一个版本段；兼容网关常把 Base URL 写成 /v1。</summary>
    private static string StripGeminiVersion(string endpoint) =>
        StripSuffixes(endpoint, "/v1beta", "/v1alpha", "/v1");

    private static string StripModelsPrefix(string? model)
    {
        var m = model?.Trim() ?? "";
        return m.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? m[7..] : m;
    }

    private static string JoinRole(IEnumerable<LlmChatMessage> messages, string role) =>
        string.Join("\n\n", messages
            .Where(m => string.Equals(m.Role, role, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Content)
            .Where(c => !string.IsNullOrWhiteSpace(c)));

    private static JsonArray MessageArray(IEnumerable<LlmChatMessage> messages,
        Func<string, string> roleMap, Func<LlmChatMessage, JsonNode> contentMap)
    {
        var array = new JsonArray();
        foreach (var message in messages)
        {
            if (string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
                continue;
            array.Add(new JsonObject
            {
                ["role"] = roleMap(message.Role),
                ["content"] = contentMap(message),
            });
        }
        return array;
    }

    private static JsonObject BuildResponsesText(LlmChatRequest body)
    {
        var root = new JsonObject
        {
            ["model"] = body.Model,
            ["max_output_tokens"] = body.MaxTokens,
        };
        string instructions = JoinRole(body.Messages, "system");
        if (instructions.Length > 0) root["instructions"] = instructions;

        // Responses 的 input 可以是字符串；单条/批量都只有一个 user 消息，保留原样最稳。
        string input = string.Join("\n\n", body.Messages
            .Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Content)
            .Where(c => !string.IsNullOrWhiteSpace(c)));
        root["input"] = input;
        if (body.Temperature is double temperature) root["temperature"] = temperature;
        return root;
    }

    private static JsonObject BuildAnthropicText(LlmChatRequest body)
    {
        var root = new JsonObject
        {
            ["model"] = body.Model,
            ["max_tokens"] = body.MaxTokens,
            ["messages"] = MessageArray(body.Messages,
                role => string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user",
                message => JsonValue.Create(message.Content)),
        };
        string system = JoinRole(body.Messages, "system");
        if (system.Length > 0) root["system"] = system;
        if (body.Temperature is double temperature) root["temperature"] = temperature;
        return root;
    }

    private static JsonObject BuildGeminiText(LlmChatRequest body)
    {
        var contents = new JsonArray();
        foreach (var message in body.Messages)
        {
            if (string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase)) continue;
            contents.Add(new JsonObject
            {
                ["role"] = string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                    ? "model" : "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = message.Content }),
            });
        }

        var root = new JsonObject { ["contents"] = contents };
        string system = JoinRole(body.Messages, "system");
        if (system.Length > 0)
        {
            root["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = system }),
            };
        }
        var generation = new JsonObject { ["maxOutputTokens"] = body.MaxTokens };
        if (body.Temperature is double temperature) generation["temperature"] = temperature;
        root["generationConfig"] = generation;
        return root;
    }

    private static JsonObject BuildResponsesVision(string model, string instruction, string dataUrl,
        double? temperature, int maxTokens)
    {
        var root = new JsonObject
        {
            ["model"] = model,
            ["max_output_tokens"] = maxTokens,
            ["input"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "input_text", ["text"] = instruction },
                        new JsonObject { ["type"] = "input_image", ["image_url"] = dataUrl },
                    },
                },
            },
        };
        if (temperature is double t) root["temperature"] = t;
        return root;
    }

    private static JsonObject BuildAnthropicVision(string model, string instruction, string dataUrl,
        double? temperature, int maxTokens)
    {
        var root = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = maxTokens,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = instruction },
                        new JsonObject
                        {
                            ["type"] = "image",
                            ["source"] = new JsonObject
                            {
                                ["type"] = "base64",
                                ["media_type"] = "image/png",
                                ["data"] = Base64FromDataUrl(dataUrl),
                            },
                        },
                    },
                },
            },
        };
        if (temperature is double t) root["temperature"] = t;
        return root;
    }

    private static JsonObject BuildGeminiVision(string model, string instruction, string dataUrl,
        double? temperature, int maxTokens)
    {
        var root = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = instruction },
                        new JsonObject
                        {
                            ["inlineData"] = new JsonObject
                            {
                                ["mimeType"] = "image/png",
                                ["data"] = Base64FromDataUrl(dataUrl),
                            },
                        },
                    },
                },
            },
            ["generationConfig"] = new JsonObject { ["maxOutputTokens"] = maxTokens },
        };
        if (temperature is double t)
            ((JsonObject)root["generationConfig"]!)["temperature"] = t;
        return root;
    }

    private static string Base64FromDataUrl(string dataUrl)
    {
        int comma = dataUrl.IndexOf(',');
        return comma >= 0 ? dataUrl[(comma + 1)..] : dataUrl;
    }

    private static void ApplyAuth(HttpRequestMessage request, LlmApiType type, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return;
        switch (type)
        {
            case LlmApiType.AnthropicMessages:
                request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                break;
            case LlmApiType.Gemini:
                request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
                break;
            default:
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
                break;
        }
    }

    private static string ExtractOpenAi(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            return "";

        var message = choices[0];
        if (!message.TryGetProperty("message", out message)) return "";
        if (!message.TryGetProperty("content", out var content)) return "";
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array) return "";

        var sb = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                sb.Append(text.GetString());
            else if (part.TryGetProperty("content", out var inner) && inner.ValueKind == JsonValueKind.String)
                sb.Append(inner.GetString());
        }
        return sb.ToString();
    }

    private static string ExtractResponses(JsonElement root)
    {
        if (root.TryGetProperty("output_text", out var outputText))
        {
            if (outputText.ValueKind == JsonValueKind.String) return outputText.GetString() ?? "";
            if (outputText.ValueKind == JsonValueKind.Array)
                return string.Concat(outputText.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString()));
        }

        if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return "";

        var sb = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            if (!item.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array) continue;
            foreach (var part in content.EnumerateArray())
            {
                if (part.TryGetProperty("type", out var partType) &&
                    partType.ValueKind == JsonValueKind.String &&
                    !string.Equals(partType.GetString(), "output_text", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    sb.Append(text.GetString());
            }
        }
        return sb.ToString();
    }

    private static string ExtractAnthropic(JsonElement root)
    {
        if (!root.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array)
            return root.TryGetProperty("completion", out var completion) &&
                   completion.ValueKind == JsonValueKind.String
                ? completion.GetString() ?? ""
                : "";

        var sb = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (block.TryGetProperty("type", out var type) &&
                type.ValueKind == JsonValueKind.String &&
                !string.Equals(type.GetString(), "text", StringComparison.OrdinalIgnoreCase))
                continue;
            if (block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                sb.Append(text.GetString());
        }
        return sb.ToString();
    }

    private static string ExtractGemini(JsonElement root)
    {
        if (!root.TryGetProperty("candidates", out var candidates) ||
            candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
            return "";
        if (!candidates[0].TryGetProperty("content", out var content) ||
            !content.TryGetProperty("parts", out var parts) ||
            parts.ValueKind != JsonValueKind.Array)
            return "";

        var sb = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
            if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                sb.Append(text.GetString());
        return sb.ToString();
    }
}
