using System.Text;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Providers;

namespace Streaik.Gateway;

// Use the existing Messages content/event vocabulary as the bridge to Responses and Vercel.
// This is an in-process mapping: no Messages endpoint or provider is called.
internal static class ChatCompletionsBridge
{
    internal const string GoogleMediaBlockPrefix = "google_interaction_media_";
    internal const string NativeToolItem = "nativeItem";
    private const string ReasoningField = "streaik_chat_reasoning_field";

    private static string? OpaqueReasoning(Dictionary<string, JsonElement>? fields)
        => fields?.GetValueOrDefault("reasoning") is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static bool ReplaysToolMetadata(string provider) => provider is SkypoolTokenProvider.Id or StreamLakeProvider.Id or SudoRouterProvider.Id
        or "kraftonai" or "nrpnautilus" or "omniakey"
        or WaibeeProvider.Id or WayMoreProvider.Id or ShisaAIProvider.Id
        or ButlerComputeProvider.Id or GeluAIProvider.Id or GPUtwProvider.Id or GenZiAIProvider.Id
        or PowerspringProvider.Id or HackrouterProvider.Id or HopscotchLabsProvider.Id or NRouterProvider.Id or LowRouterProvider.Id or AuroraProvider.Id or SoniloProvider.Id
        or WebvinesProvider.Id or ViaProvider.Id or MorseProvider.Id;

