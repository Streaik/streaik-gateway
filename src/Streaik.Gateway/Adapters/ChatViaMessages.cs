using System.Text.Json;
using Streaik.Providers.Dowse;
using Streaik.Providers.ClicheFactory;
using Streaik.Providers.Twigg;
using Streaik.Providers.WebCrawlerAPI;
using System.Runtime.CompilerServices;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.Mireye;
using Streaik.Providers.OpusCode;
using Streaik.Providers.SproutsData;
using Streaik.Providers.Upivia;
using Streaik.Responses;
using Streaik.Providers.TinyFish;
using Streaik.Providers.VibeKit;

namespace Streaik.Gateway;

// Use provider-reported output counts for performance even when the Chat client did not request a usage frame.
internal sealed class BridgeChatFinish : ChatCompletionUpdate
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int? OutputTokens { get; init; }
}

internal static partial class ProtocolAdapters
{
    public static async Task ChatViaMessagesAsync(GatewayCall call, ChatCompletionOptions request, IMessagesProvider provider)
    {
        StreaikGateway.ValidateAnthropicMessageInputs(call, request.MaxCompletionTokens ?? request.MaxTokens);
        var proxy = call.ProviderId is CondenseChatProvider.Id or OpusCodeProvider.Id;
        var options = call.ProviderId == OpusCodeProvider.Id ? TakeChatOptions(call, call.ProviderId, request.AdditionalProperties)
            : proxy ? TakeScopedOptions(request.AdditionalProperties, call.ProviderId) : null;
        var native = ToMessages(request);
        if (options is not null) native.AdditionalProperties = options;
        if (request.Stream == true)
        {
            var stream = provider.StreamMessageAsync(native, call.Headers, call.Ct);
            await call.WriteChatStreamAsync(ChatUpdates(call, proxy ? PreserveProxyMessageExtensions(stream, call.Ct, call.ProviderId) : stream,
                request.StreamOptions?.IncludeUsage == true, proxy ? call.ProviderId : null));
        }
        else
        {
            var message = await provider.CreateMessageAsync(native, call.Headers, call.Ct);
            var result = ChatResult(message);
            if (proxy) (result.MetadataExtensions ??= new())[call.ProviderId] = ProxyMessageExtensions(message);
            await call.WriteAsync(result);
        }
    }

    // Native Messages consumers already get extension fields directly. Bridges carry them as scoped metadata instead.
    private static JsonElement ProxyMessageExtensions(MessagesResponse message)
        => JsonSerializer.SerializeToElement(new { extensions = message.AdditionalProperties, metadata = message.Metadata,
            content = message.Content.Select(block => block.AdditionalProperties) }, MessagesJson.Default);

    internal static async IAsyncEnumerable<MessageStreamPart> PreserveProxyMessageExtensions(IAsyncEnumerable<MessageStreamPart> stream,
        [EnumeratorCancellation] CancellationToken ct, string providerId = CondenseChatProvider.Id)
    {
        var extensions = new List<JsonElement>();
        await foreach (var part in stream.WithCancellation(ct))
        {
            if (extensions.Count < 128 && providerId == OpusCodeProvider.Id && part.Message?.Metadata is { Count: > 0 } messageMetadata)
                extensions.Add(JsonSerializer.SerializeToElement(new { part.Type, metadata = messageMetadata }, MessagesJson.Default));
            if (extensions.Count < 128 && (part.AdditionalProperties?.Count > 0 || part.Message?.AdditionalProperties?.Count > 0
                || part.ContentBlock?.AdditionalProperties?.Count > 0 || part.Delta?.AdditionalProperties?.Count > 0))
                extensions.Add(JsonSerializer.SerializeToElement(new { part.Type, part.Index, extensions = part.AdditionalProperties,
                    message = part.Message?.AdditionalProperties, block = part.ContentBlock?.AdditionalProperties, delta = part.Delta?.AdditionalProperties }, MessagesJson.Default));
            if (part.Type == "message_stop" && extensions.Count != 0)
                (part.Metadata ??= new()).TryAdd(providerId, JsonSerializer.SerializeToElement(new { events = extensions }));
            yield return part;
        }
    }

