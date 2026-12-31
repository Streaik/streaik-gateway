using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.Hanzo;
using Streaik.Providers.Interfaze;
using Streaik.Providers.Lara;
using Streaik.Providers.LectoAI;
using Streaik.Providers.Lingvanex;
using Streaik.Providers.Linkup;
using Streaik.Providers.LLMStats;
using Streaik.Providers.LuminoAI;
using Streaik.Providers.MeshAPI;
using Streaik.Providers.Munito;
using Streaik.Providers.Nodion;
using Streaik.Providers.Occludra;
using Streaik.Providers.OCRSkill;
using Streaik.Providers.PaxaLabs;
using Streaik.Providers.Perceptron;
using Streaik.Providers.ZyloAPI;
using Streaik.Responses;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class ProtocolAdapters
{
    // Let the upstream model decide whether it accepts image inputs.
    private static bool PreservesChatImageInput(IChatCompletionsProvider provider)
        => provider is IonosProvider or HetznerProvider or LucidQueryProvider or MonicaProvider or Streaik.Providers.Ditfa.DitfaProvider
            or Streaik.Providers.Requesty.RequestyProvider or Streaik.Providers.VLMRun.VLMRunProvider or SUFYProvider
            or ModalProvider or ModelsLabProvider or VeniceProvider or NodionProvider or OccludraProvider or ZetaProvider or Streaik.Providers.Veralens.VeralensProvider
            or Streaik.Providers.GateRouter.GateRouterProvider or Streaik.Providers.IonRouter.IonRouterProvider or AltareProvider or PyroisProvider or LuminoAIProvider
            or Streaik.Providers.Jina.JinaProvider or LLMStatsProvider or HanzoProvider or SarashinaProvider;

    private static bool TranslatesChatResponseFormat(IChatCompletionsProvider provider)
        => provider is NodionProvider or OccludraProvider or OCRSkillProvider or ZetaProvider or OlguProvider or Streaik.Providers.Veralens.VeralensProvider
            or Streaik.Providers.GateRouter.GateRouterProvider or Streaik.Providers.IonRouter.IonRouterProvider or AltareProvider or PyroisProvider
            or LinkupProvider or LuminoAIProvider or Streaik.Providers.Jina.JinaProvider or LLMStatsProvider or HanzoProvider or MeshAPIProvider or SarashinaProvider;

    public static async Task MessagesViaChatAsync(GatewayCall call, MessagesRequest request, IChatCompletionsProvider provider)
    {
        var metadataProvider = call.Get<INativeChatOptionsProvider>() is not null ? call.ProviderId : null;
        var options = TakeChatOptions(call, metadataProvider, request.AdditionalProperties);
        var thauraMedia = provider is Streaik.Providers.Thaura.ThauraProvider;
        if (thauraMedia) ValidateThauraMessagesTranslation(request);
        if (metadataProvider == InterfazeProvider.Id)
            request.Messages.RemoveAll(message => message.Role == "assistant" && message.Content.Blocks is { } blocks
                && blocks.RemoveAll(block => (block.Type == "mcp_tool_use" && block.ServerName == InterfazeProvider.Id && InterfazePrecontext.IsActivity(block.Id))
                    || (block.Type == "mcp_tool_result" && InterfazePrecontext.IsActivity(block.ToolUseId))) > 0 && blocks.Count == 0);
        if (provider is Streaik.Providers.VLMRun.VLMRunProvider)
            request.Messages.RemoveAll(message => message.Role == "assistant" && message.Content.Blocks is { } blocks
                && blocks.RemoveAll(block => block switch
                {
                    { Type: "mcp_tool_use", ServerName: Streaik.Providers.VLMRun.VLMRunProvider.Id, Name: "download_file" } => Streaik.Providers.VLMRun.VLMRunProvider.IsDownload(block.Id),
                    { Type: "mcp_tool_result" } => Streaik.Providers.VLMRun.VLMRunProvider.IsDownload(block.ToolUseId),
                    _ => false
                }) > 0 && blocks.Count == 0);
        ChatCompletionResponseFormat? format = null;
        if (TranslatesChatResponseFormat(provider) && request.OutputConfig is { Format: { } output } config)
        {
            if (output.Type != "json_schema" || output.Schema is not { ValueKind: JsonValueKind.Object } schema || output.AdditionalProperties?.Count > 0)
                throw new ContractException("Messages structured output requires a JSON object schema.", 422);
            format = VercelAdapter.StructuredChatFormat(new { type = "json_schema", name = "output", schema });
            // Let the bridge validate and translate any independent reasoning options.
            config.Format = null;
            if (config.Effort is null && config.AdditionalProperties?.Count is null or 0) request.OutputConfig = null;
        }
        // Messages has a mandatory max_tokens field; Zoom's native summarizer has no token limit option.
        var native = ChatCompletionsBridge.Request(request, provider is Streaik.Providers.Zoom.ZoomProvider ? null : request.MaxTokens,
            preserveDocuments: ChatAttachments.PreserveDocuments(call), thauraMedia: thauraMedia, opaqueReasoning: provider is SarashinaProvider,
            preserveTextParts: provider is LectoAIProvider or PaxaLabsProvider or LingvanexProvider or LaraProvider or LinkupProvider or Streaik.Providers.Zoom.ZoomProvider or Streaik.Providers.KhayaAI.KhayaAIProvider or Streaik.Providers.PlotWeaverProvider);
        if (format is not null) native.ResponseFormat = format;
        native.AdditionalProperties = options;
        if (request.Stream == true)
        {
            if (provider is LahjaProvider or ZetaProvider || provider is Streaik.Providers.Jina.JinaProvider && Streaik.Providers.Jina.JinaProvider.IsOcr(call.NativeModel))
                native.StreamOptions = new() { IncludeUsage = true };
            await call.WriteMessagesStreamAsync(ChatCompletionsBridge.Updates(provider.StreamChatAsync(native, call.Headers, call.Ct), metadataProvider is not null, metadataProvider));
        }
        else await call.WriteAsync(ChatCompletionsBridge.Result(await provider.CompleteChatAsync(native, call.Headers, call.Ct), metadataProvider));
    }

    private static void ValidateThauraMessagesTranslation(MessagesRequest request)
    {
        if (request.OutputConfig is not null || request.Thinking is not null)
            throw new ContractException("These Messages settings cannot be translated with Thaura audio or non-PDF documents. Use Chat Completions.", 422);
    }

    public static async Task ResponsesViaChatAsync(GatewayCall call, ResponseRequest request, IChatCompletionsProvider provider,
        bool googleInteractions = false)
    {
        var metadataProvider = call.Get<INativeChatOptionsProvider>() is not null ? call.ProviderId : null;
        var audioOptions = call.OpenAIAudioChat ? OpenAIAudioBridge.TakeOptions(request.AdditionalProperties) : null;
        var options = TakeChatOptions(call, metadataProvider, request.AdditionalProperties);
        if (metadataProvider == InterfazeProvider.Id && request.Input?.Items is { } history)
            request.Input = new ResponseInput(history.Where(item => item is not ResponseMcpCallItem { ServerLabel: InterfazeProvider.Id } activity
                || !InterfazePrecontext.IsActivity(activity.Id)).ToList());
        if (provider is Streaik.Providers.VLMRun.VLMRunProvider && request.Input?.Items is { } vlmHistory)
            request.Input = new ResponseInput(vlmHistory.Where(item => item is not ResponseMcpCallItem
                { ServerLabel: Streaik.Providers.VLMRun.VLMRunProvider.Id, Name: "download_file" } file
                || !Streaik.Providers.VLMRun.VLMRunProvider.IsDownload(file.Id)).ToList());
        var preserveDocuments = ChatAttachments.PreserveDocuments(call);
        var thauraMedia = provider is Streaik.Providers.Thaura.ThauraProvider;
        var translateTextFormat = provider is Streaik.Providers.ParallelAI.ParallelProvider || TranslatesChatResponseFormat(provider);
        var nativeFormat = translateTextFormat ? ResponsesChatFormat(request.Text) : null;
        var native = ChatCompletionsBridge.Request(ToMessages(request, preserveDocuments: preserveDocuments, googleInteractions: googleInteractions,
                preserveImages: PreservesChatImageInput(provider) && !ChatAttachments.IsJinaReader(call) || provider is PerceptronProvider or GrundenProvider or HelmcodeProvider
                    or Streaik.Providers.TencentHunyuan.TencentHunyuanProvider, openAIAudio: call.OpenAIAudioChat, translatedTextFormat: translateTextFormat,
                 thauraMedia: thauraMedia, opaqueChatReasoning: provider is SarashinaProvider), request.MaxOutputTokens,
            preserveDocuments: preserveDocuments, googleInteractions: googleInteractions, openAIAudio: call.OpenAIAudioChat, thauraMedia: thauraMedia,
            opaqueReasoning: provider is SarashinaProvider,
            preserveTextParts: provider is LectoAIProvider or PaxaLabsProvider or LingvanexProvider or LaraProvider or LinkupProvider or Streaik.Providers.Zoom.ZoomProvider or Streaik.Providers.KhayaAI.KhayaAIProvider or Streaik.Providers.PlotWeaverProvider);
        if (call.ProviderId == "google" && request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } choice && choice.ValueEquals("none"))
            native.ToolChoice = "none";
        if (nativeFormat is not null) native.ResponseFormat = nativeFormat;
        native.AdditionalProperties = options;
        var audioFormat = call.OpenAIAudioChat ? OpenAIAudioBridge.ApplyOutputOptions(native, audioOptions) : null;
        if (request.Stream == true)
        {
            if (provider is LahjaProvider or ZetaProvider || provider is Streaik.Providers.Jina.JinaProvider && Streaik.Providers.Jina.JinaProvider.IsOcr(call.NativeModel))
                native.StreamOptions = new() { IncludeUsage = true };
            await call.WriteResponsesStreamAsync(ResponseUpdates(ChatCompletionsBridge.Updates(provider is LingvanexProvider translator
                ? translator.StreamTranslationAsync(native, call.Headers, batch: true, call.Ct) : provider.StreamChatAsync(native, call.Headers, call.Ct),
                metadataProvider is not null, metadataProvider, googleInteractions: googleInteractions, openAIAudioFormat: audioFormat), metadataProvider,
                nativeMcp: call.OpenAIAudioChat || metadataProvider is InterfazeProvider.Id or Streaik.Providers.VLMRun.VLMRunProvider.Id));
        }
        else
        {
            var completion = provider is LingvanexProvider translator ? await translator.TranslateAsync(native, call.Headers, batch: true, call.Ct)
                : await provider.CompleteChatAsync(native, call.Headers, call.Ct);
            var message = ChatCompletionsBridge.Result(completion, metadataProvider, googleInteractions, audioFormat);
            await WriteMessageAsResponseAsync(call, message, completion.Created, metadataProvider);
        }
    }

    private static ChatCompletionResponseFormat? ResponsesChatFormat(object? text)
    {
        if (text is null) return null;
        var value = JsonSerializer.SerializeToElement(text, ResponseJson.Default);
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(field => field.Name != "format"))
            throw new ContractException("This Chat Completions bridge only translates the Responses text.format setting.");
        return value.TryGetProperty("format", out var format) ? VercelAdapter.StructuredChatFormat(format) : null;
    }

    internal static async Task<GatewayHostedTools.Round> ReadGoogleHostedResponsesAsync(GatewayCall call, ResponseRequest request,
        IChatCompletionsProvider provider)
    {
        var native = ChatCompletionsBridge.Request(ToMessages(request, googleInteractions: true), request.MaxOutputTokens, googleInteractions: true);
        if (request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } choice && choice.ValueEquals("none")) native.ToolChoice = "none";
        if (request.Stream == true)
            return await ReadHostedMessageUpdatesAsync(call, ChatCompletionsBridge.Updates(provider.StreamChatAsync(native, call.Headers, call.Ct),
                googleInteractions: true));

        var completion = await provider.CompleteChatAsync(native, call.Headers, call.Ct);
        var message = ChatCompletionsBridge.Result(completion, googleInteractions: true);
        var result = MessageAsResponse(call, message, completion.Created, metadataProvider: null);
        return new(result, [], NativeAssistantTurn: new NativeAssistantTurn(message.Content));
    }

    internal static async Task<ResponseResult> HostedResponseRoundAsync(GatewayCall call, ResponseRequest request)
    {
        if (call.GetNativeResponses(stream: false) is { } responses)
            return await responses.CreateResponseAsync(request, call.Headers, call.Ct);
        if (!call.PreferChatBridge && call.Get<IMessagesProvider>() is { } messages)
        {
            StreaikGateway.ValidateAnthropicMessageInputs(call, request.MaxOutputTokens);
            var anthropic = call.ProviderId == "anthropic";
            var result = await messages.CreateMessageAsync(ToMessages(request, anthropic: anthropic), call.Headers, call.Ct);
            return anthropic ? MessagesRoundResult(call, result, nativeMcp: false, anthropic: true)
                : MessageAsResponse(call, result, 0, call.ProviderId);
        }
        if (call.GetChatBridge() is not { } chat) throw new ContractException("This provider does not support hosted tools on this route.", 422);
        var metadataProvider = call.Get<INativeChatOptionsProvider>() is not null ? call.ProviderId : null;
        var extensions = request.AdditionalProperties;
        try
        {
            request.AdditionalProperties = extensions is null ? null : new(extensions);
            var audioOptions = call.OpenAIAudioChat ? OpenAIAudioBridge.TakeOptions(request.AdditionalProperties) : null;
            var options = TakeChatOptions(call, metadataProvider, request.AdditionalProperties);
            var google = call.ProviderId == "google" && GoogleModelIds.IsConversationalImage(call.NativeModel);
            var thauraMedia = chat is Streaik.Providers.Thaura.ThauraProvider;
            var native = ChatCompletionsBridge.Request(ToMessages(request, googleInteractions: google,
                preserveImages: PreservesChatImageInput(chat) || chat is GrundenProvider or HelmcodeProvider, openAIAudio: call.OpenAIAudioChat,
                thauraMedia: thauraMedia, opaqueChatReasoning: chat is SarashinaProvider), request.MaxOutputTokens, googleInteractions: google,
                openAIAudio: call.OpenAIAudioChat, thauraMedia: thauraMedia, opaqueReasoning: chat is SarashinaProvider);
            native.AdditionalProperties = options;
            var audioFormat = call.OpenAIAudioChat ? OpenAIAudioBridge.ApplyOutputOptions(native, audioOptions) : null;
            var completion = await chat.CompleteChatAsync(native, call.Headers, call.Ct);
            return MessageAsResponse(call, ChatCompletionsBridge.Result(completion, metadataProvider, google, audioFormat), completion.Created, metadataProvider);
        }
        finally { request.AdditionalProperties = extensions; }
    }

    internal static IAsyncEnumerable<Streaik.Responses.Streaming.ResponseStreamPart> HostedResponseStreamAsync(GatewayCall call, ResponseRequest request)
    {
        if (call.GetNativeResponses(stream: true) is { } responses) return responses.StreamResponseAsync(request, call.Headers, call.Ct);
        if (!call.PreferChatBridge && call.Get<IMessagesProvider>() is { } messages)
        {
            StreaikGateway.ValidateAnthropicMessageInputs(call, request.MaxOutputTokens);
            var anthropic = call.ProviderId == "anthropic";
            return ResponseUpdates(messages.StreamMessageAsync(ToMessages(request, anthropic: anthropic), call.Headers, call.Ct), anthropic: anthropic);
        }
        if (call.GetChatBridge() is not { } chat) throw new ContractException("This provider does not support hosted tools on this route.", 422);
        var metadataProvider = call.Get<INativeChatOptionsProvider>() is not null ? call.ProviderId : null;
        var extensions = request.AdditionalProperties;
        try
        {
            request.AdditionalProperties = extensions is null ? null : new(extensions);
            var audioOptions = call.OpenAIAudioChat ? OpenAIAudioBridge.TakeOptions(request.AdditionalProperties) : null;
            var options = TakeChatOptions(call, metadataProvider, request.AdditionalProperties);
            var google = call.ProviderId == "google" && GoogleModelIds.IsConversationalImage(call.NativeModel);
            var thauraMedia = chat is Streaik.Providers.Thaura.ThauraProvider;
            var native = ChatCompletionsBridge.Request(ToMessages(request, googleInteractions: google,
                preserveImages: PreservesChatImageInput(chat) || chat is GrundenProvider or HelmcodeProvider, openAIAudio: call.OpenAIAudioChat,
                thauraMedia: thauraMedia, opaqueChatReasoning: chat is SarashinaProvider), request.MaxOutputTokens, googleInteractions: google,
                openAIAudio: call.OpenAIAudioChat, thauraMedia: thauraMedia, opaqueReasoning: chat is SarashinaProvider);
            native.AdditionalProperties = options;
            var audioFormat = call.OpenAIAudioChat ? OpenAIAudioBridge.ApplyOutputOptions(native, audioOptions) : null;
            return ResponseUpdates(ChatCompletionsBridge.Updates(chat.StreamChatAsync(native, call.Headers, call.Ct), metadataProvider is not null,
                metadataProvider, googleInteractions: google, openAIAudioFormat: audioFormat), metadataProvider, nativeMcp: call.OpenAIAudioChat);
        }
        finally { request.AdditionalProperties = extensions; }
    }

    internal static async Task WriteTranscriptAsync(GatewayCall call, TranscriptionResponse transcript, bool stream, bool responses)
    {
        var id = $"msg_{Guid.NewGuid():N}";
        var text = new MessageContentBlock { Type = "text", Text = transcript.Text };
        MessagesResponse Message(bool complete) => new() { Id = id, Type = "message", Role = "assistant", Model = call.NativeModel,
            Content = complete ? [text] : [], StopReason = complete ? "end_turn" : null, Metadata = complete ? transcript.ProviderMetadata : null };
        if (stream && responses) await call.WriteResponsesStreamAsync(ResponseUpdates(Parts(), call.ProviderId));
        else if (stream) await call.WriteMessagesStreamAsync(Parts());
        else if (responses) await WriteMessageAsResponseAsync(call, Message(true), 0, call.ProviderId);
        else await call.WriteAsync(Message(true));

        async IAsyncEnumerable<MessageStreamPart> Parts()
        {
            await Task.CompletedTask;
            yield return new() { Type = "message_start", Message = Message(false) };
            yield return new() { Type = "content_block_start", Index = 0, ContentBlock = new() { Type = "text", Text = "" } };
            yield return new() { Type = "content_block_delta", Index = 0, Delta = new() { Type = "text_delta", Text = transcript.Text } };
            yield return new() { Type = "content_block_stop", Index = 0 };
            yield return new() { Type = "message_delta", Delta = new() { StopReason = "end_turn" } };
            yield return new() { Type = "message_stop", Metadata = transcript.ProviderMetadata };
        }
    }

    private static async Task WriteMessageAsResponseAsync(GatewayCall call, MessagesResponse message, long created, string? metadataProvider)
        => await call.WriteAsync(MessageAsResponse(call, message, created, metadataProvider));

    private static ResponseResult MessageAsResponse(GatewayCall call, MessagesResponse message, long created, string? metadataProvider)
    {
        var mcp = call.OpenAIAudioChat || metadataProvider == InterfazeProvider.Id ? McpItems(message.Content).ToDictionary(item => item.Id!) : null;
        var parallel = metadataProvider is Streaik.Providers.ParallelAI.ParallelProvider.Id or VeniceProvider.Id or LinkupProvider.Id;
        var items = message.Content.Select((block, index) => metadataProvider == SarashinaProvider.Id && block is { Type: "redacted_thinking", Data: { } opaque }
            ? OpaqueChatReasoningItem(message.Id!, index, opaque) : mcp is null ? OutputItem(message.Id!, index, block, parallel: parallel) : block.Type switch
        {
            "mcp_tool_use" => mcp.GetValueOrDefault(block.Id!),
            "mcp_tool_result" => null,
            _ => OutputItem(message.Id!, index, block)
        }).OfType<object>().ToList();
        var result = ResponseResultFrom(message.Id!, created > 0 ? created : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            items, message.Usage, message.StopReason);
        result.Model = message.Model ?? call.NativeModel;
        AttachProviderMetadata(result, message.Metadata, metadataProvider);
        GatewayPricing.Attach(result, GatewayPricing.Cost(message.Metadata));
        return result;
    }

    private static Dictionary<string, JsonElement>? TakeChatOptions(GatewayCall call, string? provider, Dictionary<string, JsonElement>? extensions)
    {
        if (provider is Streaik.Providers.TextSynth.TextSynthProvider.Id or Streaik.Providers.Porten.PortenProvider.Id)
            return TakeAgentOptions(extensions, provider);
        if (provider is not null && extensions is not null && (call.Get<INativeChatOptionsProvider>()?.UsesScopedChatOptions == true ||
            provider is TheOldAPIProvider.Id or SyntheticProvider.Id or TokenLabProvider.Id or Streaik.Providers.Jina.JinaProvider.Id
            or PerceptronProvider.Id or PaxaLabsProvider.Id or MunitoProvider.Id or ZyloAPIProvider.Id or "plamo" or InterfazeProvider.Id or OPInferenceProvider.Id
            or ZeaburProvider.Id or ZenlayerProvider.Id or WiseRouterProvider.Id or XpersonaProvider.Id
            or Streaik.Providers.JuiceFactory.JuiceFactoryProvider.Id or Streaik.Providers.HorayAI.HorayAIProvider.Id
            or Streaik.Providers.Fikra.FikraProvider.Id or Streaik.Providers.Keyplex.KeyplexProvider.Id
            or Streaik.Providers.MatterAI.MatterAIProvider.Id or "situra" or "sovereigneg" or "simplismart" or "heabsy" or "picklyone"
            or "miromind" or "redpill" or "impossibl" or Streaik.Providers.LangbasePipe.LangbasePipeProvider.Id
            or Streaik.Providers.GeekAI.GeekAIProvider.Id or Streaik.Providers.MumeAI.MumeAIProvider.Id
             or Streaik.Providers.ReByteModels.ReByteModelsProvider.Id or Streaik.Providers.RewindAI.RewindAIProvider.Id
             or Streaik.Providers.MemoryRouter.MemoryRouterProvider.Id or Streaik.Providers.RaxAI.RaxAIProvider.Id or Streaik.Providers.ModelMax.ModelMaxProvider.Id
             or SUFYProvider.Id or VivgridProvider.Id or TrustedRouterProvider.Id
             or Streaik.Providers.GateRouter.GateRouterProvider.Id or Streaik.Providers.IonRouter.IonRouterProvider.Id or SarashinaProvider.Id))
        {
            var scoped = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var name in new[] { "providerMetadata", "providerOptions" })
            {
                if (!extensions.Remove(name, out var envelope)) continue;
                if (envelope.ValueKind != JsonValueKind.Object) throw new ContractException($"{name} must be an object.");
                if (envelope.TryGetProperty(provider, out var value)) Merge(value);
            }
            if (extensions.Remove(provider, out var explicitOptions)) Merge(explicitOptions);
            return scoped.Count == 0 ? null : new() { [provider] = JsonSerializer.SerializeToElement(scoped) };

            void Merge(JsonElement options)
            {
                if (options.ValueKind != JsonValueKind.Object) throw new ContractException("Provider-specific chat options must be an object.");
                foreach (var field in options.EnumerateObject()) scoped[field.Name] = field.Value;
            }
        }
        if (provider is null || extensions?.Remove(provider, out var native) != true) return null;
        if (native.ValueKind != JsonValueKind.Object) throw new ContractException("Provider-specific chat options must be an object.");
        // Ainvented accepts native workflow selectors in tools, not just function definitions.
        if (provider == Streaik.Providers.Ainvented.AinventedProvider.Id) return new() { [provider] = native };
        var reserved = JsonSerializerOptions.Web.GetTypeInfo(typeof(ChatCompletionOptions)).Properties
            .Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (provider == ZaiProvider.Id) reserved.Remove("reasoning_effort");
        reserved.UnionWith([provider, "background", "previous_response_id", "conversation", "input", "authorization",
            "api-key", "api_key", "apiKey", "x-api-key", "headers"]);
        // The normal adapters still validate every extension outside the selected provider's namespace.
        return native.EnumerateObject().Where(field => !reserved.Contains(field.Name))
            .ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
    }

    private static void AttachProviderMetadata(ResponseResult result, Dictionary<string, JsonElement>? metadata, string? provider)
    {
        if (provider is not null && metadata?.TryGetValue(provider, out var raw) == true)
            (result.Metadata ??= [])[provider] = raw;
    }
}