    public static ChatCompletionOptions Request(MessagesRequest request, int? maxTokens, bool translatePresentation = false,
        bool documentUrls = false, bool googleInteractions = false, bool replayReasoning = false, bool preserveDocuments = false,
        bool preserveTextParts = false, bool openAIAudio = false, bool thauraMedia = false, bool replayToolMetadata = false,
        bool opaqueReasoning = false, bool replayImages = false, bool audioUrls = false)
    {
        if (request.CacheControl is not null || request.Container is not null || request.InferenceGeo is not null
            || request.Metadata is not null || request.ServiceTier is not null
            || request.Speed is not null || request.ContextManagement is not null
            || request.Diagnostics is not null || request.Compaction is not null || request.TopK is not null
            || request.AdditionalProperties?.Count > 0)
            throw Unsupported("option");

        var messages = new List<ChatMessage>();
        if (request.System is { } system) messages.Add(new() { Role = "system", Content = Text(system) });
        if (request.Messages is not { Count: > 0 }) throw new ContractException("At least one message is required.");
        foreach (var message in request.Messages)
        {
            if (message.AdditionalProperties?.Count > 0 || message.Role is not ("user" or "assistant")) throw Unsupported("message");
            if (message.Content.Text is { } plain)
            {
                messages.Add(new() { Role = message.Role, Content = plain });
                continue;
            }
            if (message.Content.Blocks is not { Count: > 0 } blocks) throw Unsupported("message content");
            var text = new StringBuilder();
            var calls = new List<ChatCompletionToolCall>();
            var parts = new List<ChatMessageContentPart>();
            var replayMedia = new List<object>();
            ChatMessageAudio? audio = null;
            string? expiredTranscript = null;
            Dictionary<string, JsonElement>? extensions = null;
            void FlushText()
            {
                if (text.Length > 0) parts.Add(new ChatMessageTextPart { Text = text.ToString() });
                text.Clear();
            }
            void Flush()
            {
                if (replayMedia.Count > 0 && extensions?.ContainsKey(GoogleGeminiProvider.InteractionReplayKey) == true)
                    extensions[GoogleGeminiProvider.InteractionReplayMediaKey] = JsonSerializer.SerializeToElement(replayMedia);
                if (replayImages && replayMedia.Count > 0) (extensions ??= new())["images"] = JsonSerializer.SerializeToElement(replayMedia);
                replayMedia.Clear();
                if (audio is null && text.Length == 0 && parts.Count == 0 && expiredTranscript is { Length: > 0 })
                    text.Append(expiredTranscript);
                expiredTranscript = null;
                if (audio is null && text.Length == 0 && calls.Count == 0 && parts.Count == 0
                    && (!replayImages || extensions?.ContainsKey("images") != true)
                    && (!googleInteractions || extensions?.ContainsKey(GoogleGeminiProvider.InteractionReplayKey) != true)
                    && (!opaqueReasoning || extensions?.ContainsKey("reasoning") != true)) return;
                ChatMessageContent content;
                if (parts.Count > 0) { FlushText(); content = new ChatMessageContent(parts); }
                else content = text.Length == 0 ? ChatMessageContent.Null : text.ToString();
                messages.Add(new() { Role = message.Role, Content = content,
                    ToolCalls = calls.Count == 0 ? null : calls.ToArray(), AdditionalProperties = extensions, Audio = audio });
                audio = null;
                text.Clear();
                calls.Clear();
                parts.Clear();
                extensions = null;
            }
            foreach (var block in blocks)
            {
                if (opaqueReasoning && message.Role == "assistant" && block is { Type: "redacted_thinking", Data: { Length: > 0 } opaque })
                {
                    (extensions ??= new())["reasoning"] = JsonSerializer.SerializeToElement(opaque);
                    continue;
                }
                if (replayReasoning && message.Role == "assistant" && block is { Type: "thinking", Thinking: { Length: > 0 } reasoning }
                    && block.AdditionalProperties?.GetValueOrDefault(ReasoningField) is { ValueKind: JsonValueKind.String } field
                    && field.GetString() is "reasoning" or "reasoning_content")
                {
                    (extensions ??= new())[field.GetString()!] = JsonSerializer.SerializeToElement(reasoning);
                    continue;
                }
                if (replayToolMetadata && message.Role == "assistant" && block is { Type: "tool_use", Id: { Length: > 0 } toolId,
                        Name: { Length: > 0 } toolName, Input: { ValueKind: JsonValueKind.Object } toolInput }
                    && block.AdditionalProperties?.GetValueOrDefault(NativeToolItem) is { ValueKind: JsonValueKind.Object } item)
                {
                    var function = MediaHttp.Property(item, "function");
                    calls.Add(new ChatCompletionMessageToolCall { Id = toolId, AdditionalProperties = ToolExtensions(item, "id", "type", "function", "index"),
                        Function = new() { Name = toolName, Arguments = toolInput.GetRawText(), AdditionalProperties = ToolExtensions(function, "name", "arguments") } });
                    continue;
                }
                if (block.CacheControl is not null || block.Citations?.Count > 0 || block.AdditionalProperties?.Count > 0)
                    throw Unsupported("content block");
                if (openAIAudio && message.Role == "assistant" && (block.Type switch
                    {
                        OpenAIAudioBridge.ReplayBlock => block.Data,
                        "mcp_tool_result" when OpenAIAudioBridge.IsReceipt(block.ToolUseId) => block.Content?.Text,
                        _ => null
                    }) is { } payload)
                {
                    if (audio is not null || expiredTranscript is not null) Flush();
                    var (reference, transcript) = OpenAIAudioBridge.ReadReplay(payload);
                    audio = reference;
                    if (reference is null) expiredTranscript = transcript;
                    continue;
                }
                switch (block)
                {
                    case { Type: "mcp_tool_use", ServerName: OpenAIAudioBridge.Provider } when openAIAudio && OpenAIAudioBridge.IsReceipt(block.Id, block.Name):
                        break;
                    case { Type: "text", Text: { } value } when (preserveTextParts || thauraMedia) && message.Role == "user":
                        parts.Add(new ChatMessageTextPart { Text = value }); break;
                    case { Type: "text", Text: { } value }: text.Append(value); break;
                    case { Type: "image", Source: { Type: "url", Url: { } url, AdditionalProperties: null } }
                        when message.Role == "user" && ChatAttachments.IsLink(url):
                        FlushText(); parts.Add(new ChatMessageImagePart { ImageUrl = new() { Url = url } }); break;
                    case { Type: "image", Source: { Type: "base64", MediaType: { } media, Data: { } data, AdditionalProperties: null } }
                        when message.Role == "user" && ChatAttachments.IsImage(media):
                        FlushText(); parts.Add(new ChatMessageImagePart { ImageUrl = new() { Url = $"data:{media};base64,{data}" } }); break;
                    case { Type: "image", Source: { Type: "base64", MediaType: { } media, Data: { } data } }
                        when replayImages && message.Role == "assistant" && ChatAttachments.IsImage(media):
                        replayMedia.Add(new { type = "image_url", image_url = new { url = $"data:{media};base64,{data}" } }); break;
                    case { Source: { Type: "base64", MediaType: { } replayMime, Data: { } replayData, AdditionalProperties: null } }
                        when googleInteractions && message.Role == "assistant" && GoogleMediaKind(block.Type) is { } kind:
                        replayMedia.Add(new { type = kind, mime_type = replayMime, data = replayData });
                        break;
                    case { Type: "document", Context: null, Enabled: null,
                        Source: { Type: "base64", MediaType: { } media, Data: { Length: > 0 } data, AdditionalProperties: null } }
                        when thauraMedia && message.Role == "user":
                        FlushText();
                        if (ChatAttachments.ThauraAudioFormat(media) is { } audioFormat)
                            parts.Add(new ChatMessageInputAudioPart { InputAudio = new() { Data = data, Format = audioFormat } });
                        else if (ChatAttachments.IsAudio(media)) throw ChatAttachments.Unsupported();
                        else parts.Add(new ChatMessageFilePart { File = new() { Filename = block.Title, FileData = $"data:{media};base64,{data}" } });
                        break;
                    case { Type: "document", Source: { Type: "base64", MediaType: { } media, Data: { } data, AdditionalProperties: null } }
                        when !thauraMedia && message.Role == "user" && ChatAttachments.ChatAudioFormat(media) is { } format:
                        FlushText(); parts.Add(new ChatMessageInputAudioPart { InputAudio = new() { Data = data, Format = format } }); break;
                    case { Type: "document" or "image", Source: { Type: "file", FileId: { } fileId, AdditionalProperties: null } }
                        when preserveDocuments && message.Role == "user":
                        FlushText(); parts.Add(new ChatMessageFilePart { File = new() { FileId = fileId } }); break;
                    case { Type: "document", Source: { Type: "base64", Data: { } data, AdditionalProperties: null } source }
                        when preserveDocuments && message.Role == "user":
                        FlushText(); parts.Add(new ChatMessageFilePart { File = new() { Filename = block.Title,
                            FileData = source.MediaType is { } mime ? $"data:{mime};base64,{data}" : data } }); break;
                    case { Type: "video", Source: { Type: "url", Url: { } video, AdditionalProperties: null } }
                        when preserveDocuments && message.Role == "user" && ChatAttachments.IsLink(video):
                        FlushText(); parts.Add(new ChatMessageUnknownContentPart { AdditionalProperties = new()
                        { ["type"] = JsonSerializer.SerializeToElement("video_url"), ["video_url"] = JsonSerializer.SerializeToElement(new { url = video }) } }); break;
                    case { Type: "document", Source: { Type: "url", Url: { } url, MediaType: { } audioMime, AdditionalProperties: null } }
                        when audioUrls && message.Role == "user" && ChatAttachments.IsAudio(audioMime) && ChatAttachments.IsLink(url):
                        FlushText(); parts.Add(new ChatMessageUnknownContentPart { AdditionalProperties = new()
                        { ["type"] = JsonSerializer.SerializeToElement("audio_url"), ["audio_url"] = JsonSerializer.SerializeToElement(new { url }) } }); break;
                    case { Type: "document", Source: { Type: "url", Url: { } url, AdditionalProperties: null } }
                        when preserveDocuments && message.Role == "user" && ChatAttachments.IsLink(url):
                        FlushText(); parts.Add(new ChatMessageFilePart { File = new() { Filename = block.Title, FileData = url } }); break;
                    case { Type: "document", Source: { Type: "base64", MediaType: "application/pdf", Data: { } pdf, AdditionalProperties: null } }
                        when !thauraMedia && message.Role == "user":
                        FlushText(); parts.Add(new ChatMessageFilePart { File = new() { Filename = block.Title ?? "attachment.pdf",
                            FileData = $"data:application/pdf;base64,{pdf}" } }); break;
                    case { Type: "document", Source: { Type: "url", Url: { } url, AdditionalProperties: null } }
                        when documentUrls && message.Role == "user" && ChatAttachments.IsLink(url):
                        FlushText(); parts.Add(new ChatMessageUnknownContentPart { AdditionalProperties = new()
                        { ["type"] = JsonSerializer.SerializeToElement("document_url"), ["document_url"] = JsonSerializer.SerializeToElement(url),
                          ["document_name"] = JsonSerializer.SerializeToElement(block.Title) } }); break;
                    case { Type: "thinking", Thinking: { Length: > 0 } thought } when translatePresentation && message.Role == "assistant":
                        FlushText(); parts.Add(new ChatMessageUnknownContentPart { AdditionalProperties = new()
                          { ["type"] = JsonSerializer.SerializeToElement("thinking"), ["thinking"] = JsonSerializer.SerializeToElement(thought) } }); break;
                    case { Type: "thinking" or "redacted_thinking" } when message.Role == "assistant": break;
                    case { Type: GoogleGeminiProvider.InteractionReplayKey, Data: { Length: > 0 } snapshot }
                        when googleInteractions && message.Role == "assistant":
                        using (var replay = JsonDocument.Parse(snapshot))
                            (extensions ??= new())[GoogleGeminiProvider.InteractionReplayKey] = replay.RootElement.Clone();
                        Flush();
                        break;
                    case { Type: "tool_use", Id: { Length: > 0 } id, Name: { Length: > 0 } name, Caller: null,
                        Input: { ValueKind: JsonValueKind.Object } input } when message.Role == "assistant":
                        calls.Add(new ChatCompletionMessageToolCall { Id = id, Function = new() { Name = name, Arguments = input.GetRawText() } });
                        break;
                    case { Type: "tool_result", ToolUseId: { Length: > 0 } id } when message.Role == "user":
                        Flush();
                        messages.Add(new() { Role = "tool", ToolCallId = id, Content = block.Content is { } result ? Text(result) : "" });
                        break;
                    default: throw Unsupported("content block");
                }
            }
            Flush();
        }
        if (!messages.Any(message => message.Role != "system")) throw new ContractException("At least one message is required.");

        var tools = (request.Tools ?? []).Select(Tool).ToArray();
        var choice = request.ToolChoice;
        if (choice?.AdditionalProperties?.Count > 0) throw Unsupported("tool choice");
        var native = new ChatCompletionOptions { Model = request.Model, Messages = messages, MaxTokens = maxTokens,
            Temperature = request.Temperature, TopP = request.TopP, Stream = request.Stream, Tools = tools,
            Stop = request.StopSequences is { Count: > 0 } stop ? (ChatCompletionStop)stop.ToArray() : null };
        if (ReasoningBridge.FromMessages(request) is { } effort) native.ReasoningEffort = new(effort);
        if (choice is not null)
        {
            if (choice.Type == "tool" && choice.Name is { Length: > 0 } name)
                native.ToolChoiceOption = new ChatCompletionNamedToolChoice { Function = new() { Name = name } };
            else native.ToolChoice = choice.Type switch { "auto" => "auto", "any" => "required", "none" => "none", _ => throw Unsupported("tool choice") };
            if (choice.DisableParallelToolUse.HasValue) native.ParallelToolCalls = !choice.DisableParallelToolUse.Value;
        }
        return native;
    }

