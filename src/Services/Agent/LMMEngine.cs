// SPDX-License-Identifier: MIT
// Vantage — Services/S3/LMMEngine.cs
//
// Ported from gui_agents/s3/core/engine.py. Thin HTTP wrapper around the
// OpenAI-compatible / Anthropic Messages API. The single `LMMEngine` base
// class abstracts the protocol differences; subclasses implement
// `GenerateAsync` with the right transport + auth headers.
//
// We deliberately don't bring over the OpenAI / Azure / vLLM / HuggingFace
// / Gemini / Parasail sub-classes — Vantage already routes every provider
// through its own `Provider` model with its own `BaseUrl` / `ApiKey`, and
// the two relevant wire formats are Anthropic-native and OpenAI-compatible.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vantage.Services.Agent;

public enum LmmProvider { Anthropic, OpenAICompat }

public sealed class LmmRequest
{
    public string Model { get; init; } = "";
    public int MaxTokens { get; init; } = 4096;
    public double Temperature { get; init; } = 0.0;
    public List<JsonObject> Messages { get; init; } = new();
    public bool UseThinking { get; init; } = false;
    /// <summary>Lets a model whose thinking Vantage turns off think for this one reply.</summary>
    public bool AllowThinking { get; init; }
    /// <summary>A reply that needs no thinking, from a model that is otherwise left to think out of sight.</summary>
    public bool Quick { get; init; }
}

public sealed class LmmResponse
{
    public string Text { get; init; } = "";
    public string? Thinking { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }
    /// <summary>True when the reply stopped at the token limit rather than finishing.</summary>
    public bool CutOff { get; init; }
    /// <summary>Tokens the model spent thinking without returning the thinking, out of the same limit.</summary>
    public int ThinkingTokens { get; init; }
    /// <summary>True when the model was let think once and had no room left for an answer.</summary>
    public bool ThoughtInVain { get; set; }
}

public abstract class LMMEngine
{
    public string Model { get; protected set; } = "";
    public string BaseUrl { get; protected set; } = "";
    public string ApiKey { get; protected set; } = "";

    /// <summary>Hard ceiling on the request body we'll even attempt to send.
    /// Most upstream LLM routers cap the wire body at ~250 MB; if our
    /// payload would exceed ~32 MB we already know it'll be rejected, so we
    /// fail fast with a clear message instead of waiting for the round
    /// trip. Tweak per provider if a known-good endpoint has a bigger
    /// envelope.</summary>
    protected const long MaxBodyBytes = 32L * 1024 * 1024;

    public abstract Task<LmmResponse> GenerateAsync(LmmRequest request, CancellationToken ct);

    /// <summary>Throw a clear <see cref="LmmProviderException"/> when the wire
    /// body is too big. Called by both engine implementations right after
    /// serializing the JSON request, before opening a TCP connection.</summary>
    protected static void EnsureBodyUnderLimit(string body)
    {
        if (body.Length <= MaxBodyBytes) return;
        var mb = body.Length / 1024d / 1024d;
        throw new LmmProviderException(
            status: 413,
            reason: "payload-too-large",
            message: $"Request body {mb:F1} MB exceeds the {MaxBodyBytes / 1024 / 1024} MB pre-flight limit. " +
                     "Long-horizon runs pile up base64 image attachments in the message history; " +
                     "LmmAgent.GetResponseAsync now compacts older images automatically, but the " +
                     "current conversation was already over budget. Try a shorter task or restart the agent.",
            body: $"payload-size={body.Length} bytes limit={MaxBodyBytes} bytes",
            fromProvider: false);
    }

    /// <summary>
    /// A successful reply's body. Some gateways answer 200 with an error, a
    /// web page or nothing at all, which surfaced as "The given key was not
    /// present in the dictionary" or a JSON parse message.
    /// </summary>
    protected static JsonDocument ParseReply(string body, string source)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw NoAnswer(body, source);
        }
    }

    /// <summary>The error for a successful reply that holds no answer. Not a provider
    /// error, so the caller still retries it like any other failed attempt.</summary>
    protected static InvalidDataException NoAnswer(string body, string source)
    {
        CommonUtils.LogDiagnostic("llm-reply-without-answer", $"source={source} body={(body.Length > 2_000 ? body[..2_000] + "…" : body)}");
        return new InvalidDataException(LmmErrorClassifier.ExtractMessage(body) is { } said
            ? $"The provider replied without an answer: {said}"
            : string.IsNullOrWhiteSpace(body)
                ? "The provider sent back an empty reply."
                : "The provider's reply was not in the expected form, so it held no answer.");
    }

    /// <summary>
    /// Providers reject an empty text block, which an empty model reply kept in
    /// the history would otherwise send on every later turn: Anthropic refuses
    /// it, and Kimi on Azure answered 422 and ended the run.
    /// </summary>
    internal static void FillEmptyText(IEnumerable<JsonNode?> messages)
    {
        foreach (var message in messages.OfType<JsonObject>())
        {
            if (message["content"] is not JsonArray content) continue;
            foreach (var block in content.OfType<JsonObject>())
            {
                if (block["type"]?.GetValue<string>() == "text" && string.IsNullOrWhiteSpace(block["text"]?.GetValue<string>()))
                    block["text"] = "(empty)";
            }
        }
    }

    public static LMMEngine Create(Vantage.Models.Provider provider)
    {
        if (string.IsNullOrWhiteSpace(provider.BaseUrl))
            throw new InvalidOperationException($"Provider '{provider.Name}' has no BaseUrl.");

        // Anthropic-shaped endpoint → Anthropic native messages API
        var isAnthropic = provider.BaseUrl.Contains("anthropic.com", StringComparison.OrdinalIgnoreCase);
        return isAnthropic
            ? new AnthropicEngine(provider)
            : new OpenAICompatEngine(provider);
    }
}