    public static async Task ChatViaResponsesAsync(GatewayCall call, ChatCompletionOptions request, IResponsesProvider provider)
    {
        var metadataProvider = call.Get<INativeChatOptionsProvider>() is not null ? call.ProviderId : null;
        var everruns = metadataProvider == EverrunsProvider.Id;
        var rush = metadataProvider == RushProvider.Id;
        var easyagent = metadataProvider == Streaik.Providers.EasyAgent.EasyAgentProvider.Id;
        var hcompany = metadataProvider == Streaik.Providers.HCompany.HCompanyProvider.Id;
        var m8tes = metadataProvider == M8tesProvider.Id;
        var hostedSession = ProtectedAgentSession(AgentReceiptPrefix(metadataProvider)) is not null;
        var mireye = metadataProvider == MireyeProvider.Id;
        var valyu = metadataProvider == Streaik.Providers.Valyu.ValyuProvider.Id;
        var parallel = metadataProvider == Streaik.Providers.ParallelAI.ParallelProvider.Id;
        var hatz = metadataProvider == HatzAIProvider.Id;
        var dowse = metadataProvider == DowseProvider.Id;
        var twigg = metadataProvider == TwiggProvider.Id;
        var cliche = metadataProvider == ClicheFactoryProvider.Id;
        var webTask = IsWebTaskProvider(metadataProvider);
        var dowseFiles = dowse && DowseProvider.IsDocumentModel(call.NativeModel);
        var vlmFiles = metadataProvider == Streaik.Providers.VLMRun.VLMRunProvider.Id;
        if (mireye && (request.Tools?.Any() == true || request.ToolChoice is not (null or "none" or "auto")))
            throw new ContractException("Mireye Ask does not accept client tools.", 422);
        if (webTask && (request.Tools?.Any() == true || request.ToolChoiceOption is ChatCompletionNamedToolChoice || request.ToolChoice is not (null or "none" or "auto")))
            throw new ContractException("This web provider does not accept client tools.", 422);
        if (metadataProvider == Streaik.Providers.Buildprint.BuildprintProvider.Id && request.Tools?.Any() == true)
            throw new ContractException("Buildprint does not accept client tools.", 422);
        var nativeOptions = metadataProvider == BrowserUseProvider.Id ? TakeBrowserUseOptions(request.AdditionalProperties)
            : metadataProvider is SpawnlabsProvider.Id or SandBaseProvider.Id ? TakeChatOptions(call, metadataProvider, request.AdditionalProperties)
            : PortedAgent(metadataProvider) || metadataProvider is JigsawStackProvider.Id or Streaik.Providers.Vapi.VapiProvider.Id or Streaik.Providers.Synexa.SynexaProvider.Id
                or Streaik.Providers.TigerCity.TigerCityProvider.Id
                ? TakeAgentOptions(request.AdditionalProperties, metadataProvider!)
            : hatz ? TakeHatzChatOptions(call, request)
            : parallel || dowse || cliche || webTask ? TakeChatOptions(call, metadataProvider, request.AdditionalProperties)
            : metadataProvider is not null ? TakeScopedOptions(request.AdditionalProperties, metadataProvider) : null;
        var structuredAgent = metadataProvider is Streaik.Providers.AI21.AI21Provider.Id or Streaik.Providers.CamelAI.CamelAIProvider.Id
            or Streaik.Providers.YouCom.YouComProvider.Id or Streaik.Providers.Yutori.YutoriProvider.Id or "ellipsis"
            or Streaik.Providers.TeamDay.TeamDayProvider.Id or Streaik.Providers.Exa.ExaProvider.Id or MireyeProvider.Id or Streaik.Providers.NaceAI.NaceAIProvider.Id
            or Streaik.Providers.Tavily.TavilyProvider.Id or Streaik.Providers.Tako.TakoProvider.Id or TinyFishProvider.Id || parallel || dowse || twigg || cliche || hcompany || metadataProvider == WebCrawlerAPIProvider.Id;
        var agentFiles = metadataProvider is Agent37Provider.Id or AgentSkyProvider.Id or BrowserUseProvider.Id or Streaik.Providers.CamelAI.CamelAIProvider.Id or Streaik.Providers.BaguetteBot.BaguetteBotProvider.Id or "agentcontainer" or "ellipsis"
            or Streaik.Providers.Jenova.JenovaProvider.Id or Streaik.Providers.Runtype.RuntypeProvider.Id or Streaik.Providers.NaceAI.NaceAIProvider.Id
            || everruns || rush || easyagent || vlmFiles || dowseFiles || twigg || cliche || webTask || hcompany || m8tes || metadataProvider == SciSpaceProvider.Id || metadataProvider == WriterProvider.Id && WriterProvider.IsAgent(call.NativeModel);
        var ampersand = metadataProvider == AmpersandProvider.Id;
        var upivia = metadataProvider == UpiviaProvider.Id;
        var sessionProvider = hostedSession || hcompany || metadataProvider is FoundenProvider.Id or UpiviaProvider.Id or Streaik.Providers.TeamDay.TeamDayProvider.Id or Streaik.Providers.WAYSCloud.WAYSCloudProvider.Id
            or Streaik.Providers.Hyperresearch.HyperresearchProvider.Id or SproutsDataProvider.Id or Streaik.Providers.Nolgia.NolgiaProvider.Id
            or SpawnlabsProvider.Id or SandBaseProvider.Id
            or Streaik.Providers.Runtype.RuntypeProvider.Id or PloriProvider.Id or Streaik.Providers.NaceAI.NaceAIProvider.Id or KiosapiProvider.Id or OmnaraProvider.Id or EverrunsProvider.Id or T0Provider.Id
            ? metadataProvider : null;
        int? receiptBoundary = null;
        if (hostedSession)
        {
            var history = request.Messages.ToList();
            var boundary = history.FindLastIndex(message => message.Role == "assistant" && message.AdditionalProperties?.ContainsKey(sessionProvider!) == true);
            if (boundary >= 0) receiptBoundary = boundary;
        }
        var receipts = sessionProvider is not null ? TakeChatSessionReceipts(request, sessionProvider) : [];
        if (receiptBoundary is { } position)
        {
            // The provider already owns all the messages through its latest receipt. Keep the receipt before the new user turn or form result.
            request.Messages = twigg ? request.Messages.Take(position + 1).Where(message => message.Role is "system" or "developer")
                .Concat(request.Messages.Skip(position + 1)).ToList() : request.Messages.Skip(position + 1).ToList();
            receipts = [receipts[^1]];
        }
        var native = ToResponses(ToMessages(request, structuredAgent, agentFiles,
            metadataProvider is Agent37Provider.Id or BrowserUseProvider.Id or Streaik.Providers.CamelAI.CamelAIProvider.Id or "ellipsis",
            everruns || rush || vlmFiles || metadataProvider is AgentSkyProvider.Id or "agentcontainer" or Streaik.Providers.NaceAI.NaceAIProvider.Id or SciSpaceProvider.Id, ampersand, viaResponses: true,
            preserveTurns: hostedSession || webTask || hcompany || metadataProvider is SproutsDataProvider.Id or Streaik.Providers.Runtype.RuntypeProvider.Id or MireyeProvider.Id,
            textSeparator: mireye || dowse ? "\n" : "", scispace: metadataProvider == SciSpaceProvider.Id, dowseFiles: dowseFiles || twigg || cliche || m8tes, nativeResponseOptions: hatz || twigg || m8tes,
            webUrls: webTask, imageInput: easyagent || rush || twigg || cliche || hcompany || m8tes, rushFiles: rush),
            agent: HostedAgentResponse(metadataProvider),
            receiptPrefix: AgentReceiptPrefix(metadataProvider), agentFiles: agentFiles, groupUserText: mireye || valyu || dowse, vlmFiles: vlmFiles, dowseFiles: dowseFiles,
            webUrls: webTask, documentFiles: cliche || m8tes);
        if (receipts.Count != 0)
            native.Input = new ResponseInput([.. receipts, .. native.Input!.Items!]);
        if ((ampersand || m8tes) && (request.ResponseFormat is not null || request.Verbosity is not null))
        {
            var text = new Dictionary<string, object>();
            if (request.ResponseFormat is not null) text["format"] = request.ResponseFormat;
            if (request.Verbosity is not null) text["verbosity"] = request.Verbosity;
            native.Text = text;
        }
        native.AdditionalProperties = nativeOptions;
        native.MaxOutputTokens = request.MaxCompletionTokens ?? request.MaxTokens;
        if (twigg) native.ToolChoice = HatzAIProvider.ResponseToolChoice(request.ToolChoiceOption);
        if (hatz)
        {
            var text = new Dictionary<string, object>();
            if (request.ResponseFormat is ChatCompletionResponseFormatJsonSchema { JsonSchema: { } format })
                text["format"] = new { type = "json_schema", name = format.Name, schema = format.Schema, strict = format.Strict };
            else if (request.ResponseFormat is { } responseFormat) text["format"] = responseFormat;
            if (request.Verbosity is { } verbosity) text["verbosity"] = verbosity;
            if (text.Count != 0) native.Text = text;
            native.ParallelToolCalls = request.ParallelToolCalls;
            native.ToolChoice = HatzAIProvider.ResponseToolChoice(request.ToolChoiceOption);
        }
        else if (structuredAgent && request.ResponseFormat is ChatCompletionResponseFormatJsonSchema { JsonSchema: { } schema })
            native.Text = new { format = new { type = "json_schema", name = schema.Name, schema = schema.Schema, strict = schema.Strict } };
        else if (parallel && request.ResponseFormat is ChatCompletionResponseFormatText or ChatCompletionResponseFormatJsonObject)
            native.Text = new { format = request.ResponseFormat };
        if (request.Stream == true)
            await call.WriteChatStreamAsync(ChatUpdates(call, MessageUpdates(provider.StreamResponseAsync(native, call.Headers, call.Ct), metadataProvider,
                    showAgentTools: hcompany || metadataProvider is PloriProvider.Id or FoundenProvider.Id or SandBaseProvider.Id or SpawnlabsProvider.Id or M8tesProvider.Id,
                    includeDownloads: vlmFiles || valyu || rush || m8tes || metadataProvider == SciSpaceProvider.Id),
                request.StreamOptions?.IncludeUsage == true, metadataProvider));
        else
        {
            var response = await provider.CreateResponseAsync(native, call.Headers, call.Ct);
            var result = ChatResult(ToMessages(response, agent: HostedAgentResponse(metadataProvider), showAgentTools: metadataProvider == SandBaseProvider.Id, approvalNotice: SessionApprovalNotice(metadataProvider),
                scispace: metadataProvider == SciSpaceProvider.Id));
            if (metadataProvider is not null) result.MetadataExtensions = ResponseBridgeMetadata(response, metadataProvider, includeDownloads: vlmFiles || valyu || rush || m8tes || metadataProvider == SciSpaceProvider.Id);
            if ((mireye || valyu || parallel) && result.Choices?.FirstOrDefault()?.Message is { } answer)
                answer.Annotations = MireyeChatCitations(response);
            if ((dowse || webTask || metadataProvider == VibeKitProvider.Id) && result.Choices?.FirstOrDefault()?.Message is { } report)
                report.Annotations = response.OutputItems.OfType<ResponseInputMessage>().SelectMany(message => message.Content.Parts ?? [])
                    .OfType<OutputTextPart>().SelectMany(part => part.Annotations ?? [])
                    .Select(annotation => SciSpaceOutput.ChatCitation(JsonSerializer.SerializeToElement(annotation))).OfType<ChatCompletionMessageAnnotation>().ToArray();
            if (metadataProvider == SciSpaceProvider.Id && result.Choices?.FirstOrDefault()?.Message is { } research)
                research.Annotations = SciSpaceOutput.Annotations(response).Select(SciSpaceOutput.ChatCitation).OfType<ChatCompletionMessageAnnotation>().ToArray();
            if (sessionProvider is not null && result.Choices?.FirstOrDefault() is { } choice)
            {
                if (upivia && UpiviaAwaitingInput(response)) choice.FinishReason = "tool_calls";
                if (choice.Message is { } message && response.OutputItems.OfType<ResponseMcpCallItem>().LastOrDefault(item =>
                        item.ServerLabel == sessionProvider && item.Output is not null && IsChatSessionReceipt(sessionProvider, item)) is { } receipt)
                    (message.AdditionalProperties ??= [])[sessionProvider] = JsonSerializer.SerializeToElement<ResponseInputItem>(receipt, ResponseJson.Default);
            }
            await call.WriteAsync(result);
        }
    }