    private static string Text(MessagesContent content) => content.Text ?? (content.Blocks is { } blocks
        ? string.Concat(blocks.Select(block => block is { Type: "text", CacheControl: null, Citations: null or { Count: 0 }, AdditionalProperties: null or { Count: 0 } }
            ? block.Text : throw Unsupported("content block"))) : throw Unsupported("message content"));

    internal static ChatCompletionToolDefinition Tool(MessageToolDefinition tool)
    {
        if (tool.Type is not (null or "custom") || string.IsNullOrWhiteSpace(tool.Name) || tool.AdditionalProperties?.Count > 0
            || tool.AllowedCallers?.Any(caller => caller != "direct") == true || tool.CacheControl is not null
            || tool.EagerInputStreaming == true || tool.InputExamples?.Count > 0
            || tool.AllowedDomains is not null || tool.BlockedDomains is not null || tool.MaxUses is not null
            || tool.MaxContentTokens is not null || tool.MaxCharacters is not null || tool.UseCache is not null
            || tool.Citations is not null || tool.UserLocation is not null)
            throw Unsupported("tool definition");
        return new ChatCompletionTool { Function = new() { Name = tool.Name, Description = tool.Description,
            Parameters = tool.InputSchema, Strict = tool.Strict, AdditionalProperties = tool.DeferLoading is { } deferred
                ? new() { ["defer_loading"] = JsonSerializer.SerializeToElement(deferred) } : null } };
    }

