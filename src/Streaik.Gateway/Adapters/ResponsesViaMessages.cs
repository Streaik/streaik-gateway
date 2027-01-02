using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.OpusCode;
using Streaik.Responses;
using Streaik.Responses.Output;
using Streaik.Responses.Streaming;
using Streaik.Tools;

namespace Streaik.Gateway;

internal static partial class ProtocolAdapters
{
    // Responses clients already round-trip this field as opaque reasoning metadata.
    // The versioned payload carries Google's native steps; it is not an OpenAI signature.
    private const string GoogleResponsesReplayPrefix = "streaik-google-replay-v1:";

    public static async Task ResponsesViaMessagesAsync(GatewayCall call, ResponseRequest request, IMessagesProvider provider, McpToolDefinition[]? mcp = null)
    {
        StreaikGateway.ValidateAnthropicMessageInputs(call, request.MaxOutputTokens);
        var anthropic = call.ProviderId == "anthropic";
        var octen = call.ProviderId == Streaik.Providers.Octen.OctenProvider.Id;
        var opusCode = call.ProviderId == OpusCodeProvider.Id;
        var proxy = call.ProviderId == CondenseChatProvider.Id || octen || opusCode;
        var options = opusCode ? TakeChatOptions(call, call.ProviderId, request.AdditionalProperties)
            : proxy ? TakeScopedOptions(request.AdditionalProperties, call.ProviderId) : null;
        var native = ToMessages(request, mcp, anthropic && MessagesMcp.CanReplayListings(call.Headers, mcp is { Length: > 0 }), anthropic,
            preserveImages: octen || opusCode);
        if (options is not null) native.AdditionalProperties = options;
        var headers = mcp is { Length: > 0 } ? MessagesMcp.Add(mcp, native, call.Headers) : call.Headers;
        if (anthropic) headers = AnthropicToolSearch.Headers(headers, request.Tools);
        if (mcp is { Length: > 0 } && request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } choice && choice.ValueEquals("none"))
            native.ToolChoice = new() { Type = "none" };
        if (request.Stream == true)
        {
            var stream = provider.StreamMessageAsync(native, headers, call.Ct);
            await call.WriteResponsesStreamAsync(ResponseUpdates(proxy ? PreserveProxyMessageExtensions(stream, call.Ct,
                    opusCode ? OpusCodeProvider.Id : CondenseChatProvider.Id) : stream,
                metadataProvider: proxy ? call.ProviderId : null, nativeMcp: mcp is { Length: > 0 }, anthropic: anthropic));
        }
        else
        {
            var result = await provider.CreateMessageAsync(native, headers, call.Ct);
            var response = MessagesRoundResult(call, result, mcp is { Length: > 0 }, anthropic: anthropic);
            if (proxy) AttachProviderMetadata(response, new() { [call.ProviderId] = ProxyMessageExtensions(result) }, call.ProviderId);
            await call.WriteAsync(response);
        }
    }

    private static MessagesRequest ToMessages(ResponseRequest request, McpToolDefinition[]? mcp = null, bool listings = false, bool anthropic = false,
        bool preserveDocuments = false, bool googleInteractions = false, bool preserveImages = false, bool openAIAudio = false,
        bool translatedTextFormat = false, bool thauraMedia = false, bool opaqueChatReasoning = false)
    {
        if (request.Text is not null && !translatedTextFormat || request.Prompt is not null
            || request.Include?.Any(include => !(googleInteractions || opaqueChatReasoning) || include != "reasoning.encrypted_content") == true
            || request.ContextManagement?.Length > 0 || request.AdditionalProperties?.Keys.Any(key => !anthropic || key != "anthropic") == true || request.TopLogprobs is not null
            || request.Truncation is not null || request.MaxToolCalls is not null || request.ServiceTier is not null || request.Metadata?.Count > 0
            || request.User is not null || request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheRetention is not null)
            throw new ContractException("This Responses option has no Messages translation.");
        var history = new MessagesHistory();
        var deferred = anthropic ? AnthropicToolSearch.DeferredFunctions(request.Tools) : null;
        var searches = new HashSet<string>(StringComparer.Ordinal);
        history.Text("system", request.Instructions);
        history.Text("user", request.Input?.Text);
        var latestUser = preserveDocuments ? request.Input?.Items?.OfType<ResponseInputMessage>()
            .LastOrDefault(message => message.Role.ToString().Equals("user", StringComparison.OrdinalIgnoreCase)) : null;
        var labels = (mcp ?? []).Select(server => server.ServerLabel).ToHashSet(StringComparer.Ordinal);
        foreach (var item in request.Input?.Items ?? [])
        {
            switch (item)
            {
                case ResponseInputMessage message when message.AdditionalProperties?.Count is null or 0:
                    var role = message.Role.ToString().ToLowerInvariant();
                    if (thauraMedia && role == "user") history.StartTurn();
                    history.Text(role, message.Content.Text);
                    foreach (var part in message.Content.Parts ?? [])
                    {
                        if (part.AdditionalProperties?.Any(p => p.Key != "annotations" || p.Value.ValueKind != JsonValueKind.Array || p.Value.GetArrayLength() != 0) == true)
                            throw new ContractException("This Responses content has no Messages translation.");
                        if (thauraMedia && role == "user")
                        {
                            var attachment = part switch
                            {
                                InputFilePart { FileId: null, FileUrl: null, FileData: { } file } input => ChatAttachments.ThauraAttachment(file, filename: input.Filename),
                                InputAudioPart { FileId: null, PromptCacheBreakpoint: null, AudioUrl: { } audioUrl,
                                    Format: null or { SampleRate: null, AdditionalProperties: null or { Count: 0 } } } audioPart
                                    => ChatAttachments.ThauraAttachment(audioUrl, audioPart.Format?.Type is { } format
                                        ? ChatAttachments.ThauraAudioMediaType(format) ?? throw ChatAttachments.Unsupported() : null),
                                _ => null
                            };
                            if (attachment is not null)
                            {
                                if (part is InputAudioPart && !ChatAttachments.IsAudio(attachment.Source?.MediaType)) throw ChatAttachments.Unsupported();
                                history.Add(role, attachment);
                                continue;
                            }
                        }
                        if (openAIAudio && role == "user" && part is InputAudioPart { FileId: null, Format: null, PromptCacheBreakpoint: null } audio)
                        {
                            history.Add(role, OpenAIAudioBridge.Attachment(audio.AudioUrl));
                            continue;
                        }
                        if (openAIAudio && role == "user" && part is InputFilePart { FileId: null, FileUrl: null, FileData: { } fileData }
                            && fileData.StartsWith("data:audio/", StringComparison.Ordinal))
                        {
                            history.Add(role, OpenAIAudioBridge.Attachment(fileData));
                            continue;
                        }
                        if ((googleInteractions || preserveImages || thauraMedia) && role == "user" && part is InputImagePart { FileId: null, ImageUrl: { } url })
                        {
                            if (ChatAttachments.IsLink(url)) history.Add(role, new() { Type = "image", Source = new() { Type = "url", Url = url } });
                            else
                            {
                                var split = url.IndexOf(";base64,", StringComparison.Ordinal);
                                if (split <= 5 || !url.StartsWith("data:", StringComparison.Ordinal) || !ChatAttachments.IsImage(url[5..split]))
                                    throw ChatAttachments.Unsupported();
                                history.Add(role, ChatAttachments.ToMessages(new FileUIPart { MediaType = url[5..split], Url = url }, viaChat: true));
                            }
                            continue;
                        }
                        if (preserveDocuments && role == "user" && part is InputFilePart or InputImagePart)
                        {
                            if (ReferenceEquals(message, latestUser)) history.Add(role, OcrAttachment(part));
                            continue;
                        }
                        history.Text(role, part switch { InputTextPart text => text.Text, OutputTextPart text => text.Text,
                            _ => throw new ContractException("This Responses adapter supports only text messages.") });
                    }
                    break;
                case ResponseFunctionCallItem function when function.Namespace is null:
                    history.Tool(function.CallId, function.Name, MessagesHistory.ParseArguments(function.Arguments));
                    if (deferred is not null && function.Name == HostedToolTurn.ToolSearch) searches.Add(function.CallId);
                    break;
                case ResponseFunctionCallOutputItem { StructuredOutput: null } result:
                    var resultId = result.CallId ?? throw new ContractException("Missing function call ID.");
                    var references = deferred is not null && searches.Contains(resultId) ? AnthropicToolSearch.References(result.Output, deferred) : null;
                    var running = anthropic && result.Status == "running";
                    history.Result(resultId, references ?? new MessagesContent(result.Output),
                        running ? null : anthropic && result.Status == "failed", running ? "running" : null);
                    break;
                case ResponseReasoningItem reasoning when googleInteractions
                    && reasoning.EncryptedContent is { } payload && payload.StartsWith(GoogleResponsesReplayPrefix, StringComparison.Ordinal):
                    var snapshot = ReadGoogleResponsesReplay(payload) ?? throw new ContractException("Invalid Google replay metadata.");
                    history.Add("assistant", new() { Type = GoogleGeminiProvider.InteractionReplayKey, Data = snapshot.GetRawText() });
                    break;
                case ResponseReasoningItem { EncryptedContent: { Length: > 0 } opaque } when opaqueChatReasoning:
                    history.Add("assistant", new() { Type = "redacted_thinking", Data = opaque });
                    break;
                case ResponseReasoningItem:
                    break; // Responses reasoning is not replayable as native Messages history.
                case NativeAssistantTurn turn:
                    foreach (var block in turn.Blocks)
                    {
                        history.Add("assistant", block);
                        if (deferred is not null && block is { Type: "tool_use", Name: HostedToolTurn.ToolSearch, Id: { } searchId }) searches.Add(searchId);
                    }
                    break;
                case ResponseMcpListToolsItem { ServerLabel: { } listingLabel, Tools: { ValueKind: JsonValueKind.Array } tools }
                    when listings && labels.Contains(listingLabel):
                    history.Add("assistant", new MessageContentBlock { Type = "mcp_tool_listing", AdditionalProperties = new()
                    { ["mcp_server_name"] = JsonSerializer.SerializeToElement(listingLabel), ["tools"] = tools } });
                    break;
                case ResponseMcpCallItem { ServerLabel: OpenAIAudioBridge.Provider, Status: "completed", Output: { } outputAudio } audioCall
                    when openAIAudio && OpenAIAudioBridge.IsReceipt(audioCall.Id, audioCall.Name):
                    history.Add("assistant", OpenAIAudioBridge.Replay(outputAudio));
                    break;
                case ResponseMcpCallItem { Id: { Length: > 0 } id, ServerLabel: { } label, Name: { Length: > 0 } name,
                    Arguments: { } args, Status: "failed" or "completed" } call when labels.Contains(label):
                    var output = call.Status == "failed" ? call.Error : call.Output;
                    if (output is not { ValueKind: JsonValueKind.String or JsonValueKind.Array } content)
                        throw new ContractException("Invalid provider MCP result in Messages history.");
                    history.Add("assistant", new MessageContentBlock { Type = "mcp_tool_use", Id = id, Name = name,
                        ServerName = label, Input = MessagesHistory.ParseArguments(args) });
                    history.Add("assistant", new MessageContentBlock { Type = "mcp_tool_result", ToolUseId = id, IsError = call.Status == "failed",
                        Content = content.Deserialize<MessagesContent>(MessagesJson.Default) });
                    break;
                default: throw new ContractException("This Responses input item has no Messages translation.");
            }
        }
        var native = history.Build(request.Model!, request.MaxOutputTokens, request.Temperature, request.TopP, request.Stream);
        ReasoningBridge.SetMessagesEffort(native, ReasoningBridge.FromResponses(request.Reasoning));
        if (request.Tools is { Count: > 0 })
            native.Tools = request.Tools.Select(tool => MessageFunction(tool, anthropic)).ToList();
        if (request.ToolChoice is JsonElement choice)
        {
            native.ToolChoice = choice.ValueKind switch
            {
                JsonValueKind.String => choice.GetString() switch
                {
                    "none" => null, "auto" => new MessageToolChoice(), "required" => new MessageToolChoice { Type = "any" },
                    _ => throw new ContractException("Unsupported Responses tool_choice.")
                },
                JsonValueKind.Object when choice.TryGetProperty("type", out var type) && type.GetString() == "function"
                    && choice.TryGetProperty("name", out var name) => new MessageToolChoice { Type = "tool", Name = name.GetString() },
                _ => throw new ContractException("Unsupported Responses tool_choice.")
            };
            if (choice.ValueKind == JsonValueKind.String && choice.GetString() == "none") native.Tools = null;
        }
        if (anthropic && request.AdditionalProperties?.TryGetValue("anthropic", out var options) == true)
            ApplyAnthropicOptions(native, options, request.ToolChoice is not JsonElement { ValueKind: JsonValueKind.String } mode || !mode.ValueEquals("none"));
        if (MessagesMcp.WireTools(native).Any() && request.ParallelToolCalls.HasValue)
            (native.ToolChoice ??= new MessageToolChoice()).DisableParallelToolUse = !request.ParallelToolCalls.Value;
        return native;
    }

    private static MessageContentBlock OcrAttachment(ResponseContentPart part)
    {
        var (value, filename) = part switch
        {
            InputFilePart { FileId: null, FileUrl: { } url, FileData: null } file when ChatAttachments.IsLink(url) => (url, file.Filename),
            InputFilePart { FileId: null, FileData: { } data, FileUrl: null } file => (data, file.Filename),
            InputImagePart { FileId: null, ImageUrl: { } image } => (image, null),
            _ => throw ChatAttachments.Unsupported()
        };
        if (ChatAttachments.IsLink(value)) return new() { Type = "document", Title = filename, Source = new() { Type = "url", Url = value } };
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma <= 12 || !value.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw ChatAttachments.Unsupported();
            return new() { Type = "document", Title = filename, Source = new() { Type = "base64", MediaType = value[5..(comma - 7)], Data = value[(comma + 1)..] } };
        }
        return new() { Type = "document", Title = filename, Source = new() { Type = "base64", Data = value } };
    }

    private static void ApplyAnthropicOptions(MessagesRequest native, JsonElement options, bool toolsAllowed)
    {
        if (options.ValueKind != JsonValueKind.Object) throw new ContractException("Anthropic Responses options must be an object.");
        foreach (var option in options.EnumerateObject())
        {
            switch (option.Name)
            {
                case "thinking":
                case "output_config":
                case "container":
                case "cache_control":
                case "top_k":
                case "stop_sequences":
                case "inference_geo":
                case "speed":
                    // Do not write both a bridged typed value and the native override.
                    if (option.Name == "thinking") native.Thinking = null;
                    if (option.Name == "output_config") native.OutputConfig = null;
                    (native.AdditionalProperties ??= new(StringComparer.Ordinal))[option.Name] = option.Value;
                    break;
                case "tools" when toolsAllowed:
                    AddAnthropicTools(native, option.Value);
                    break;
                case "tools": break;
                default: throw new ContractException("An Anthropic Responses option is unsupported or controlled by the bridge.");
            }
        }
    }

    private static void AddAnthropicTools(MessagesRequest native, JsonElement tools)
    {
        if (tools.ValueKind != JsonValueKind.Array) throw new ContractException("Anthropic's native tools must be an array.");
        var names = MessagesMcp.WireTools(native).Select(tool => tool.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
        var additions = new List<JsonElement>();
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object || !tool.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || name.GetString() is not ("code_execution" or "web_fetch" or "web_search" or "advisor")
                || !tool.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || !IsAnthropicToolVersion(name.GetString()!, type.GetString()!))
                throw new ContractException("Only supported Anthropic server tools can be configured in native Responses options.");
            if (names.Add(name.GetString())) additions.Add(tool);
        }
        if (additions.Count != 0) MessagesMcp.AppendTools(native, additions);
    }

    private static bool IsAnthropicToolVersion(string name, string type) => type.StartsWith(name + "_", StringComparison.Ordinal)
        && type.Length == name.Length + 9 && type.AsSpan(name.Length + 1).IndexOfAnyExceptInRange('0', '9') < 0;

    private static MessageToolDefinition MessageFunction(ResponseToolDefinition tool) => MessageFunction(tool, anthropic: false);

    private static MessageToolDefinition MessageFunction(ResponseToolDefinition tool, bool anthropic)
    {
        if (anthropic && tool.Type == WaitToolDefinition.AnthropicType)
            return new MessageToolDefinition { Name = "wait", Type = WaitToolDefinition.AnthropicType,
                MaxWaitSeconds = Element(tool.Extra, "max_wait_seconds")?.GetInt32() };
        if (tool.Type != "function" || tool.Extra is null || tool.Extra.Keys.Any(k => k is not ("name" or "description" or "parameters" or "strict" or "defer_loading")
            && !(anthropic && k == "allowed_callers")))
            throw new ContractException("Only function tools can be translated to Messages.");
        return new MessageToolDefinition { Name = String(tool.Extra, "name") ?? throw new ContractException("Missing function tool name."),
            Description = String(tool.Extra, "description"), InputSchema = Element(tool.Extra, "parameters"),
            AllowedCallers = anthropic && Element(tool.Extra, "allowed_callers") is { ValueKind: JsonValueKind.Array } callers
                ? callers.Deserialize<List<string>>() : null,
            DeferLoading = Element(tool.Extra, "defer_loading") is { ValueKind: JsonValueKind.True or JsonValueKind.False } defer ? defer.GetBoolean() : null,
            Strict = Element(tool.Extra, "strict") is { ValueKind: JsonValueKind.True or JsonValueKind.False } strict ? strict.GetBoolean() : null };
    }

    private static ResponseResult MessagesRoundResult(GatewayCall call, MessagesResponse result, bool nativeMcp, bool hosted = false,
        IReadOnlyList<ResponseInputItem>? earlierMcp = null, bool anthropic = false)
    {
        var items = new List<object>(earlierMcp ?? []);
        var id = result.Id ?? throw new IOException("Missing upstream message ID.");
        var mcp = nativeMcp ? McpItems(result.Content).ToDictionary(item => item.Id!, StringComparer.Ordinal) : null;
        for (var index = 0; index < result.Content.Count; index++)
        {
            var block = result.Content[index];
            if (nativeMcp && block.Type is "mcp_tool_listing" or "mcp_tool_use" or "mcp_tool_result")
            {
                if (McpListing(id, index, block) is { } listing) items.Add(listing);
                if (block.Type == "mcp_tool_use" && block.Id is { } callId && mcp?.GetValueOrDefault(callId) is { } tool) items.Add(tool);
            }
            else if (block.Type == "redacted_thinking" || anthropic && IsAnthropicServerBlock(block.Type)) continue;
            else if (!hosted || block.Type is "text" or "tool_use" or "thinking") items.Add(OutputItem(id, index, block, anthropic));
        }
        var response = ResponseResultFrom(id, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), items, result.Usage, result.StopReason);
        response.Model = result.Model ?? call.NativeModel;
        GatewayPricing.Attach(response, GatewayPricing.Cost(result.Metadata));
        return response;
    }

    private static ResponseMcpListToolsItem? McpListing(string id, int index, MessageContentBlock block) =>
        block.Type == "mcp_tool_listing" && String(block.AdditionalProperties, "mcp_server_name") is { } label
            && Element(block.AdditionalProperties, "tools") is { ValueKind: JsonValueKind.Array } tools
                ? new() { Id = $"{id}_{index}", ServerLabel = label, Tools = tools } : null;

    private static string? String(Dictionary<string, JsonElement>? fields, string key)
        => Element(fields, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static JsonElement? Element(Dictionary<string, JsonElement>? fields, string key)
        => fields?.TryGetValue(key, out var value) == true ? value : null;

    private static object OutputItem(string id, int index, MessageContentBlock block, bool anthropic = false) => block switch
    {
        { Type: "text" } => new ResponseOutputMessage { Id = $"{id}_{index}",
            Role = ResponseRole.Assistant, Status = "completed", Content = [new ResponseOutputText { Text = block.Text ?? "",
                Annotations = (block.Citations ?? []).Where(c => ChatAttachments.IsLink(c.Url)).Select(citation => (ResponseOutputAnnotation)ResponseCitation(citation)).ToList() }] },
        { Type: "tool_use" } => new ResponseFunctionCallItem { Id = $"{id}_{index}", CallId = block.Id!, Name = block.Name!,
            Status = "completed", Arguments = block.Input?.GetRawText() ?? "{}" },
        { Type: "thinking" } => new ResponseReasoningItem { Id = $"{id}_{index}", Summary = Summary(block.Thinking) },
        { Type: GoogleGeminiProvider.InteractionReplayKey, Data: { } replay } => GoogleReplayItem(id, index, replay),
        { Type: "image", Source: { Type: "base64", Data: { } data, MediaType: { } mime } } when !anthropic
            => new ResponseOutputImageGenerationCall { Id = $"ig_{id}_{index}", Status = "completed", Result = data,
                OutputFormat = mime switch { "image/jpeg" => "jpeg", "image/webp" => "webp", _ => "png" } },
        _ => throw new IOException("This Messages block cannot be represented as Responses output.")
    };

    private static ResponseOutputUrlCitation ResponseCitation(MessageCitation citation) => new()
    {
        Url = citation.Url!, Title = citation.Title ?? citation.Url!, StartIndex = citation.StartCharIndex ?? 0,
        EndIndex = citation.EndCharIndex ?? 0, AdditionalProperties = citation.AdditionalProperties
    };

    // Server-side calls are not caller function calls. Keep the visible answer without exposing
    // native tool results (including generated-file handles) through the Responses projection.
    private static bool IsAnthropicServerBlock(string type) => type == "server_tool_use" || type.EndsWith("_tool_result", StringComparison.Ordinal);

    private static List<ResponseReasoningSummaryTextPart> Summary(string? text)
        => string.IsNullOrEmpty(text) ? [] : [new() { Text = text }];

    private static ResponseReasoningItem OpaqueChatReasoningItem(string id, int index, string data)
        => new() { Id = $"rs_{id}_{index}", Summary = [], EncryptedContent = data };

    private static ResponseReasoningItem GoogleReplayItem(string id, int index, string replay) => new()
    {
        Id = $"rs_{id}_{index}", Summary = [], EncryptedContent = GoogleResponsesReplayPrefix + replay
    };

    internal static JsonElement? ReadGoogleResponsesReplay(string? payload)
    {
        if (payload?.StartsWith(GoogleResponsesReplayPrefix, StringComparison.Ordinal) != true) return null;
        try
        {
            using var snapshot = JsonDocument.Parse(payload.AsMemory(GoogleResponsesReplayPrefix.Length));
            return snapshot.RootElement.ValueKind == JsonValueKind.Object ? snapshot.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static IEnumerable<ResponseMcpCallItem> McpItems(IEnumerable<MessageContentBlock> blocks)
    {
        var calls = new Dictionary<string, MessageContentBlock>(StringComparer.Ordinal);
        foreach (var block in blocks)
        {
            if (block is { Type: "mcp_tool_use", Id: { } id }) calls.Add(id, block);
            else if (block is { Type: "mcp_tool_result", ToolUseId: { } callId } && calls.Remove(callId, out var call))
            {
                yield return McpCall(call, block);
            }
        }
    }

    private static ResponseMcpCallItem McpCall(MessageContentBlock call, MessageContentBlock? result)
    {
        var content = result is null ? (JsonElement?)null
            : call.ServerName == OpenAIAudioBridge.Provider && OpenAIAudioBridge.IsReceipt(call.Id, call.Name) && result.Content?.Text is { } audio
                ? JsonSerializer.Deserialize<JsonElement>(audio) : JsonSerializer.SerializeToElement(result.Content, MessagesJson.Default);
        return new() { Id = call.Id, Name = call.Name, ServerLabel = call.ServerName,
            Status = result is null ? "incomplete" : result.IsError == true ? "failed" : "completed", Arguments = call.Input?.GetRawText() ?? "{}",
            Output = result?.IsError == true ? null : content, Error = result?.IsError == true ? content : null };
    }

    private static ResponseResult ResponseResultFrom(string id, long created, List<object> items, MessagesUsage? usage, string? stop, bool running = false)
    {
        var reason = stop switch { "max_tokens" or "model_context_window_exceeded" => "max_output_tokens", "refusal" => "content_filter", _ => null };
        var input = MessagesHistory.TotalInput(usage);
        var output = usage?.OutputTokens;
        return new ResponseResult { Id = id, CreatedAt = created, Output = items,
            Status = running ? "in_progress" : reason is null ? "completed" : "incomplete",
            IncompleteDetails = reason is null ? null : JsonSerializer.SerializeToElement(new { reason }),
            Usage = usage is null ? null : new ResponseUsage { InputTokens = input, OutputTokens = output, TotalTokens = input + output,
                InputTokensDetails = new ResponseInputTokensDetails { CachedTokens = usage.CacheReadInputTokens, CacheWriteTokens = usage.CacheCreationInputTokens },
                OutputTokensDetails = new ResponseOutputTokensDetails { ReasoningTokens = usage.OutputTokensDetails?.ThinkingTokens } } };
    }

    private static async IAsyncEnumerable<ResponseStreamPart> ResponseUpdates(IAsyncEnumerable<MessageStreamPart> source, string? metadataProvider = null,
        bool nativeMcp = false, bool hosted = false, IReadOnlyList<ResponseInputItem>? earlierMcp = null, bool anthropic = false)
    {
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var usage = new MessagesUsage();
        var blocks = new SortedDictionary<int, (MessageContentBlock Block, StringBuilder Arguments)>();
        var mcpBlocks = new SortedDictionary<int, (MessageContentBlock Block, StringBuilder Arguments)>();
        var omittedBlocks = new HashSet<int>();
        var pendingMcp = new Dictionary<string, (int Index, MessageContentBlock Call)>(StringComparer.Ordinal);
        var nativeItems = new SortedDictionary<int, ResponseInputItem>();
        var precedingItems = earlierMcp?.Count ?? 0;
        var id = "";
        string? upstreamModel = null;
        GatewayPrice? cost = null;
        var sequence = 0;
        string? stop = null;
        string ItemId(int i) => $"{id}_{i}";
        ResponseStreamAnnotation StreamCitation(MessageCitation citation) => JsonSerializer.SerializeToElement<ResponseOutputAnnotation>(
            ResponseCitation(citation), ResponseJson.Default).Deserialize<ResponseStreamAnnotation>(ResponseJson.Default)!;
        ResponseStreamContentPart Text(string? text, List<MessageCitation>? citations = null) => new()
        { Type = "output_text", Text = text ?? "", Annotations = (citations ?? []).Where(c => ChatAttachments.IsLink(c.Url)).Select(StreamCitation).ToArray() };
        ResponseStreamContentPart Thought(string? text) => new() { Type = "summary_text", Text = text ?? "" };
        ResponseStreamItem StreamItem(int i, MessageContentBlock block, bool done) => block.Type switch
        {
            "text" => new() { Type = "message", Id = ItemId(i), Status = done ? "completed" : "in_progress", Role = "assistant",
                Content = JsonSerializer.SerializeToElement(done ? new[] { Text(block.Text, block.Citations) } : [], ResponseJson.Default) },
            "thinking" => new() { Type = "reasoning", Id = ItemId(i), AdditionalProperties = new()
                { ["summary"] = JsonSerializer.SerializeToElement(Summary(done ? block.Thinking : null), ResponseJson.Default) } },
            "image" => done ? JsonSerializer.SerializeToElement(OutputItem(id, i, block), ResponseJson.Default).Deserialize<ResponseStreamItem>(ResponseJson.Default)!
                : new() { Type = "image_generation_call", Id = $"ig_{ItemId(i)}", Status = "in_progress" },
            _ => new() { Type = "function_call", Id = ItemId(i), Status = done ? "completed" : "in_progress",
                Name = block.Name, CallId = block.Id, Arguments = JsonSerializer.SerializeToElement(done ? block.Input?.GetRawText() ?? "{}" : "") }
        };
        await foreach (var part in source)
        {
            var nativeIndex = part.Index ?? -1;
            var index = precedingItems + nativeIndex - omittedBlocks.Count(key => key < nativeIndex);
            switch (part)
            {
                case { Type: "message_start", Message: { } message }:
                    id = message.Id!;
                    upstreamModel = message.Model;
                    MessagesHistory.MergeUsage(usage, message.Usage);
                    yield return new ResponseCreated { SequenceNumber = sequence++, Response = ResponseResultFrom(id, created, [], null, null, running: true) };
                    for (var prior = 0; prior < precedingItems; prior++)
                    {
                        var item = earlierMcp![prior];
                        nativeItems.Add(prior, item);
                        foreach (var update in NativeItemEvents(prior, item)) yield return update;
                    }
                    break;
                case { Type: "content_block_start", ContentBlock: { Type: "text" or "tool_use" or "thinking" or "image" } block }
                    when !anthropic || block.Type != "image":
                    blocks.Add(index, (block, new StringBuilder()));
                    yield return new ResponseOutputItemAdded { SequenceNumber = sequence++, OutputIndex = index, Item = StreamItem(index, block, false) };
                    if (block.Type == "text")
                    {
                        yield return new ResponseContentPartAdded { SequenceNumber = sequence++, OutputIndex = index, ItemId = ItemId(index), Part = Text("") };
                        if (!string.IsNullOrEmpty(block.Text)) yield return new ResponseOutputTextDelta
                            { SequenceNumber = sequence++, Outputindex = index, ItemId = ItemId(index), Delta = block.Text };
                        var initialIndex = 0;
                        foreach (var initial in block.Citations ?? [])
                            if (ChatAttachments.IsLink(initial.Url))
                                yield return new ResponseOutputTextAnnotationAdded { SequenceNumber = sequence++, OutputIndex = index,
                                    ItemId = ItemId(index), AnnotationIndex = initialIndex++, Annotation = StreamCitation(initial) };
                    }
                    else if (block.Type == "thinking")
                    {
                        yield return new ResponseReasoningSummaryPartAdded { SequenceNumber = sequence++, OutputIndex = index, ItemId = ItemId(index), Part = Thought("") };
                        if (!string.IsNullOrEmpty(block.Thinking)) yield return new ResponseReasoningSummaryTextDelta
                            { SequenceNumber = sequence++, OutputIndex = index, ItemId = ItemId(index), Delta = block.Thinking };
                    }
                    break;
                case { Type: "content_block_start", ContentBlock: { Type: "mcp_tool_use" or "mcp_tool_result" or "mcp_tool_listing" } block } when nativeMcp:
                    mcpBlocks.Add(nativeIndex, (block, new StringBuilder()));
                    if (block.Type == "mcp_tool_result") omittedBlocks.Add(nativeIndex);
                    break;
                case { Type: "content_block_start", ContentBlock: { Type: "redacted_thinking", Data: { } opaque } } when metadataProvider == SarashinaProvider.Id:
                    var opaqueItem = OpaqueChatReasoningItem(id, index, opaque);
                    nativeItems.Add(index, opaqueItem);
                    foreach (var update in NativeItemEvents(index, opaqueItem)) yield return update;
                    break;
                case { Type: "content_block_start", ContentBlock.Type: "redacted_thinking" }: omittedBlocks.Add(nativeIndex); break;
                case { Type: "content_block_start", ContentBlock: { } server } when anthropic && IsAnthropicServerBlock(server.Type):
                    omittedBlocks.Add(nativeIndex); break;
                case { Type: "content_block_start" } when hosted: omittedBlocks.Add(nativeIndex); break;
                case { Type: "content_block_delta", Delta.PartialJson: { } args } when mcpBlocks.TryGetValue(nativeIndex, out var mcpBlock):
                    mcpBlock.Arguments.Append(args); break;
                case { Type: "content_block_stop" } when mcpBlocks.TryGetValue(nativeIndex, out var mcpBlock):
                    if (mcpBlock.Arguments.Length > 0) mcpBlock.Block.Input = MessagesHistory.ParseArguments(mcpBlock.Arguments.ToString());
                    var nativeBlock = mcpBlock.Block;
                    if (nativeBlock is { Type: "mcp_tool_use", Id: { } callId }) pendingMcp.Add(callId, (index, nativeBlock));
                    else if (nativeBlock is { Type: "mcp_tool_result", ToolUseId: { } resultId } && pendingMcp.Remove(resultId, out var toolCall))
                    {
                        var item = McpCall(toolCall.Call, nativeBlock);
                        nativeItems.Add(toolCall.Index, item);
                        foreach (var update in NativeItemEvents(toolCall.Index, item)) yield return update;
                    }
                    else if (nativeBlock.Type == "mcp_tool_listing")
                    {
                        var item = McpListing(id, index, nativeBlock) ?? throw new IOException("Invalid Anthropic MCP tool listing.");
                        nativeItems.Add(index, item);
                        foreach (var update in NativeItemEvents(index, item)) yield return update;
                    }
                    break;
                case { Type: "content_block_delta" } when mcpBlocks.ContainsKey(nativeIndex) || omittedBlocks.Contains(nativeIndex): break;
                case { Type: "content_block_delta", Delta: { Type: "thinking_delta", Thinking: { Length: > 0 } thought } }
                    when blocks.TryGetValue(index, out var reasoning) && reasoning.Block.Type == "thinking":
                    reasoning.Block.Thinking += thought;
                    yield return new ResponseReasoningSummaryTextDelta { SequenceNumber = sequence++, OutputIndex = index, ItemId = ItemId(index), Delta = thought }; break;
                case { Type: "content_block_delta", Delta.Type: "signature_delta" or "thinking_delta" }: break;
                case { Type: "content_block_delta", Delta: { Type: "citations_delta", Citation: { } citation } }
                    when blocks.TryGetValue(index, out var cited) && cited.Block.Type == "text":
                    var citations = cited.Block.Citations ??= [];
                    var annotationIndex = citations.Count(c => ChatAttachments.IsLink(c.Url));
                    citations.Add(citation);
                    if (!ChatAttachments.IsLink(citation.Url)) break;
                    yield return new ResponseOutputTextAnnotationAdded { SequenceNumber = sequence++, OutputIndex = index,
                        ItemId = ItemId(index), AnnotationIndex = annotationIndex, Annotation = StreamCitation(citation) };
                    break;
                case { Type: "content_block_delta", Delta.Text: { } text } when blocks.TryGetValue(index, out var current):
                    current.Block.Text += text;
                    yield return new ResponseOutputTextDelta { SequenceNumber = sequence++, Outputindex = index, ItemId = ItemId(index), Delta = text }; break;
                case { Type: "content_block_delta", Delta.PartialJson: { } args } when blocks.TryGetValue(index, out var current):
                    current.Arguments.Append(args);
                    yield return new ResponseFunctionCallArgumentsDelta { SequenceNumber = sequence++, OutputIndex = index, ItemId = ItemId(index), Delta = args }; break;
                case { Type: "content_block_stop" } when blocks.TryGetValue(index, out var current):
                    if (current.Block.Type == "text")
                    {
                        yield return new ResponseOutputTextDone { SequenceNumber = sequence++, Outputindex = index, ItemId = ItemId(index), Text = current.Block.Text ?? "" };
                        yield return new ResponseContentPartDone { SequenceNumber = sequence++, OutputIndex = index, ItemId = ItemId(index),
                            Part = Text(current.Block.Text, current.Block.Citations) };
                    }
                    else if (current.Block.Type == "thinking")
                    {
                        yield return new ResponseReasoningSummaryTextDone { SequenceNumber = sequence++, OutputIndex = index, ItemId = ItemId(index), Text = current.Block.Thinking ?? "" };
                        yield return new ResponseReasoningSummaryPartDone { SequenceNumber = sequence++, OutputIndex = index, ItemId = ItemId(index), Part = Thought(current.Block.Thinking) };
                    }
                    else if (current.Block.Type == "image")
                        yield return new ResponseImageGenerationCallCompleted { SequenceNumber = sequence++, OutputIndex = index, ItemId = $"ig_{ItemId(index)}" };
                    else
                    {
                        if (current.Arguments.Length > 0) current.Block.Input = MessagesHistory.ParseArguments(current.Arguments.ToString());
                        yield return new ResponseFunctionCallArgumentsDone { SequenceNumber = sequence++, OutputIndex = index, ItemId = ItemId(index),
                            Arguments = current.Block.Input?.GetRawText() ?? "{}" };
                    }
                    yield return new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = index, Item = StreamItem(index, current.Block, true) }; break;
                case { Type: "message_delta" }:
                    cost = GatewayPricing.Cost(part.Metadata) ?? cost;
                    stop = part.Delta?.StopReason ?? stop;
                    MessagesHistory.MergeUsage(usage, part.Usage); break;
                case { Type: "message_stop" }:
                    foreach (var pending in pendingMcp.Values)
                    {
                        var item = McpCall(pending.Call, null);
                        nativeItems.Add(pending.Index, item);
                        foreach (var update in NativeItemEvents(pending.Index, item)) yield return update;
                    }
                    if (part.AdditionalProperties?.GetValueOrDefault(GoogleGeminiProvider.InteractionReplayKey) is { ValueKind: JsonValueKind.Object } replay)
                    {
                        var replayIndex = blocks.Keys.Concat(nativeItems.Keys).DefaultIfEmpty(-1).Max() + 1;
                        var item = GoogleReplayItem(id, replayIndex, replay.GetRawText());
                        nativeItems.Add(replayIndex, item);
                        foreach (var update in NativeItemEvents(replayIndex, item)) yield return update;
                    }
                    var items = blocks.Select(entry => (Index: entry.Key, Item: OutputItem(id, entry.Key, entry.Value.Block, anthropic)))
                        .Concat(nativeItems.Select(entry => (Index: entry.Key, Item: (object)entry.Value)))
                        .OrderBy(entry => entry.Index).Select(entry => entry.Item).ToList();
                    var result = ResponseResultFrom(id, created, items, usage, stop);
                    if (upstreamModel is not null) result.Model = upstreamModel;
                    AttachProviderMetadata(result, part.Metadata, metadataProvider);
                    GatewayPricing.Attach(result, GatewayPricing.Cost(part.Metadata) ?? cost);
                    yield return result.Status == "incomplete" ? new ResponseIncompleteEvent { SequenceNumber = sequence++, Response = result }
                        : new ResponseCompleted { SequenceNumber = sequence++, Response = result };
                    yield break;
                case { Type: "error" }: throw new UpstreamStreamException(part.Error?.Message);
                case { Type: "content_block_start" or "content_block_delta" }:
                    throw new IOException("This Messages event cannot be represented as Responses output.");
            }
        }
        throw new IOException("Messages stream ended without message_stop.");

        IEnumerable<ResponseStreamPart> NativeItemEvents(int index, ResponseInputItem value)
        {
            var item = JsonSerializer.SerializeToElement(value, ResponseJson.Default).Deserialize<ResponseStreamItem>(ResponseJson.Default)!;
            yield return new ResponseOutputItemAdded { SequenceNumber = sequence++, OutputIndex = index, Item = item };
            yield return new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = index, Item = item };
        }
    }
}