    private static Dictionary<string, JsonElement>? TakeHatzChatOptions(GatewayCall call, ChatCompletionOptions request)
    {
        var scoped = TakeChatOptions(call, HatzAIProvider.Id, request.AdditionalProperties);
        // Hatz has always accepted native top-level Chat extensions as well as a scoped options bag.
        var direct = request.AdditionalProperties;
        request.AdditionalProperties = null;
        if (direct is not { Count: > 0 }) return scoped;
        var native = scoped?[HatzAIProvider.Id].EnumerateObject().ToDictionary(field => field.Name, field => field.Value) ?? [];
        var providers = Streaik.Catalog.ProviderCatalog.ReadProviderIndex().Select(row => (string?)row?["id"])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in direct)
            if (!providers.Contains(name) && !ProviderErrorText.IsCredentialHeader(name))
                native[name] = value;
        return new() { [HatzAIProvider.Id] = JsonSerializer.SerializeToElement(native) };
    }

    private static IEnumerable<ChatCompletionMessageAnnotation>? MireyeChatCitations(ResponseResult result)
    {
        var citations = result.OutputItems.OfType<ResponseInputMessage>().SelectMany(message => message.Content.Parts ?? [])
            .OfType<OutputTextPart>().SelectMany(part => (part.Annotations ?? []).Select(annotation =>
            {
                var raw = JsonSerializer.SerializeToElement(annotation);
                return new ChatCompletionAnnotation
                {
                    UrlCitation = new() { Url = MediaHttp.String(raw, "url")!, Title = MediaHttp.String(raw, "title")!, EndIndex = part.Text.Length },
                    AdditionalProperties = raw.TryGetProperty("raw", out var source) ? new() { ["raw"] = source } : null
                };
            })).ToArray();
        return citations.Length == 0 ? null : citations;
    }

    private static List<ResponseInputItem> TakeChatSessionReceipts(ChatCompletionOptions request, string provider)
    {
        List<ResponseInputItem> receipts = [];
        foreach (var message in request.Messages)
        {
            if (message.Role != "assistant" || message.AdditionalProperties?.Remove(provider, out var raw) != true) continue;
            if (raw.ValueKind != JsonValueKind.Object || raw.Deserialize<ResponseInputItem>(ResponseJson.Default) is not ResponseMcpCallItem receipt
                || receipt.ServerLabel != provider || receipt.Status != "completed" || !IsChatSessionReceipt(provider, receipt))
                throw new ContractException($"Invalid {provider} session receipt.");
            // The provider already owns this turn, including the reasoning echoed by Chat Completions.
            message.AdditionalProperties.Remove("reasoning_content");
            receipts.Add(receipt);
        }
        return receipts;
    }

    private static bool IsChatSessionReceipt(string provider, ResponseMcpCallItem item)
        => provider == UpiviaProvider.Id ? item.Name == UpiviaProvider.SessionTool
            && item.Id?.StartsWith(UpiviaProvider.ReceiptPrefix, StringComparison.Ordinal) == true
            : IsPortedSessionReceipt(provider, item.Name, item.Id);

    private static MessagesRequest ToMessages(ChatCompletionOptions request, bool maestro = false, bool agentFiles = false, bool agent37 = false,
        bool agentSky = false, bool ampersand = false, bool viaResponses = false, bool preserveTurns = false, string textSeparator = "", bool scispace = false,
        bool dowseFiles = false, bool nativeResponseOptions = false, bool webUrls = false, bool imageInput = false, bool rushFiles = false)
    {
        if (request.NumberOfChoices is not (null or 1) || request.Functions is not null
            || request.ResponseFormat is not null && !ampersand && !nativeResponseOptions && !(maestro && request.ResponseFormat is ChatCompletionResponseFormatText or ChatCompletionResponseFormatJsonSchema)
            || request.FunctionCall is not null || request.Store == true || request.Logprobs == true || request.AdditionalProperties?.Count > 0
            || request.Modalities?.Any(m => m != "text") == true || request.WebSearchOptions is not null
            || request.Audio is not null || request.Prediction is not null
            || request.FrequencyPenalty is not null || request.PresencePenalty is not null || request.LogitBias is not null
            || request.Seed is not null || request.TopLogprobs is not null || request.PromptCacheOptions is not null
            || request.Moderation is not null || request.Verbosity is not null && !ampersand && !nativeResponseOptions || request.StreamOptions?.IncludeObfuscation == true)
            throw new ContractException("This Chat Completions option has no Messages translation.");
        var history = new MessagesHistory();
        foreach (var message in request.Messages)
        {
            if (message.Audio is not null || message.Refusal is not null || message.FunctionCall is not null
                || message.AdditionalProperties?.Count > 0 || message.Name is not null)
                throw new ContractException("This Chat Completions message has no Messages translation.");
            if (message.Role == "user" && message.Content.Parts is { } parts
                && (agentFiles || viaResponses && parts.Any(part => part is ChatMessageInputAudioPart)))
            {
                var newTurn = webUrls;
                foreach (var part in parts)
                {
                    switch (part)
                    {
                        case ChatMessageTextPart { PromptCacheBreakpoint: null, AdditionalProperties: null } textPart:
                            if (webUrls || rushFiles) history.Add("user", new() { Type = "text", Text = textPart.Text }, newTurn);
                            else history.Text("user", textPart.Text);
                            break;
                        case ChatMessageFilePart { PromptCacheBreakpoint: null, AdditionalProperties: null, File: { FileId: null } link }
                            when (webUrls || rushFiles) && (link.AdditionalProperties?.GetValueOrDefault("file_url") is { ValueKind: JsonValueKind.String } rawUrl
                                ? rawUrl.GetString() : link.FileData) is { } url && ChatAttachments.IsLink(url):
                            history.Add("user", new() { Type = "document", Title = link.Filename, Source = new() { Type = "url", Url = url } }, newTurn);
                            break;
                        case ChatMessageImagePart { PromptCacheBreakpoint: null, AdditionalProperties: null, ImageUrl.Url: { } url }
                            when webUrls && ChatAttachments.IsLink(url):
                            history.Add("user", new() { Type = "image", Source = new() { Type = "url", Url = url } }, newTurn);
                            break;
                        case ChatMessageInputAudioPart { PromptCacheBreakpoint: null, AdditionalProperties: null,
                            InputAudio: { Data: { Length: > 0 } data, Format: { } format, AdditionalProperties: null } }
                            when viaResponses && ChatAttachments.ChatAudioMediaType(format) is { } mime:
                            history.Add("user", new() { Type = "document", Source = new() { Type = "base64", MediaType = mime, Data = data } }, rushFiles && newTurn);
                            break;
                        case ChatMessageImagePart { PromptCacheBreakpoint: null, AdditionalProperties: null, ImageUrl.Url: { } image }
                            when (agent37 || agentSky || imageInput) && image.StartsWith("data:", StringComparison.OrdinalIgnoreCase):
                            history.Add("user", new() { Type = "image", Source = new() { Type = "base64", Data = image } }, rushFiles && newTurn);
                            break;
                        case ChatMessageImagePart { PromptCacheBreakpoint: null, AdditionalProperties: null, ImageUrl.Url: { } image }
                            when (agentSky || imageInput) && ChatAttachments.IsLink(image):
                            history.Add("user", new() { Type = "image", Source = new() { Type = "url", Url = image } }, rushFiles && newTurn);
                            break;
                        case ChatMessageFilePart { PromptCacheBreakpoint: null, AdditionalProperties: null,
                            File: { FileData: null, FileId: { Length: > 0 } id, AdditionalProperties: null } } when agentFiles
                            && (rushFiles || request.Model.StartsWith("agent/", StringComparison.OrdinalIgnoreCase) || request.Model.StartsWith("agents/", StringComparison.OrdinalIgnoreCase)):
                            history.Add("user", new() { Type = "document", Source = new() { Type = "file", FileId = id } }, rushFiles && newTurn);
                            break;
                        case ChatMessageFilePart { PromptCacheBreakpoint: null, AdditionalProperties: null,
                            File: { FileId: null, FileData: { Length: > 0 } data, AdditionalProperties: null } file }
                            when agentFiles && (agent37 || agentSky || dowseFiles || rushFiles || !string.IsNullOrEmpty(file.Filename)):
                            history.Add("user", new() { Type = "document", Title = file.Filename, Source = (scispace || dowseFiles) && ChatAttachments.IsLink(data)
                                ? new() { Type = "url", Url = data } : new() { Type = "base64", Data = data } }, rushFiles && newTurn);
                            break;
                        default: throw new ContractException("This application accepts text and supported file attachments.", 422);
                    }
                    newTurn = false;
                }
                continue;
            }
            var text = message.Content.Text ?? string.Join(textSeparator, (message.Content.Parts ?? []).Select(p =>
                p is ChatMessageTextPart { PromptCacheBreakpoint: null, AdditionalProperties: null } part ? part.Text
                    : throw new ContractException("This Chat Completions adapter supports only text messages.")));
            if (message.Role == "tool") history.Result(message.ToolCallId ?? throw new ContractException("Missing tool_call_id."), text);
            else
            {
                // A new query and a replay of an empty assistant turn with a run receipt have different semantics.
                if (preserveTurns && message.Role is "user" or "assistant")
                    history.Add(message.Role, new MessageContentBlock { Type = "text", Text = text }, newTurn: true);
                else history.Text(message.Role, text);
                foreach (var tool in message.ToolCalls ?? [])
                    if (message.Role == "assistant" && tool is ChatCompletionMessageToolCall function)
                        history.Tool(function.Id, function.Function.Name, MessagesHistory.ParseArguments(function.Function.Arguments));
                    else throw new ContractException("Only assistant function calls can be translated to Messages.");
            }
        }
        var native = history.Build(request.Model, request.MaxCompletionTokens ?? request.MaxTokens, request.Temperature, request.TopP, request.Stream);
        ReasoningBridge.SetMessagesEffort(native, request.ReasoningEffort?.Value);
        native.StopSequences = request.Stop?.Sequences?.ToList() ?? (request.Stop?.Sequence is { } stop ? [stop] : null);
        var tools = (request.Tools ?? []).Select(tool => tool is ChatCompletionTool function
            ? new MessageToolDefinition { Name = function.Function.Name, Description = function.Function.Description,
                InputSchema = function.Function.Parameters, Strict = function.Function.Strict }
            : throw new ContractException("Only function tools can be translated to Messages.")).ToList();
        if ((nativeResponseOptions || request.ToolChoice != "none") && tools.Count != 0) native.Tools = tools;
        if (!nativeResponseOptions && native.Tools is not null)
            native.ToolChoice = request.ToolChoiceOption switch
            {
                ChatCompletionNamedToolChoice named => new MessageToolChoice { Type = "tool", Name = named.Function.Name },
                _ when request.ToolChoice is "auto" or "required" or null => new MessageToolChoice { Type = request.ToolChoice == "required" ? "any" : "auto" },
                _ => throw new ContractException("Unsupported tool_choice.")
            };
        if (native.ToolChoice is not null && request.ParallelToolCalls.HasValue)
            native.ToolChoice.DisableParallelToolUse = !request.ParallelToolCalls.Value;
        return native;
    }

    private static ChatCompletionAnnotation? ChatAnnotation(MessageCitation citation)
    {
        if (citation.AdditionalProperties?.TryGetValue("raw", out var raw) == true && SciSpaceOutput.ChatCitation(raw) is { } link) return link;
        if (citation.Url is not { } url || !ChatAttachments.IsLink(url)) return null;
        return new() { UrlCitation = new() { Url = url, Title = citation.Title ?? url },
            AdditionalProperties = new() { ["raw"] = JsonSerializer.SerializeToElement(citation, MessagesJson.Default) } };
    }

    private static ChatCompletion ChatResult(MessagesResponse result)
    {
        if (result.Content.Any(b => b.Type is not ("text" or "tool_use" or "thinking" or "redacted_thinking")))
            throw new IOException("This Messages result cannot be represented as Chat Completions.");
        var annotations = result.Content.SelectMany(block => block.Citations ?? []).Select(ChatAnnotation).OfType<ChatCompletionAnnotation>().ToArray();
        var text = string.Concat(result.Content.Where(b => b.Type == "text").Select(b => b.Text));
        var reasoning = string.Concat(result.Content.Where(b => b.Type == "thinking").Select(b => b.Thinking));
        var tools = result.Content.Where(b => b.Type == "tool_use").Select(b => new ChatCompletionMessageToolCall
            { Id = b.Id!, Function = new ChatCompletionFunctionCall { Name = b.Name!, Arguments = b.Input?.GetRawText() ?? "{}" } }).ToList();
        return new ChatCompletion { Id = result.Id!, Model = result.Model!, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Usage = ChatUsage(result.Usage),
            MetadataExtensions = GatewayPricing.CostMetadata(GatewayPricing.Cost(result.Metadata)),
            Choices = [new ChatCompletionChoice { FinishReason = ChatStop(result.StopReason),
                Message = new ChatCompletionResponseMessage { Content = text.Length == 0 && tools.Count != 0 ? null : text,
                    Annotations = annotations.Length == 0 ? null : annotations,
                    ToolCalls = tools.Count == 0 ? null : tools, AdditionalProperties = reasoning.Length == 0 ? null : ReasoningBridge.ChatFields(reasoning) } }] };
    }

    private static async IAsyncEnumerable<ChatCompletionUpdate> ChatUpdates(GatewayCall call, IAsyncEnumerable<MessageStreamPart> source, bool includeUsage,
        string? metadataProvider = null)
    {
        var id = "";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var usage = new MessagesUsage();
        var tools = new Dictionary<int, (int Index, bool HasInput)>();
        string? stop = null;
        string? model = null;
        GatewayPrice? cost = null;
        ChatCompletionUpdate Chunk(ChatCompletionDelta delta, string? finish = null) => new()
        { Id = id, Created = created, Choices = [new ChatCompletionStreamChoice { Delta = delta, FinishReason = finish }] };
        ChatCompletionDelta ToolDelta(int index, string arguments, string? call = null, string? name = null) => new()
        { ToolCalls = [new ChatCompletionToolCallChunk { Index = index, Id = call, Type = call is null ? null : "function",
            Function = new ChatCompletionFunctionCallDelta { Name = name, Arguments = arguments } }] };

        await foreach (var part in source)
        {
            var index = part.Index ?? -1;
            switch (part)
            {
                case { Type: "message_start", Message: { } message }:
                    id = message.Id!;
                    model = message.Model;
                    cost = GatewayPricing.Cost(message.Metadata) ?? cost;
                    MessagesHistory.MergeUsage(usage, message.Usage);
                    yield return Chunk(new ChatCompletionDelta { Role = "assistant", Content = "" }); break;
                case { Type: "content_block_start", ContentBlock: { Type: "text" } block }:
                    if (!string.IsNullOrEmpty(block.Text)) yield return Chunk(new ChatCompletionDelta { Content = block.Text });
                    foreach (var initialCitation in block.Citations ?? [])
                        if (ChatAnnotation(initialCitation) is { } initialLink)
                            yield return Chunk(new() { AdditionalProperties = new() { ["annotations"] = JsonSerializer.SerializeToElement(new[] { initialLink }) } });
                    break;
                case { Type: "content_block_start", ContentBlock: { Type: "thinking" or "redacted_thinking" } block }:
                    if (block.Type == "thinking" && block.Thinking is { Length: > 0 } initial)
                        yield return Chunk(new ChatCompletionDelta { AdditionalProperties = ReasoningBridge.ChatFields(initial) });
                    break;
                case { Type: "content_block_delta", Delta: { Type: "thinking_delta", Thinking: { Length: > 0 } thought } }:
                    yield return Chunk(new ChatCompletionDelta { AdditionalProperties = ReasoningBridge.ChatFields(thought) }); break;
                case { Type: "content_block_delta", Delta.Type: "signature_delta" or "thinking_delta" }: break;
                case { Type: "content_block_start", ContentBlock: { Type: "mcp_tool_use", ServerName: PloriProvider.Id, Name: PloriProvider.SessionTool } }
                    when metadataProvider == PloriProvider.Id: break;
                case { Type: "content_block_start", ContentBlock: { Type: "mcp_tool_use", ServerName: var server } }
                    when server == metadataProvider && (ProtectedAgentSession(AgentReceiptPrefix(metadataProvider)) is not null
                        || metadataProvider is FoundenProvider.Id or SpawnlabsProvider.Id or SandBaseProvider.Id): break;
                case { Type: "content_block_start", ContentBlock: { Type: "mcp_tool_result", ToolUseId: { } receiptId, Content.Text: { } receiptBody, IsError: not true } }
                    when metadataProvider == PloriProvider.Id && receiptId.StartsWith(PloriProvider.ReceiptPrefix, StringComparison.Ordinal):
                    var receipt = new ResponseMcpCallItem { Id = receiptId, ServerLabel = PloriProvider.Id, Name = PloriProvider.SessionTool,
                        Arguments = "{}", Status = "completed", Output = JsonSerializer.Deserialize<JsonElement>(receiptBody) };
                    yield return Chunk(new() { AdditionalProperties = new() { [PloriProvider.Id] = JsonSerializer.SerializeToElement<ResponseInputItem>(receipt, ResponseJson.Default) } });
                    break;
                case { Type: "content_block_start", ContentBlock: { Type: "mcp_tool_result", ToolUseId: { } sessionId, Content.Text: { } sessionBody, IsError: not true } }
                    when (ProtectedAgentSession(AgentReceiptPrefix(metadataProvider)) is not null
                        || metadataProvider is FoundenProvider.Id or SpawnlabsProvider.Id or SandBaseProvider.Id)
                        && sessionId.StartsWith(AgentReceiptPrefix(metadataProvider)!, StringComparison.Ordinal):
                     var session = new ResponseMcpCallItem { Id = sessionId, ServerLabel = metadataProvider,
                        Name = metadataProvider switch
                        {
                            SpawnlabsProvider.Id => SpawnlabsProvider.SessionTool, SandBaseProvider.Id => SandBaseProvider.SessionTool,
                            _ => ProtectedAgentSession(AgentReceiptPrefix(metadataProvider))?.Tool ?? FoundenProvider.ReceiptTool
                        },
                         Status = "completed", Arguments = "{}", Output = JsonSerializer.Deserialize<JsonElement>(sessionBody) };
                     yield return Chunk(new() { AdditionalProperties = new() { [metadataProvider!] = JsonSerializer.SerializeToElement<ResponseInputItem>(session, ResponseJson.Default) } });
                     break;
                case { Type: "content_block_start", ContentBlock.Type: "mcp_tool_result" } when metadataProvider == SandBaseProvider.Id:
                    // Chat Completions has no provider-executed tool result. The terminal metadata carries the original event.
                    break;
                case { Type: "content_block_start", ContentBlock: { Type: "tool_use" } block }:
                    var input = block.Input?.GetRawText() ?? "{}";
                    var toolIndex = tools.Count;
                    tools.Add(index, (toolIndex, input != "{}"));
                    yield return Chunk(ToolDelta(toolIndex, input != "{}" ? input : "", block.Id, block.Name)); break;
                case { Type: "content_block_delta", Delta.Text: { } text }:
                    yield return Chunk(new ChatCompletionDelta { Content = text }); break;
                case { Type: "content_block_delta", Delta: { Type: "citations_delta", Citation: { } citation } }:
                    if (ChatAnnotation(citation) is { } link)
                        yield return Chunk(new() { AdditionalProperties = new() { ["annotations"] = JsonSerializer.SerializeToElement(new[] { link }) } });
                    break;
                case { Type: "content_block_delta", Delta.PartialJson: { } arguments } when tools.TryGetValue(index, out var tool):
                    tools[index] = (tool.Index, true);
                    yield return Chunk(ToolDelta(tool.Index, arguments)); break;
                case { Type: "content_block_stop" } when tools.TryGetValue(index, out var empty) && !empty.HasInput:
                    yield return Chunk(ToolDelta(empty.Index, "{}")); break;
                case { Type: "message_delta" }:
                    if (metadataProvider is SciSpaceProvider.Id or DowseProvider.Id or WebCrawlerAPIProvider.Id or TinyFishProvider.Id or VibeKitProvider.Id && part.Metadata?.TryGetValue(metadataProvider, out var progress) == true)
                        yield return Chunk(new() { AdditionalProperties = new() { ["metadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [metadataProvider] = progress }) } });
                    cost = GatewayPricing.Cost(part.Metadata) ?? cost;
                    stop = part.Delta?.StopReason ?? stop;
                    MessagesHistory.MergeUsage(usage, part.Usage); break;
                case { Type: "message_stop" }:
                    var finish = new BridgeChatFinish { Id = id, Model = model!, Created = created, OutputTokens = usage.OutputTokens,
                        Choices = [new ChatCompletionStreamChoice { FinishReason = metadataProvider == UpiviaProvider.Id && stop == "pause_turn"
                            ? "tool_calls" : ChatStop(stop) }] };
                    cost = GatewayPricing.Cost(part.Metadata) ?? cost;
                    if (metadataProvider is not null && part.Metadata?.TryGetValue(metadataProvider, out var raw) == true)
                        finish.AdditionalProperties = new() { ["metadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [metadataProvider] = raw }) };
                    if (!includeUsage) finish.AdditionalProperties = GatewayPricing.AttachChat(finish.AdditionalProperties, cost ?? await GatewayPricing.EstimateAsync(call, model, usage));
                    yield return finish;
                    if (includeUsage) yield return new ChatCompletionUpdate { Id = id, Model = model!, Created = created, Usage = ChatUsage(usage),
                        AdditionalProperties = GatewayPricing.AttachChat(null, cost) };
                    yield break;
                case { Type: "error" }: throw new UpstreamStreamException(part.Error?.Message);
                case { Type: "content_block_start" or "content_block_delta" }:
                    throw new IOException("This Messages event cannot be represented as Chat Completions.");
            }
        }
        throw new IOException("Messages stream ended without message_stop.");
    }

    private static string ChatStop(string? stop) => stop switch
    { "max_tokens" or "model_context_window_exceeded" => "length", "tool_use" => "tool_calls", "refusal" => "content_filter", _ => "stop" };

    private static ChatCompletionUsage ChatUsage(MessagesUsage? usage)
    {
        var input = MessagesHistory.TotalInput(usage) ?? 0;
        var output = usage?.OutputTokens ?? 0;
        return new ChatCompletionUsage { PromptTokens = input, CompletionTokens = output, TotalTokens = input + output,
            PromptTokensDetails = usage?.CacheReadInputTokens is not null || usage?.CacheCreationInputTokens is not null
                ? new() { CachedTokens = usage.CacheReadInputTokens, CacheWriteTokens = usage.CacheCreationInputTokens } : null };
    }
}