public sealed class AnthropicEngine : LMMEngine
{
    private readonly HttpClient _http;

    public AnthropicEngine(Vantage.Models.Provider provider)
    {
        Model = string.IsNullOrWhiteSpace(provider.DefaultModel) ? "claude-sonnet-4-5" : provider.DefaultModel.Trim();
        BaseUrl = ApiRoot(provider.BaseUrl);
        ApiKey = provider.ApiKey.Trim();
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    }

    /// <summary>
    /// The address the request path is added to. Other providers are entered
    /// ending in /v1, and that form here would have sent /v1/v1/messages.
    /// </summary>
    internal static string ApiRoot(string baseUrl)
    {
        var root = baseUrl.Trim().TrimEnd('/');
        return root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? root[..^3] : root;
    }

    public override async Task<LmmResponse> GenerateAsync(LmmRequest request, CancellationToken ct)
    {
        var sysMsg = request.Messages.FirstOrDefault(m => m["role"]?.GetValue<string>() == "system");
        var bodyMsgs = request.Messages.Where(m => m["role"]?.GetValue<string>() != "system").ToList();

        var body = new JsonObject
        {
            ["model"]       = request.Model,
            ["messages"]    = new JsonArray(bodyMsgs.Select(m => m.DeepClone()).ToArray()),
            ["max_tokens"]  = request.MaxTokens,
            ["temperature"] = request.Temperature
        };
        FillEmptyText(body["messages"]!.AsArray());
        if (sysMsg is not null)
        {
            var sysContent = sysMsg["content"];
            body["system"] = sysContent is JsonArray sa
                ? new JsonArray(sa.Select(b => (JsonNode?)b?.DeepClone()).ToArray())
                : JsonValue.Create(sysContent?.ToJsonString() ?? "");
            // The static instructions repeat on every step of a run.
            if (body["system"] is JsonArray { Count: > 0 } systemBlocks && systemBlocks[0] is JsonObject staticBlock)
                staticBlock["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        }
        if (request.UseThinking)
        {
            body["thinking"] = new JsonObject
            {
                ["type"]          = "enabled",
                ["budget_tokens"] = 4096
            };
        }

        var bodyJson = body.ToJsonString();
        // Fail fast — don't burn a round trip on a payload the upstream
        // router will reject anyway. LmmAgent.GetResponseAsync already
        // squashes old images, so this only fires in a degenerate case.
        EnsureBodyUnderLimit(bodyJson);

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v1/messages");
        req.Headers.Add("x-api-key", ApiKey);
        // No beta header: Vantage sends its own actions as text, not Anthropic's
        // computer-use tool, and a dated beta name can be refused by newer models.
        req.Headers.Add("anthropic-version", "2023-06-01");
        req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var bodyText = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                var status = (int)resp.StatusCode;
                // Always log the request body too so a 4xx that is "One of the
                // identified items was invalid" can be traced to the specific
                // message item the provider rejected.
                var reqBody = body.ToJsonString();
                if (reqBody.Length > 8_000) reqBody = reqBody[..8_000] + "…";
                CommonUtils.LogDiagnostic("anthropic-http-error",
                    $"model={Model} status={status} body={bodyText}\n---request---\n{reqBody}");
                if (status == 429 || status == 529)
                {
                    var kind = RateLimitParser.DetectKind(status, bodyText);
                    var retry = RateLimitParser.ExtractRetryAfter(resp, bodyText);
                    throw new LlmRateLimitException(status, retry, Model, bodyText, kind);
                }
                throw new LmmProviderException(status, resp.ReasonPhrase ?? "error",
                    LmmErrorClassifier.Describe(bodyText, Model) ?? $"HTTP {status} from Anthropic",
                    bodyText, RateLimitParser.RetryAfterHeader(resp));
            }

            using var doc = ParseReply(bodyText, "Anthropic");
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                throw NoAnswer(bodyText, "Anthropic");
            var sbText = new StringBuilder();
            string? thinking = null;
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var type = block.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
                if (type == "thinking" && block.TryGetProperty("thinking", out var thought) && thought.ValueKind == JsonValueKind.String)
                    thinking = thought.GetString();
                else if (type == "text" && block.TryGetProperty("text", out var said) && said.ValueKind == JsonValueKind.String)
                    sbText.AppendLine(said.GetString());
            }
            var usage = root.TryGetProperty("usage", out var u) ? u : default;
            var text = sbText.ToString().Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                var stopReason = root.TryGetProperty("stop_reason", out var sr) ? sr.GetString() : "?";
                CommonUtils.LogDiagnostic("anthropic-empty-response",
                    $"model={Model} status={(int)resp.StatusCode} stop_reason={stopReason} body={bodyText}");
            }
            return new LmmResponse
            {
                Text        = text,
                Thinking    = thinking,
                InputTokens = InputTokensUsed(usage),
                OutputTokens= usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("output_tokens", out var output)
                              && output.ValueKind == JsonValueKind.Number && output.TryGetInt32(out var outputCount) ? outputCount : 0,
                CutOff      = root.TryGetProperty("stop_reason", out var stop) && stop.ValueKind == JsonValueKind.String && stop.GetString() == "max_tokens",
            };
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            CommonUtils.LogDiagnostic("llm-request-timeout",
                $"protocol=anthropic model={Model} timeout={_http.Timeout.TotalSeconds:F0}s");
            throw new LmmProviderException(
                status: 408,
                reason: "request-timeout",
                message: $"The provider did not respond within {_http.Timeout.TotalSeconds:F0} seconds. " +
                         "Check the provider endpoint or switch models, then try again.",
                body: ex.Message,
                fromProvider: false);
        }
    }

    /// <summary>
    /// Every input token the request carried. input_tokens leaves out the prompt
    /// read from or written to the cache, so on its own it hid most of each turn.
    /// </summary>
    internal static int InputTokensUsed(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object) return 0;
        var total = 0;
        foreach (var field in new[] { "input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens" })
        {
            if (usage.TryGetProperty(field, out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var tokens)) total += tokens;
        }
        return total;
    }
}