    public static MessagesResponse Result(ChatCompletion result, string? metadataProvider = null, bool googleInteractions = false,
        string? openAIAudioFormat = null)
    {
        if (result.AdditionalProperties?.TryGetValue("error", out var error) == true)
            throw new UpstreamStreamException(ProviderErrorText.Message(error));
        if (result.Choices?.FirstOrDefault(choice => choice.Index == 0) is not { } choice
            || choice.Message is not { } message || message.FunctionCall is not null || message.Audio is not null && openAIAudioFormat is null)
            throw new IOException("Invalid Chat Completions result.");
        List<MessageContentBlock> blocks = [];
        var interfaze = metadataProvider == Streaik.Providers.Interfaze.InterfazeProvider.Id;
        List<JsonElement>? tasks = interfaze ? [] : null;
        if (tasks is not null)
        {
            tasks.AddRange(InterfazePrecontext.Tasks(result.AdditionalProperties?.GetValueOrDefault("precontext") ?? default));
            tasks.AddRange(InterfazePrecontext.Tasks(message.AdditionalProperties?.GetValueOrDefault("precontext") ?? default));
            foreach (var task in tasks) blocks.AddRange(InterfazePrecontext.Blocks(task));
        }
        if (metadataProvider == SarashinaProvider.Id && OpaqueReasoning(message.AdditionalProperties) is { } opaque)
            blocks.Add(new() { Type = "redacted_thinking", Data = opaque });
        else if (ReasoningBridge.ChatText(message.AdditionalProperties) is { } thought)
            blocks.Add(new() { Type = "thinking", Thinking = thought, Signature = "" });
        if (message.Content is { Length: > 0 } text)
        {
            if (tasks is null) blocks.Add(new() { Type = "text", Text = text,
                Citations = metadataProvider is "kraftonai" or Streaik.Providers.ParallelAI.ParallelProvider.Id or Streaik.Providers.GreenPT.GreenPTProvider.Id or Streaik.Providers.VeniceProvider.Id or Streaik.Providers.Linkup.LinkupProvider.Id
                    ? message.Annotations?.OfType<ChatCompletionAnnotation>().Select(annotation => new MessageCitation
                    {
                        Type = "web_search_result_location", Url = annotation.UrlCitation.Url, Title = annotation.UrlCitation.Title,
                        StartCharIndex = annotation.UrlCitation.StartIndex, EndCharIndex = annotation.UrlCitation.EndIndex,
                        AdditionalProperties = annotation.AdditionalProperties
                    }).ToList() : null });
            else
            {
                var parser = new InterfazePrecontext.Parser();
                foreach (var piece in parser.Push(text).Concat(parser.Finish()))
                    if (piece.Task is { } task) { tasks.Add(task); blocks.AddRange(InterfazePrecontext.Blocks(task)); }
                    else blocks.Add(new() { Type = "text", Text = piece.Text });
            }
        }
        if (openAIAudioFormat is not null && message.Audio is { Data.Length: > 0 } audio)
            blocks.AddRange(OpenAIAudioBridge.Blocks(openAIAudioFormat, audio.Id, audio.ExpiresAt, audio.Transcript,
                OpenAIAudioBridge.Decode(audio.Data), audio.AdditionalProperties));
        if (googleInteractions || metadataProvider == HopscotchLabsProvider.Id) blocks.AddRange(GoogleImages(message.AdditionalProperties));
        foreach (var tool in message.ToolCalls ?? [])
        {
            if (tool is not ChatCompletionMessageToolCall { Id.Length: > 0, Function.Name.Length: > 0 } function)
                throw new IOException("Invalid Chat Completions tool call.");
            blocks.Add(new() { Type = "tool_use", Id = function.Id, Name = function.Function.Name,
                Input = Arguments(function.Function.Arguments) });
        }
        if (googleInteractions && message.AdditionalProperties?.GetValueOrDefault(GoogleGeminiProvider.InteractionReplayKey)
            is { ValueKind: JsonValueKind.Object } replay)
            blocks.Add(new() { Type = GoogleGeminiProvider.InteractionReplayKey, Data = replay.GetRawText() });
        var metadata = result.MetadataExtensions;
        if (metadataProvider == "evalmatch") metadata = GatewayPricing.Attach(metadata, GatewayPricing.EvalMatchCost(result.AdditionalProperties));
        if (metadataProvider == Streaik.Providers.VLMRun.VLMRunProvider.Id)
            foreach (var file in Streaik.Providers.VLMRun.VLMRunProvider.ChatDownloads(result.AdditionalProperties))
                blocks.AddRange(ProtocolAdapters.AgentToolBlocks(file));
        if (metadataProvider is not null)
        {
            var raw = result.AdditionalProperties is { } fields ? new Dictionary<string, JsonElement>(fields) : new();
            if (metadataProvider is "auriko" or "beastlabai" || PreservesRouterMetadata(metadataProvider))
            {
                var upstream = metadata is null ? new Dictionary<string, JsonElement>() : new(metadata);
                if (result.Metadata is { } strings)
                    foreach (var (name, value) in strings) upstream[name] = JsonSerializer.SerializeToElement(value);
                upstream.Remove("gateway");
                if (upstream.Count > 0) AddRaw(raw, "metadata", upstream);
            }
            AddRaw(raw, "choice_extensions", choice.AdditionalProperties);
            AddRaw(raw, "message_extensions", message.AdditionalProperties);
            AddRaw(raw, "annotations", message.Annotations?.ToArray());
            if (tasks is { Count: > 0 }) AddRaw(raw, "precontext_tasks", tasks);
            metadata = ProviderMetadata(metadataProvider, raw, result.Usage, metadata);
        }
        return new MessagesResponse { Id = result.Id, Model = result.Model, Role = "assistant", Type = "message", Content = blocks,
            StopReason = StopReason(choice.FinishReason, blocks.Any(block => block.Type == "tool_use"), message.Refusal is { Length: > 0 }),
            Usage = Usage(result.Usage, metadataProvider), Metadata = metadata };
    }