public sealed class OpenAICompatEngine : LMMEngine
{
    private readonly HttpClient _http;

    public OpenAICompatEngine(Vantage.Models.Provider provider)
    {
        Model = string.IsNullOrWhiteSpace(provider.DefaultModel)
            ? "llama-3.3-70b-versatile"  // sensible Groq default
            : provider.DefaultModel.Trim();
        BaseUrl = provider.BaseUrl.TrimEnd('/');
        ApiKey = provider.ApiKey.Trim();
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    }

    /// <summary>
    /// Per base-URL + model memory of whether to ask the server to skip its
    /// hidden "thinking" phase. Reasoning models (nemotron, muse, qwen3, ...)
    /// otherwise spend most of the token budget — and 10+ seconds — on
    /// `reasoning_content` that Vantage never reads, and a short budget such as
    /// the grounding call's can be consumed entirely, leaving `content` null.
    /// true = send the flag, false = provider rejected it, missing = unknown.
    /// </summary>
    private static readonly LlmCapabilities Capabilities = LlmCapabilities.Load();
    private static readonly object CapabilitiesGate = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> SuppressThinking = new(Capabilities.SuppressThinking);

    /// <summary>
    /// Models that think before they answer but return none of it, such as
    /// Gemini and OpenAI's o-series. The thinking counts against max_tokens and
    /// shows only in the usage numbers, so a hard step could think through most
    /// of the agent's 2048 tokens and stop a few lines into its answer. These get
    /// <see cref="HiddenThinkingAllowance"/> more tokens, and are asked to think
    /// less unless the provider rejects `reasoning_effort` (stored as false).
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> HiddenThinking = new(Capabilities.HiddenThinking);

    private const int ReasoningRetryMaxTokensCeiling = 4096;
    internal const int HiddenThinkingAllowance = 4096;
    internal const string HiddenThinkingEffort = "low";

    /// <summary>Hosts that steer thinking with one `reasoning` object, whichever provider answers.</summary>
    internal static readonly HashSet<string> ReasoningFieldHosts = new(StringComparer.OrdinalIgnoreCase) { "openrouter.ai" };

    internal static bool TakesReasoningField(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var address)
        && (ReasoningFieldHosts.Contains(address.Host) || ReasoningFieldHosts.Any(host => address.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)));

    private sealed record OpenAiReply(LmmResponse Response, bool HadReasoning, string? FinishReason, bool EncryptedReasoning = false);

    // Newer OpenAI-style models reject `max_tokens` and fixed temperatures.
    // Learned once per model, so later calls don't pay for the failed request.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> UseMaxCompletionTokens =
        new(Capabilities.UseMaxCompletionTokens.Select(key => new KeyValuePair<string, byte>(key, 0)));
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> OmitTemperature =
        new(Capabilities.OmitTemperature.Select(key => new KeyValuePair<string, byte>(key, 0)));

    /// <summary>
    /// The ways to tell a model not to think. DeepSeek V4.1 Flash on Arena took the first
    /// without a word and thought on 98 of 107 steps all the same, nine times until nothing
    /// was left for the answer. DeepSeek documents the second. A model that goes on after
    /// that too gets <see cref="HiddenThinkingAllowance"/> more tokens, and is asked for less.
    /// </summary>
    internal const int ByTemplateKeys = 0, ByThinkingType = 1, NothingStopsIt = 2;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> ThinkingOffBy = new(Capabilities.ThinkingOffBy);
    // Replies to requests that said not to think, and those that came with thinking.
    private static readonly Dictionary<string, (int Told, int Thought)> ToldNotToThink = new();
    // The smallest max_tokens that a provider called too large for the model.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> TooManyTokens = new();
    private static readonly System.Text.RegularExpressions.Regex TokenLimit = new(
        @"max_(?:completion_)?tokens|completion tokens|maximum context", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Goes on to the next way when this one does nothing. One reply with a little thinking
    /// proves nothing, but one that thought until no answer was left does.
    /// </summary>
    private void NoteThinking(string key, int way, OpenAiReply reply, bool quick)
    {
        // Only the numbers show the thinking of a model that does it out of sight.
        var thinks = reply.HadReasoning || (quick && reply.Response.ThinkingTokens > 0);
        lock (CapabilitiesGate)
        {
            // A second request may have been under way when the first one's answer changed it.
            if (way == NothingStopsIt || ThinkingOffBy.GetValueOrDefault(key) != way) return;
            var (told, thought) = ToldNotToThink.GetValueOrDefault(key);
            ToldNotToThink[key] = (++told, thought += thinks ? 1 : 0);
            var inVain = thinks && string.IsNullOrWhiteSpace(reply.Response.Text);
            if (!inVain && (!thinks || thought < 2 || thought * 2 < told)) return;
            ToldNotToThink.Remove(key);
            // OpenRouter has one field for every model.
            ThinkingOffBy[key] = TakesReasoningField(BaseUrl) ? NothingStopsIt : way + 1;
            RememberCapabilities();
            CommonUtils.LogDiagnostic("llm-thinking-still-on",
                $"model={Model} way={way} next={ThinkingOffBy[key]} thought={thought}/{told} tokens_out={reply.Response.OutputTokens}; the model thinks although it was told not to");
        }
    }

    // Open models whose makers document a way to turn their thinking off, and those of them
    // that take DeepSeek's. Asking any other only costs a refused request.
    private static readonly System.Text.RegularExpressions.Regex HasSwitch = new(
        "deepseek|glm|kimi|qwen|nemotron", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex TakesThinkingType = new(
        "deepseek|glm|kimi", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Whether to tell a model that thinks out of sight not to, for a reply that needs none.
    /// It is never told so otherwise: nothing in its replies shows that it thinks.
    /// </summary>
    private bool AnswersAtOnce(string key, LmmRequest request)
    {
        if (!request.Quick || request.AllowThinking || !HiddenThinking.ContainsKey(key) || SuppressThinking.ContainsKey(key) || !HasSwitch.IsMatch(Model)) return false;
        if (!TakesReasoningField(BaseUrl) && TakesThinkingType.IsMatch(Model)) ThinkingOffBy.TryAdd(key, ByThinkingType);
        return ThinkingOffBy.GetValueOrDefault(key) != NothingStopsIt;
    }

    private static void RememberCapabilities()
    {
        lock (CapabilitiesGate)
        {
            Capabilities.SuppressThinking = new Dictionary<string, bool>(SuppressThinking);
            Capabilities.HiddenThinking = new Dictionary<string, bool>(HiddenThinking);
            Capabilities.ThinkingOffBy = new Dictionary<string, int>(ThinkingOffBy);
            Capabilities.UseMaxCompletionTokens = UseMaxCompletionTokens.Keys.ToList();
            Capabilities.OmitTemperature = OmitTemperature.Keys.ToList();
            Capabilities.Save();
        }
    }

    private static bool LearnParameterRejection(string key, LmmProviderException pex)
    {
        if (pex.HttpStatus is not (400 or 422)) return false;
        var text = $"{pex.Message} {pex.RawBody}";
        var learned = ClassifyParameterRejection(text) switch
        {
            ParameterRejection.MaxTokens => UseMaxCompletionTokens.TryAdd(key, 0),
            ParameterRejection.Temperature => OmitTemperature.TryAdd(key, 0),
            _ => false,
        };
        if (learned) RememberCapabilities();
        return learned;
    }

    internal enum ParameterRejection { None, MaxTokens, Temperature }

    internal static ParameterRejection ClassifyParameterRejection(string error)
    {
        if (error.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase)) return ParameterRejection.MaxTokens;
        if (error.Contains("temperature", StringComparison.OrdinalIgnoreCase)
            && (error.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || error.Contains("not support", StringComparison.OrdinalIgnoreCase)
                || error.Contains("only the default", StringComparison.OrdinalIgnoreCase)))
            return ParameterRejection.Temperature;
        return ParameterRejection.None;
    }

    public override async Task<LmmResponse> GenerateAsync(LmmRequest request, CancellationToken ct)
    {
        var key = $"{BaseUrl}|{Model}";
        var quick = false;

        // Sends with the thinking flag and the lower reasoning effort when they
        // are known to work, and drops either for good if the provider rejects
        // it as an unknown field.
        async Task<OpenAiReply> SendAsync(int maxTokens, bool wantFlag, bool wantLowEffort)
        {
            var useFlag = wantFlag && !(SuppressThinking.TryGetValue(key, out var ok) && !ok);
            // Where thinking cannot be turned off, OpenRouter still takes less of it.
            var cannotStop = TakesReasoningField(BaseUrl) && SuppressThinking.TryGetValue(key, out var stops) && !stops;
            var useEffort = (wantLowEffort || cannotStop) && !(HiddenThinking.TryGetValue(key, out var accepted) && !accepted);
            if (TooManyTokens.TryGetValue(key, out var tooMany) && maxTokens >= tooMany)
                maxTokens = Math.Max(request.MaxTokens, tooMany - HiddenThinkingAllowance);
            var way = ThinkingOffBy.GetValueOrDefault(key);
            try
            {
                var sent = await SendOnceAsync(request, maxTokens, useFlag, useEffort, way, ct);
                if (useFlag) NoteThinking(key, way, sent, quick);
                return sent;
            }
            catch (LmmProviderException pex) when (useFlag && way == ByThinkingType && !TakesReasoningField(BaseUrl)
                && pex.HttpStatus is 400 or 422
                && $"{pex.Message} {pex.RawBody}".Contains("thinking", StringComparison.OrdinalIgnoreCase))
            {
                ThinkingOffBy[key] = NothingStopsIt;
                RememberCapabilities();
                CommonUtils.LogDiagnostic("llm-thinking-type-rejected", $"model={Model} status={pex.HttpStatus}");
                return await SendAsync(Math.Max(maxTokens, request.MaxTokens + HiddenThinkingAllowance), wantFlag, wantLowEffort: true);
            }
            catch (LmmProviderException pex) when (useFlag
                && (pex.HttpStatus == 400 || pex.HttpStatus == 422)
                && (pex.RawBody.Contains("chat_template_kwargs", StringComparison.OrdinalIgnoreCase)
                    || pex.RawBody.Contains("enable_thinking", StringComparison.OrdinalIgnoreCase)
                    // "Reasoning is mandatory for this endpoint and cannot be disabled."
                    || (TakesReasoningField(BaseUrl) && $"{pex.Message} {pex.RawBody}".Contains("reasoning", StringComparison.OrdinalIgnoreCase))))
            {
                SuppressThinking[key] = false;
                RememberCapabilities();
                CommonUtils.LogDiagnostic("llm-thinking-flag-rejected", $"model={Model} status={pex.HttpStatus}");
                return await SendAsync(maxTokens, wantFlag, wantLowEffort);
            }
            catch (LmmProviderException pex) when (useEffort
                && (pex.HttpStatus == 400 || pex.HttpStatus == 422)
                && $"{pex.Message} {pex.RawBody}".Contains(TakesReasoningField(BaseUrl) ? "reasoning" : "reasoning_effort", StringComparison.OrdinalIgnoreCase))
            {
                HiddenThinking[key] = false;
                RememberCapabilities();
                CommonUtils.LogDiagnostic("llm-reasoning-effort-rejected", $"model={Model} status={pex.HttpStatus}");
                return await SendAsync(maxTokens, wantFlag, wantLowEffort);
            }
            catch (LmmProviderException pex) when (LearnParameterRejection(key, pex))
            {
                CommonUtils.LogDiagnostic("llm-parameter-adapted", $"model={Model} status={pex.HttpStatus} msg={pex.Message}");
                return await SendAsync(maxTokens, wantFlag, wantLowEffort);
            }
            catch (LmmProviderException pex) when (maxTokens > request.MaxTokens && pex.HttpStatus is 400 or 422
                && TokenLimit.IsMatch($"{pex.Message} {pex.RawBody}"))
            {
                // The room for thinking is more than this model may write.
                TooManyTokens[key] = maxTokens;
                CommonUtils.LogDiagnostic("llm-room-refused", $"model={Model} status={pex.HttpStatus} max_tokens={maxTokens}");
                return await SendAsync(maxTokens, wantFlag, wantLowEffort);
            }
        }

        var hiddenThinker = HiddenThinking.ContainsKey(key);
        quick = AnswersAtOnce(key, request);
        var turnedOff = SuppressThinking.TryGetValue(key, out var learned) && learned;
        var thinkOnce = turnedOff && request.AllowThinking;
        var thinksAnyway = ThinkingOffBy.GetValueOrDefault(key) == NothingStopsIt;
        var reply = await SendAsync(
            hiddenThinker || thinkOnce || thinksAnyway ? request.MaxTokens + HiddenThinkingAllowance : request.MaxTokens,
            quick || (turnedOff && !thinkOnce),
            // An effort, however low, would ask for the thinking that is being turned off.
            wantLowEffort: !quick && (hiddenThinker || (thinksAnyway && !thinkOnce)));

        if (reply.Response.ThinkingTokens > 0 && !thinkOnce && !HiddenThinking.ContainsKey(key))
        {
            HiddenThinking[key] = true;
            RememberCapabilities();
            CommonUtils.LogDiagnostic("llm-hidden-thinking-detected",
                $"model={Model} thinking_tokens={reply.Response.ThinkingTokens} finish={reply.FinishReason}; allowing {HiddenThinkingAllowance} more tokens and effort={HiddenThinkingEffort} for later calls");
        }

        if (reply.Response.CutOff && reply.Response.ThinkingTokens > 0 && !hiddenThinker && !thinkOnce)
        {
            // Gemini 3.8 Flash thought through most of the 2048 tokens on the
            // hardest steps of a run and stopped a few words into its action,
            // three times in a row. Ask again with room for the thinking.
            CommonUtils.LogDiagnostic("llm-hidden-thinking-retry",
                $"model={Model} thinking_tokens={reply.Response.ThinkingTokens} max_tokens={request.MaxTokens + HiddenThinkingAllowance}");
            reply = await SendAsync(request.MaxTokens + HiddenThinkingAllowance,
                SuppressThinking.TryGetValue(key, out var flagNow) && flagNow, wantLowEffort: true);
        }

        if (reply.HadReasoning && !SuppressThinking.ContainsKey(key))
        {
            // First sighting of a reasoning model: use the flag from now on.
            SuppressThinking[key] = true;
            RememberCapabilities();
            CommonUtils.LogDiagnostic("llm-reasoning-model-detected",
                $"model={Model} content_empty={string.IsNullOrWhiteSpace(reply.Response.Text)} finish={reply.FinishReason}; disabling thinking for later calls");
        }
        else if (reply.HadReasoning && !thinkOnce && !SuppressThinking.GetValueOrDefault(key) && !thinksAnyway)
        {
            // Told nothing, since the provider refuses that, so it needs the room every time.
            ThinkingOffBy[key] = NothingStopsIt;
            RememberCapabilities();
            CommonUtils.LogDiagnostic("llm-thinking-still-on",
                $"model={Model} tokens_out={reply.Response.OutputTokens} accepted=False; the model thinks although it was told not to");
        }

        if (string.IsNullOrWhiteSpace(reply.Response.Text) && (reply.HadReasoning || reply.EncryptedReasoning))
        {
            // The reasoning phase ate the whole budget, or ended without an
            // answer: Mercury 3 twice returned only encrypted reasoning_details
            // and stopped the run. Retry once, now with thinking disabled (when
            // the provider allows it) and at least as much room as before.
            var retryFlag = !SuppressThinking.TryGetValue(key, out var allowed) || allowed;
            var firstTokens = hiddenThinker || thinksAnyway ? request.MaxTokens + HiddenThinkingAllowance : request.MaxTokens;
            var retryTokens = Math.Max(firstTokens, Math.Min(Math.Max(request.MaxTokens * 4, 1024), ReasoningRetryMaxTokensCeiling));
            // It thought although it was told not to, and may again: the same room would
            // end the same way, as it did three times in a row at the end of one run.
            if (reply.HadReasoning && turnedOff && !thinkOnce) retryTokens = Math.Max(retryTokens, firstTokens + HiddenThinkingAllowance);
            CommonUtils.LogDiagnostic("llm-reasoning-empty-retry",
                $"model={Model} finish={reply.FinishReason} thinking_off={retryFlag} max_tokens={retryTokens}");
            reply = await SendAsync(retryTokens, retryFlag, wantLowEffort: HiddenThinking.ContainsKey(key) || ThinkingOffBy.GetValueOrDefault(key) == NothingStopsIt);
            reply.Response.ThoughtInVain = thinkOnce;
        }

        return reply.Response;
    }

    private async Task<OpenAiReply> SendOnceAsync(LmmRequest request, int maxTokens, bool suppressThinking, bool lowEffort, int way, CancellationToken ct)
    {
        var parameterKey = $"{BaseUrl}|{Model}";
        var body = new JsonObject
        {
            ["model"]       = request.Model,
            ["messages"]    = new JsonArray(request.Messages.Select(m => m.DeepClone()).ToArray())
        };
        FillEmptyText(body["messages"]!.AsArray());
        body[UseMaxCompletionTokens.ContainsKey(parameterKey) ? "max_completion_tokens" : "max_tokens"] = maxTokens;
        if (!OmitTemperature.ContainsKey(parameterKey)) body["temperature"] = request.Temperature;
        if (TakesReasoningField(BaseUrl))
        {
            // OpenRouter's own field. A run that sent it chat_template_kwargs instead
            // still spent about 80% of its output on thinking nobody sees.
            if (suppressThinking) body["reasoning"] = new JsonObject { ["enabled"] = false };
            else if (lowEffort) body["reasoning"] = new JsonObject { ["effort"] = HiddenThinkingEffort };
        }
        else if (suppressThinking && way == ByThinkingType)
        {
            // DeepSeek's own API, and gateways that pass its fields on.
            body["thinking"] = new JsonObject { ["type"] = "disabled" };
        }
        else if (suppressThinking)
        {
            // vLLM / NVIDIA NIM chat templates read these; templates that don't
            // know a key ignore it.
            body["chat_template_kwargs"] = new JsonObject
            {
                ["enable_thinking"] = false,
                ["thinking"]        = false
            };
        }
        if (lowEffort && !TakesReasoningField(BaseUrl)) body["reasoning_effort"] = HiddenThinkingEffort;

        var bodyJson = body.ToJsonString();
        // Fail fast — see EnsureBodyUnderLimit. Compactor in LmmAgent.
        EnsureBodyUnderLimit(bodyJson);

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/chat/completions");
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {ApiKey}");
        req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var bodyText = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                var status = (int)resp.StatusCode;
                // Always log the request body too so a 4xx that says
                // "One of the identified items was invalid" can be traced to
                // the specific message item the provider rejected.
                var reqBody = body.ToJsonString();
                if (reqBody.Length > 8_000) reqBody = reqBody[..8_000] + "…";
                CommonUtils.LogDiagnostic("openai-http-error",
                    $"model={Model} status={status} body={bodyText}\n---request---\n{reqBody}");
                if (status == 429 || status == 529)
                {
                    var kind = RateLimitParser.DetectKind(status, bodyText);
                    var retry = RateLimitParser.ExtractRetryAfter(resp, bodyText);
                    throw new LlmRateLimitException(status, retry, Model, bodyText, kind);
                }
                // Surface a cleaned-up provider error so the UI never shows
                // raw Groq JSON. We extract the human-readable `error.message`
                // from the body when present, and classify known Groq quirks
                // (notably "invalid format" / "invalid_request_error") so
                // downstream code can react rather than treat it as a fault.
                throw new LmmProviderException(status, resp.ReasonPhrase ?? "error",
                    LmmErrorClassifier.Describe(bodyText, Model) ?? $"HTTP {status} from {BaseUrl}",
                    bodyText, RateLimitParser.RetryAfterHeader(resp));
            }

            using var doc = ParseReply(bodyText, BaseUrl);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0 || choices[0].ValueKind != JsonValueKind.Object
                || !choices[0].TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
                throw NoAnswer(bodyText, BaseUrl);
            var choice = choices[0];
            var text   = msg.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString() ?? "" : "";
            var finish = choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String ? fr.GetString() : "?";

            // Some models answer with a native tool call even though no tools were
            // offered, and leave the text empty. The call is the action in another
            // form: read as empty, three of them in a row stopped the run with the
            // model's answer thrown away each time.
            if (string.IsNullOrWhiteSpace(text) && ActionFromToolCalls(msg) is { } fromCall)
            {
                text = fromCall.Json;
                CommonUtils.LogDiagnostic("openai-tool-call-as-action",
                    $"model={Model} finish_reason={finish} calls={fromCall.Count} actions={string.Join(",", fromCall.Names)}");
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                CommonUtils.LogDiagnostic("openai-empty-response",
                    $"model={Model} status={(int)resp.StatusCode} finish_reason={finish} body={bodyText}");
            }

            int inTok = 0, outTok = 0, thinkingTok = 0;
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                if (u.TryGetProperty("prompt_tokens", out var pt) && pt.ValueKind == JsonValueKind.Number && pt.TryGetInt32(out var prompt)) inTok = prompt;
                if (u.TryGetProperty("completion_tokens", out var ct2) && ct2.ValueKind == JsonValueKind.Number && ct2.TryGetInt32(out var completion)) outTok = completion;
                thinkingTok = HiddenThinkingTokens(u);
            }

            var hadReasoning =
                (msg.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(rc.GetString()))
                || (msg.TryGetProperty("reasoning", out var rs) && rs.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(rs.GetString()));
            // Thinking returned only in sealed form, as Inception's Mercury does.
            var encryptedReasoning = msg.TryGetProperty("reasoning_details", out var rd)
                && rd.ValueKind == JsonValueKind.Array && rd.GetArrayLength() > 0;

            return new OpenAiReply(
                new LmmResponse { Text = text, InputTokens = inTok, OutputTokens = outTok, CutOff = finish == "length", ThinkingTokens = hadReasoning ? 0 : thinkingTok },
                hadReasoning,
                finish,
                encryptedReasoning);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            CommonUtils.LogDiagnostic("llm-request-timeout",
                $"protocol=openai-compatible model={Model} timeout={_http.Timeout.TotalSeconds:F0}s");
            throw new LmmProviderException(
                status: 408,
                reason: "request-timeout",
                message: $"The provider did not respond within {_http.Timeout.TotalSeconds:F0} seconds. " +
                         "Check the provider endpoint or switch models, then try again.",
                body: ex.Message,
                fromProvider: false);
        }
    }

    /// <summary>
    /// The action a reply gave as native tool calls instead of text, written as
    /// the JSON action Vantage's prompt asks for, or null. A call named after an
    /// action becomes that action with its arguments; a wrapper tool whose
    /// arguments already name the action is taken as it is. Several calls become
    /// a batch, which the executor checks like any other.
    /// </summary>
    internal static (string Json, int Count, IReadOnlyList<string> Names)? ActionFromToolCalls(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return null;
        var steps = new List<JsonObject>();
        if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in calls.EnumerateArray())
            {
                if (call.ValueKind == JsonValueKind.Object && call.TryGetProperty("function", out var function)
                    && StepFromToolCall(function) is { } step)
                    steps.Add(step);
            }
        }
        // The older single-call form.
        else if (message.TryGetProperty("function_call", out var legacy) && StepFromToolCall(legacy) is { } step)
        {
            steps.Add(step);
        }
        if (steps.Count == 0) return null;

        var names = steps.Select(step => step["action"]!.GetValue<string>()).ToList();
        if (steps.Count == 1) return (steps[0].ToJsonString(), 1, names);
        var batch = new JsonArray();
        foreach (var step in steps) batch.Add(step);
        return (new JsonObject { ["action"] = "batch", ["steps"] = batch }.ToJsonString(), steps.Count, names);
    }

    private static JsonObject? StepFromToolCall(JsonElement function)
    {
        if (function.ValueKind != JsonValueKind.Object) return null;
        var name = function.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()?.Trim() : null;

        JsonObject arguments;
        if (!function.TryGetProperty("arguments", out var raw) || raw.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            arguments = new JsonObject();
        }
        else
        {
            try
            {
                // Arguments come as a JSON string, though some servers send the object itself.
                var node = raw.ValueKind == JsonValueKind.String
                    ? (string.IsNullOrWhiteSpace(raw.GetString()) ? new JsonObject() : JsonNode.Parse(raw.GetString()!))
                    : JsonNode.Parse(raw.GetRawText());
                if (node is not JsonObject parsed) return null;
                arguments = parsed;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        if (arguments["action"] is JsonValue inner && inner.TryGetValue<string>(out var innerName) && !string.IsNullOrWhiteSpace(innerName))
            return arguments;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var step = new JsonObject { ["action"] = name };
        foreach (var (key, value) in arguments)
        {
            if (key.Equals("action", StringComparison.OrdinalIgnoreCase)) continue;
            step[key] = value?.DeepClone();
        }
        return step;
    }

    /// <summary>
    /// Thinking tokens in a reply's usage. OpenAI lists them under
    /// completion_tokens_details; Gemini leaves them out of completion_tokens
    /// and counts them only in total_tokens, e.g. prompt 8 + completion 0 = total 13.
    /// </summary>
    internal static int HiddenThinkingTokens(JsonElement usage)
    {
        static int Read(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

        var listed = usage.TryGetProperty("completion_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object
            ? Read(details, "reasoning_tokens") : 0;
        var total = Read(usage, "total_tokens");
        var unlisted = total > 0 ? total - Read(usage, "prompt_tokens") - Read(usage, "completion_tokens") : 0;
        return Math.Max(listed, Math.Max(unlisted, 0));
    }
}