    public static async IAsyncEnumerable<MessageStreamPart> Updates(IAsyncEnumerable<ChatCompletionUpdate> source,
        bool preserveNativeFields = false, string? metadataProvider = null, bool translatePresentation = false, bool googleInteractions = false,
        bool replayReasoning = false, bool includeBraveActivity = false, bool includeAinventedActivity = false, bool includeGoogleMedia = false,
        string? openAIAudioFormat = null, string? toolReplayKey = null)
    {
        var tools = new Dictionary<int, ToolState>();
        using var audio = openAIAudioFormat is null ? null : new OpenAIAudioBridge.StreamAudio();
        var next = 0;
        int? textIndex = null;
        int? reasoningIndex = null;
        string? finish = null;
        ChatCompletionUsage? usage = null;
        GatewayPrice? cost = null;
        var started = false;
        var refusal = false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, JsonElement>? nativeFields = preserveNativeFields ? new(StringComparer.Ordinal) : null;
        List<object>? nativeDeltas = preserveNativeFields ? [] : null;
        var anymizeCitationUrls = new HashSet<string>(StringComparer.Ordinal);
        var precontext = metadataProvider == Streaik.Providers.Interfaze.InterfazeProvider.Id ? new InterfazePrecontext.Parser() : null;
        List<JsonElement> tasks = [];
        HashSet<int> closed = [];
        JsonElement? interactionReplay = null;
        await foreach (var part in source)
        {
            if (part.AdditionalProperties?.TryGetValue("error", out var error) == true)
                throw new UpstreamStreamException(ProviderErrorText.Message(error));
            if (includeAinventedActivity && part.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } native
                && native.TryGetProperty("ainvented", out var ainvented) && ainvented.TryGetProperty("raw", out var ainventedFrame))
                yield return new MessageStreamPart { Type = "ping", AdditionalProperties = new() { ["ainvented"] = ainventedFrame } };
            if (metadataProvider == Streaik.Providers.ParallelAI.ParallelProvider.Id
                && part.AdditionalProperties?.GetValueOrDefault(Streaik.Providers.ParallelAI.ParallelProvider.ProgressKey) is { ValueKind: JsonValueKind.Object } progress)
                yield return new MessageStreamPart { Type = "ping", AdditionalProperties = new()
                    { [Streaik.Providers.ParallelAI.ParallelProvider.ProgressKey] = progress } };
            if (metadataProvider == Streaik.Providers.Linkup.LinkupProvider.Id
                && part.AdditionalProperties?.GetValueOrDefault(Streaik.Providers.Linkup.LinkupProvider.ProgressKey) is { ValueKind: JsonValueKind.Object } research)
            {
                yield return new MessageStreamPart { Type = "ping", AdditionalProperties = new() { [Streaik.Providers.Linkup.LinkupProvider.ProgressKey] = research } };
                continue;
            }
            if (nativeFields is not null && part.AdditionalProperties is { } extra)
                foreach (var (name, value) in extra)
                {
                    if (metadataProvider is "auriko" or "beastlabai" && name == "metadata" && value.ValueKind == JsonValueKind.Object
                        && nativeFields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.Object } prior)
                    {
                        var merged = prior.Deserialize<Dictionary<string, JsonElement>>()!;
                        foreach (var field in value.EnumerateObject()) merged[field.Name] = field.Value;
                        nativeFields[name] = JsonSerializer.SerializeToElement(merged);
                    }
                    else nativeFields[name] = value;
                }
            if (googleInteractions && part.AdditionalProperties?.GetValueOrDefault(GoogleGeminiProvider.InteractionReplayKey) is { ValueKind: JsonValueKind.Object } replay)
                interactionReplay = replay;
            if (metadataProvider == "auriko" && part.Usage is { } summary && GatewayPricing.IsAurikoRoutingSummary(part, usage))
            {
                // Auriko's trailing routing summary is not a replacement for its billed usage.
                if (nativeFields is not null) nativeFields["routing_usage"] = JsonSerializer.SerializeToElement(summary, JsonSerializerOptions.Web);
            }
            else usage = part.Usage ?? usage;
            cost = GatewayPricing.Cost(GatewayPricing.ChatMetadata(part.AdditionalProperties)) ?? cost;
            if (metadataProvider == "evalmatch") cost = GatewayPricing.EvalMatchCost(part.AdditionalProperties) ?? cost;
            var choice = part.Choices?.FirstOrDefault(choice => choice.Index == 0);
            var structured = precontext is null ? [] : InterfazePrecontext.Tasks(part.AdditionalProperties?.GetValueOrDefault("precontext") ?? default)
                .Concat(InterfazePrecontext.Tasks(choice?.Delta?.AdditionalProperties?.GetValueOrDefault("precontext") ?? default)).ToArray();
            if (choice is null && structured.Length == 0) continue;
            if (nativeDeltas is not null && choice is not null && (choice.AdditionalProperties?.Count > 0 || choice.Delta?.AdditionalProperties?.Count > 0))
                nativeDeltas.Add(new { choice = choice.AdditionalProperties, delta = choice.Delta?.AdditionalProperties });
            if (!started)
            {
                started = true;
                yield return new MessageStreamPart { Type = "message_start", Message = new MessagesResponse
                    { Id = part.Id ?? $"chatcmpl_{Guid.NewGuid():N}", Model = part.Model, Role = "assistant", Type = "message", Content = [] } };
            }
            foreach (var task in structured)
                foreach (var frame in PrecontextPart(new(Task: task))) yield return frame;
            finish = choice?.FinishReason ?? finish;
            if (metadataProvider == Streaik.Providers.Anymize.AnymizeProvider.Id)
            {
                foreach (var citations in new[] { part.AdditionalProperties?.GetValueOrDefault("citations"), choice?.Delta?.AdditionalProperties?.GetValueOrDefault("citations") })
                {
                    if (citations is not { ValueKind: JsonValueKind.Array } list) continue;
                    foreach (var citation in list.EnumerateArray())
                    {
                        if (citation.ValueKind != JsonValueKind.Object || !citation.TryGetProperty("citation_url", out var url)
                            || url.ValueKind != JsonValueKind.String || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var link)
                            || link.Scheme is not ("https" or "http") || !anymizeCitationUrls.Add(url.GetString()!)) continue;
                        if (!textIndex.HasValue)
                        {
                            textIndex = next++;
                            yield return Start(textIndex.Value, new() { Type = "text", Text = "" });
                        }
                        yield return Delta(textIndex.Value, new() { Type = "citations_delta", Citation = new()
                        {
                            Type = "web_search_result_location", Url = url.GetString(),
                            Title = citation.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : null,
                            AdditionalProperties = new() { [Streaik.Providers.Anymize.AnymizeProvider.Id] = citation }
                        } });
                    }
                }
            }
            if (choice?.Delta is not { } delta) continue;
            if (delta.FunctionCall is not null || delta.Audio is not null && audio is null) throw new IOException("Unsupported Chat Completions delta.");
            if (delta.Audio is { } audioDelta) audio!.Add(audioDelta);
            refusal |= delta.Refusal is { Length: > 0 };
            if (metadataProvider == SarashinaProvider.Id && OpaqueReasoning(delta.AdditionalProperties) is { } opaque)
            {
                var index = next++;
                yield return Start(index, new() { Type = "redacted_thinking", Data = opaque });
                closed.Add(index);
                yield return new() { Type = "content_block_stop", Index = index };
            }
            else if (ReasoningBridge.ChatText(delta.AdditionalProperties) is { } reasoning)
            {
                if (!reasoningIndex.HasValue)
                {
                    reasoningIndex = next++;
                    var block = new MessageContentBlock { Type = "thinking", Thinking = "", Signature = "" };
                    if (replayReasoning)
                    {
                        var field = delta.AdditionalProperties?.GetValueOrDefault("reasoning_content") is { ValueKind: JsonValueKind.String } value
                            && !string.IsNullOrEmpty(value.GetString()) ? "reasoning_content" : "reasoning";
                        block.AdditionalProperties = new() { [ReasoningField] = JsonSerializer.SerializeToElement(field) };
                    }
                    yield return Start(reasoningIndex.Value, block);
                }
                yield return Delta(reasoningIndex.Value, new() { Type = "thinking_delta", Thinking = reasoning });
            }
            if (delta.Content is { Length: > 0 } text)
            {
                foreach (var piece in precontext?.Push(text) ?? [new(Text: text)])
                    foreach (var frame in PrecontextPart(piece)) yield return frame;
            }
            if (googleInteractions || metadataProvider == HopscotchLabsProvider.Id)
                foreach (var image in GoogleImages(delta.AdditionalProperties)) yield return Start(next++, image);
            if (includeGoogleMedia && delta.AdditionalProperties?.GetValueOrDefault(GoogleGeminiProvider.InteractionHostedActivityKey)
                is { ValueKind: JsonValueKind.Object } activity)
                yield return new MessageStreamPart { Type = "ping", AdditionalProperties = new()
                    { [GoogleGeminiProvider.InteractionHostedActivityKey] = activity } };
            if (includeGoogleMedia && delta.AdditionalProperties?.GetValueOrDefault(GoogleGeminiProvider.InteractionMediaKey) is { ValueKind: JsonValueKind.Array } media)
            {
                var legacy = new List<JsonElement>();
                foreach (var file in media.EnumerateArray())
                {
                    if (file.TryGetProperty("type", out var type) && type.GetString() is "audio" or "video" or "document")
                        yield return Start(next++, new() { Type = GoogleMediaBlockPrefix + type.GetString(), Source = new()
                            { Type = "base64", MediaType = file.GetProperty("mediaType").GetString(), Data = file.GetProperty("data").GetString() } });
                    else legacy.Add(file);
                }
                if (legacy.Count > 0)
                    yield return new MessageStreamPart { Type = "ping", AdditionalProperties = new()
                        { [GoogleGeminiProvider.InteractionMediaKey] = JsonSerializer.SerializeToElement(legacy) } };
            }
            // Only the Vercel adapter consumes this in-process frame. Native chat keeps the same data in extension fields.
            if (includeBraveActivity && delta.AdditionalProperties?.GetValueOrDefault(BraveProvider.EventsKey) is { ValueKind: JsonValueKind.Array } brave)
                yield return new MessageStreamPart { Type = "ping", AdditionalProperties = new() { [BraveProvider.EventsKey] = brave } };
            if ((translatePresentation || metadataProvider is "kraftonai" or Streaik.Providers.ParallelAI.ParallelProvider.Id or Streaik.Providers.GreenPT.GreenPTProvider.Id or Streaik.Providers.VeniceProvider.Id or Streaik.Providers.Linkup.LinkupProvider.Id)
                && delta.AdditionalProperties?.GetValueOrDefault("annotations") is { ValueKind: JsonValueKind.Array } annotations)
            {
                foreach (var annotation in annotations.EnumerateArray())
                {
                    if (annotation.ValueKind != JsonValueKind.Object || !annotation.TryGetProperty("url_citation", out var citation)
                        || citation.ValueKind != JsonValueKind.Object) continue;
                    var url = citation.Deserialize<ChatCompletionUrlCitation>(JsonSerializerOptions.Web);
                    if (url is null || !Uri.TryCreate(url.Url, UriKind.Absolute, out var link) || link.Scheme is not ("https" or "http")) continue;
                    if (!textIndex.HasValue)
                    {
                        textIndex = next++;
                        yield return Start(textIndex.Value, new() { Type = "text", Text = "" });
                    }
                    yield return Delta(textIndex.Value, new() { Type = "citations_delta", Citation = new()
                    { Type = "web_search_result_location", Url = url.Url, Title = url.Title, StartCharIndex = url.StartIndex, EndCharIndex = url.EndIndex,
                        AdditionalProperties = annotation.TryGetProperty("brave", out var raw) ? new() { ["brave"] = raw }
                            : annotation.TryGetProperty(Streaik.Providers.ParallelAI.ParallelProvider.Id, out var parallelCitation)
                                ? new() { [Streaik.Providers.ParallelAI.ParallelProvider.Id] = parallelCitation }
                                : annotation.TryGetProperty(Streaik.Providers.VeniceProvider.Id, out var veniceCitation)
                                    ? new() { [Streaik.Providers.VeniceProvider.Id] = veniceCitation } : null } });
                }
            }
            foreach (var fragment in delta.ToolCalls ?? [])
            {
                if (fragment.Type is not (null or "function")) throw new IOException("Unsupported Chat Completions tool call.");
                if (!tools.TryGetValue(fragment.Index, out var tool)) tools.Add(fragment.Index, tool = new());
                tool.Id ??= fragment.Id is { Length: > 0 } id ? id : null;
                tool.Name ??= fragment.Function?.Name is { Length: > 0 } name ? name : null;
                var args = fragment.Function?.Arguments;
                tool.Arguments.Append(args);
                if (toolReplayKey is not null)
                {
                    MergeExtensions(ref tool.Extensions, fragment.AdditionalProperties);
                    MergeExtensions(ref tool.FunctionExtensions, fragment.Function?.AdditionalProperties);
                }
                if (tool.Index is null && tool.Id is { } callId && tool.Name is { } toolName)
                {
                    if (!ids.Add(callId)) throw new IOException("Duplicate Chat Completions tool call ID.");
                    tool.Index = next++;
                    tool.Block = new() { Type = "tool_use", Id = callId, Name = toolName, Input = JsonSerializer.SerializeToElement(new { }) };
                    yield return Start(tool.Index.Value, tool.Block);
                    args = tool.Arguments.ToString();
                }
                if (tool.Index is { } index && args is { Length: > 0 })
                    yield return Delta(index, new() { Type = "input_json_delta", PartialJson = args });
            }
        }

        // Read through [DONE] before finalizing; some providers report usage after the finish reason.
        if (!started || finish is null) throw new IOException("Chat Completions ended without a finish reason.");
        foreach (var tool in tools.Values)
        {
            if (!tool.Index.HasValue) throw new IOException("Incomplete Chat Completions tool call.");
            _ = Arguments(tool.Arguments.ToString());
            if (toolReplayKey is not null && tool.Block is { } block && (tool.Extensions is not null || tool.FunctionExtensions is not null))
            {
                var native = JsonSerializer.SerializeToElement(new ChatCompletionMessageToolCall { Id = tool.Id!, AdditionalProperties = tool.Extensions,
                    Function = new() { Name = tool.Name!, Arguments = tool.Arguments.ToString(), AdditionalProperties = tool.FunctionExtensions } });
                block.AdditionalProperties = new() { [NativeToolItem] = NativeMediaOptions.SafeResult(native, toolReplayKey) };
            }
        }
        if (precontext is not null)
            foreach (var piece in precontext.Finish())
                foreach (var frame in PrecontextPart(piece)) yield return frame;
        for (var index = 0; index < next; index++)
            if (!closed.Contains(index)) yield return new MessageStreamPart { Type = "content_block_stop", Index = index };
        if (audio is not null)
            foreach (var block in audio.Finish(openAIAudioFormat!))
            {
                var index = next++;
                yield return Start(index, block);
                yield return new MessageStreamPart { Type = "content_block_stop", Index = index };
            }
        if (metadataProvider == Streaik.Providers.VLMRun.VLMRunProvider.Id)
            foreach (var file in Streaik.Providers.VLMRun.VLMRunProvider.ChatDownloads(nativeFields))
                foreach (var block in ProtocolAdapters.AgentToolBlocks(file))
                {
                    var index = next++;
                    yield return Start(index, block);
                    yield return new MessageStreamPart { Type = "content_block_stop", Index = index };
                }
        yield return new MessageStreamPart { Type = "message_delta", Delta = new() { StopReason = StopReason(finish, tools.Count != 0, refusal) }, Usage = Usage(usage, metadataProvider) };
        if (nativeFields is not null && nativeDeltas is { Count: > 0 }) AddRaw(nativeFields, "choice_deltas", nativeDeltas);
        if (nativeFields is not null && tasks.Count > 0) AddRaw(nativeFields, "precontext_tasks", tasks);
        var metadata = GatewayPricing.CostMetadata(cost);
        if (metadataProvider is not null && nativeFields is not null)
            metadata = ProviderMetadata(metadataProvider, nativeFields, usage, metadata);
        else if (nativeFields is not null && usage?.AdditionalProperties?.Count > 0)
            AddRaw(nativeFields, "usage_extensions", usage.AdditionalProperties);
        if (interactionReplay is { } snapshot)
            (nativeFields ??= new(StringComparer.Ordinal))[GoogleGeminiProvider.InteractionReplayKey] = snapshot;
        yield return new MessageStreamPart { Type = "message_stop", Metadata = metadata, AdditionalProperties = metadataProvider is null ? nativeFields : null };

        IEnumerable<MessageStreamPart> PrecontextPart(InterfazePrecontext.Piece piece)
        {
            if (piece.Task is { } task)
            {
                tasks.Add(task);
                if (textIndex is { } prior)
                {
                    closed.Add(prior);
                    textIndex = null;
                    yield return new() { Type = "content_block_stop", Index = prior };
                }
                foreach (var block in InterfazePrecontext.Blocks(task))
                {
                    var index = next++;
                    yield return Start(index, block);
                    closed.Add(index);
                    yield return new() { Type = "content_block_stop", Index = index };
                }
                yield break;
            }
            if (!textIndex.HasValue)
            {
                textIndex = next++;
                yield return Start(textIndex.Value, new() { Type = "text", Text = "" });
            }
            yield return Delta(textIndex.Value, new() { Type = "text_delta", Text = piece.Text });
        }
    }

    private static IEnumerable<MessageContentBlock> GoogleImages(Dictionary<string, JsonElement>? fields)
    {
        if (fields?.GetValueOrDefault("images") is not { ValueKind: JsonValueKind.Array } images) yield break;
        foreach (var image in images.EnumerateArray())
        {
            // Both the Google Interactions bridge and Hopscotch Gemini use inline image_url entries.
            var url = image.GetProperty("image_url").GetProperty("url").GetString();
            var split = url?.IndexOf(";base64,", StringComparison.Ordinal) ?? -1;
            if (url is null || split <= 5 || !url.StartsWith("data:", StringComparison.Ordinal))
                throw new IOException("Invalid inline image output.");
            yield return new() { Type = "image", Source = new() { Type = "base64", MediaType = url[5..split], Data = url[(split + 8)..] } };
        }
    }

    internal static string? GoogleMediaKind(string type) => type switch
    {
        "image" => "image",
        GoogleMediaBlockPrefix + "audio" => "audio",
        GoogleMediaBlockPrefix + "video" => "video",
        GoogleMediaBlockPrefix + "document" => "document",
        _ => null
    };

    private static void AddRaw<T>(Dictionary<string, JsonElement> raw, string key, T? value) where T : class
    {
        if (value is not null) raw.TryAdd(key, JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));
    }

    private static Dictionary<string, JsonElement>? ProviderMetadata(string provider, Dictionary<string, JsonElement> raw,
        ChatCompletionUsage? usage, Dictionary<string, JsonElement>? metadata)
    {
        var scoped = new Dictionary<string, JsonElement>();
        if (raw.Remove("providerMetadata", out var supplied) && supplied.ValueKind == JsonValueKind.Object)
        {
            metadata = metadata is null ? new() : new(metadata);
            foreach (var property in supplied.EnumerateObject())
                if (property.Name != "gateway" || provider is not (NeuralwattProvider.Id or WebvinesProvider.Id or ViaProvider.Id or MorseProvider.Id))
                    metadata.TryAdd(property.Name, property.Value);
        }
        if (provider is ZetaProvider.Id or DjeliaProvider.Id or PowerspringProvider.Id or HackrouterProvider.Id or HopscotchLabsProvider.Id
            or NRouterProvider.Id or LowRouterProvider.Id or AuroraProvider.Id or SoniloProvider.Id
            or ViaProvider.Id or MorseProvider.Id
            && GatewayPricing.ChatMetadata(raw) is { } nativeMetadata)
        {
            metadata = metadata is null ? new() : new(metadata);
            foreach (var (name, value) in nativeMetadata) metadata.TryAdd(name, value);
            raw.Remove("metadata");
        }
        if (raw.Remove("metadata", out var upstream) && provider is "auriko" or "beastlabai")
        {
            if (upstream.ValueKind != JsonValueKind.Object) raw["metadata"] = upstream;
            else
            {
                var native = upstream.EnumerateObject().Where(field => field.Name != "gateway").ToDictionary(field => field.Name, field => field.Value);
                if (native.Count > 0) AddRaw(raw, "metadata", native);
            }
        }
        else if (upstream.ValueKind != JsonValueKind.Undefined && (provider is NeuralwattProvider.Id or Streaik.Providers.Fal.FalProvider.Id or Streaik.Providers.Runware.RunwareProvider.Id
            || PreservesRouterMetadata(provider)))
            raw["metadata"] = upstream;
        if (raw.Count == 0 && usage is null) return metadata;
        if (metadata?.GetValueOrDefault(provider) is { ValueKind: JsonValueKind.Object } existing)
            foreach (var property in existing.EnumerateObject()) scoped[property.Name] = property.Value;
        if (raw.Count != 0) AddRaw(scoped, (provider is ZaiProvider.Id or Streaik.Providers.Ainvented.AinventedProvider.Id || PreservesRouterMetadata(provider))
            && scoped.ContainsKey("raw") ? "extensions" : "raw", raw);
        AddRaw(scoped, "usage", usage);
        var result = metadata is null ? new Dictionary<string, JsonElement>() : new(metadata);
        result[provider] = JsonSerializer.SerializeToElement(scoped, JsonSerializerOptions.Web);
        if (provider is SiemaAIProvider.Id or RendergridProvider.Id or Streaik.Providers.Veralens.VeralensProvider.Id or OpenCodeConsoleProvider.Id or OpenCodeGoProvider.Id)
            return GatewayPricing.Attach(result, GatewayPricing.Reported(provider, usage));
        return result;
    }

    private static bool PreservesRouterMetadata(string provider)
        => provider is TrustRouteProvider.Id or EldrimProvider.Id or ModelRushProvider.Id
            or NurionProvider.Id or Db60Provider.Id or NoirdocProvider.Id
            or WaibeeProvider.Id or WayMoreProvider.Id or ShisaAIProvider.Id
            or Streaik.Providers.GateRouter.GateRouterProvider.Id or Streaik.Providers.IonRouter.IonRouterProvider.Id or Streaik.Providers.LuminoAI.LuminoAIProvider.Id;

    private static MessageStreamPart Start(int index, MessageContentBlock block)
        => new() { Type = "content_block_start", Index = index, ContentBlock = block };

    private static MessageStreamPart Delta(int index, MessageStreamDelta delta)
        => new() { Type = "content_block_delta", Index = index, Delta = delta };

    private static JsonElement Arguments(string? value)
    {
        try { return MessagesHistory.ParseArguments(string.IsNullOrEmpty(value) ? "{}" : value); }
        catch (ContractException error) { throw new IOException("Invalid upstream function arguments.", error); }
    }

    private static MessagesUsage? Usage(ChatCompletionUsage? usage, string? provider)
    {
        if (usage is null) return null;
        var cached = usage.PromptTokensDetails?.CachedTokens;
        var written = usage.PromptTokensDetails?.CacheWriteTokens;
        var output = provider == Streaik.Providers.Aditya.AdityaProvider.Id
            ? (int)Math.Min(int.MaxValue, (long)usage.CompletionTokens + (usage.CompletionTokensDetails?.ReasoningTokens ?? 0))
            : usage.CompletionTokens;
        return new MessagesUsage { InputTokens = Math.Max(0, usage.PromptTokens - (cached ?? 0) - (written ?? 0)),
            OutputTokens = output, CacheReadInputTokens = cached, CacheCreationInputTokens = written,
            OutputTokensDetails = usage.CompletionTokensDetails?.ReasoningTokens is { } thinking ? new() { ThinkingTokens = thinking } : null };
    }

    private static string StopReason(string? reason, bool tools, bool refusal) => reason switch
    {
        "length" => "max_tokens", "content_filter" => "refusal", "tool_calls" => "tool_use",
        _ when refusal => "refusal", _ when tools => "tool_use", _ => "end_turn"
    };

    private static ContractException Unsupported(string feature) => new($"This {feature} has no Chat Completions translation.");

    private static Dictionary<string, JsonElement>? ToolExtensions(JsonElement item, params string[] reserved)
        => item.ValueKind == JsonValueKind.Object ? item.EnumerateObject()
            .Where(field => !reserved.Contains(field.Name, StringComparer.OrdinalIgnoreCase) && !ProviderErrorText.IsCredentialHeader(field.Name))
            .ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal) : null;

    private static void MergeExtensions(ref Dictionary<string, JsonElement>? fields, Dictionary<string, JsonElement>? updates)
    {
        if (updates is null) return;
        foreach (var (name, value) in updates) (fields ??= new(StringComparer.Ordinal))[name] = value;
    }

    private sealed class ToolState
    {
        public MessageContentBlock? Block { get; set; }
        public Dictionary<string, JsonElement>? Extensions;
        public Dictionary<string, JsonElement>? FunctionExtensions;
        public string? Id { get; set; }
        public string? Name { get; set; }
        public int? Index { get; set; }
        public StringBuilder Arguments { get; } = new();
    }
}
