using System.Text;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.EUrouter;
using Streaik.Providers.Haimaker;
using Streaik.Providers.PaxaLabs;
using Streaik.Providers.Perceptron;
using Streaik.Tools;
using Streaik.Vercel.Models;
using Streaik.Vercel.Security;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string NativeBlock = "nativeBlock";
    private const string NativeItem = "nativeItem";
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;
    private static readonly HashSet<string> OwnedRequestFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "input", "messages", "instructions", "prompt", "stream", "stream_options", "store", "background",
        "previous_response_id", "conversation", "include", "tools", "tool_choice",
        "authorization", "api_key", "apiKey", "x-api-key", "headers"
    };

    private static async Task<(bool Chat, bool Messages)> ChatDialectAsync(GatewayCall call, ChatRequest request)
    {
        if (call.ProviderId is OyuProvider.Id or BodhanAIProvider.Id or CicoraProvider.Id) return (true, false);
        if (call.Get<IModelListingProvider>() is FluenceProvider fluence) return await fluence.DialectAsync(call.NativeModel, call.Ct);
        if (call.ProviderId == QevronProvider.Id) return (call.QevronMode is not (12 or 16), call.QevronMode == 12);
        if (call.ProviderId == AIANDProvider.Id) return (true, false);
        if (call.CommandCodeRoutes is { } command) return (command.Chat, !command.Chat && !command.Responses);
        if (call.ProviderId == NeuralwattProvider.Id) return (true, false);
        var openCodeApi = call.OpenCodeModel?.ChatApi;
        // API Chat keeps the same inference dialect for ordinary and gateway-hosted turns,
        // independently of which protocols the provider exposes on native ingress routes.
        var cheaperEndpoint = call.Get<IModelListingProvider>() is CheaperInferenceProvider cheaperInference
            ? await cheaperInference.ResolveChatEndpointAsync(call.NativeModel, call.Ct) : null;
        var genZiProtocol = call.Get<IModelListingProvider>() is GenZiAIProvider genZi
            ? await genZi.ChatProtocolAsync(call.NativeModel, call.Ct) : null;
        var useChatCompletions = call.EldrimModel?.Has("chat/completions") == true
            || call.ProviderId is "kraftonai" or "omniakey"
            || call.ProviderId == RendergridProvider.Id || call.ProviderId == LinkeAIProvider.Id && (call.PreferChatBridge || LinkeGemini(call, request))
            || genZiProtocol == "ChatCompletions"
            || call.ProviderId is ButlerComputeProvider.Id or GeluAIProvider.Id or GPUtwProvider.Id
            || call.ProviderId is NurionProvider.Id or Db60Provider.Id or NoirdocProvider.Id
            || call.RouterModel is { Chat: true } or { LegacyOnly: true }
            || call.ProviderId == CheaperInferenceProvider.Id && cheaperEndpoint is null or "/v1/chat/completions"
            || call.OpenAIAudioChat || call.ProviderId is "groq" or "mistral" or "cerebras" or "deepseek" or "together" or "abacusai" or "cometapi" or "aihubmix" or CrazyrouterProvider.Id or OpenferenceProvider.Id
            or "databricks" or "deepinfra" or "apiairforce" or "blackbox" or "electronhub" or "boundless" or "empiriolabsai" or "alibaba" or StepFunProvider.Id or FriendliProvider.Id or ToAPIsProvider.Id or CloudflareProvider.Id or NexosAIProvider.Id
            or Streaik.Providers.MatterAI.MatterAIProvider.Id or LiteRouterProvider.Id or LogitsProvider.Id or "situra" or "sovereigneg" or "simplismart" or VoraComputeProvider.Id
            || ChatAttachments.IsMunitoOcr(call)
            || call.ProviderId is PoeProvider.Id or VercelGatewayProvider.Id or Streaik.Providers.Inferel.InferelProvider.Id or TheRouterAIProvider.Id
            || call.ProviderId is GPTProtoProvider.Id or FastRouterProvider.Id
            or Streaik.Providers.Nodebyt.NodebytProvider.Id or Streaik.Providers.TensorX.TensorXProvider.Id
            || openCodeApi is "chat-completions" or "generate-content"
            || call.ProviderId == InfercomProvider.Id && !InfercomProvider.UsesResponsesForChat(call.NativeModel)
            || call.ProviderId == HaimakerProvider.Id && call.Get<IResponsesProvider>() is HaimakerProvider haimaker
                && !await haimaker.UsesResponsesForChatAsync(call.NativeModel, call.Ct)
            || call.ProviderId == EUrouterProvider.Id && call.Get<IResponsesProvider>() is EUrouterProvider eu
                && !await eu.SupportsResponsesAsync(call.NativeModel, call.Ct);
        return (useChatCompletions, openCodeApi == "messages" || cheaperEndpoint == "/v1/messages" || genZiProtocol == "Anthropic");
    }

    public static async Task RunAsync(GatewayCall call, ChatRequest request, HostedToolDefinition[]? hosted = null, McpToolDefinition[]? providerMcp = null)
    {
        if (call.ProviderId == Streaik.Providers.Anymize.AnymizeProvider.Id && Streaik.Providers.Anymize.AnymizeProvider.IsAgent(call.NativeModel)
            && (hosted is { Length: > 0 } || providerMcp is { Length: > 0 }))
            throw new ContractException("anymize Ready Agents orchestrate their own tools; select the allowed assets instead.", 422);
        var services = call.Context.RequestServices;
        var signer = services.GetService<ToolApprovalSigner>();
        var converted = request.Messages.SelectMany(m => m.Parts).OfType<ToolInvocationPart>().Any(UpstreamMcpReview.IsReview);
        var upstreamReviews = services.GetService<HostedToolsEnabled>() is not null;
        await using var hostedApproval = new HostedMcpChatApproval(call, request, hosted, providerMcp, Option(request, call.ProviderId, "tools"), signer, upstreamReviews);
        var mistralChat = call.ProviderId == "mistral";
        var openCode = call.OpenCodeModel is not null;
        var openCodeApi = call.OpenCodeModel?.ChatApi;
        if (openCode) call.UseOpenCodeChatSession(request.Id);
        var (useChatCompletions, useMessages) = await ChatDialectAsync(call, request);
        var opaqueReasoning = call.ProviderId == SarashinaProvider.Id;
        var preserveNativeChatMetadata = call.ProviderId is CicoraProvider.Id or OyuProvider.Id or BodhanAIProvider.Id or AIANDProvider.Id or QevronProvider.Id or FluenceProvider.Id or LinkeAIProvider.Id or RendergridProvider.Id or GenZiAIProvider.Id or AxForgeProvider.Id or ExperientialLabsProvider.Id or SarashinaProvider.Id
            or LunaRouteProvider.Id or TsubasaProvider.Id
            or "nrpnautilus" or "omniakey"
            or "kraftonai" or STTAIProvider.Id or SiemaAIProvider.Id
            or InferencePortAIProvider.Id or S2SpeechProvider.Id
            or WaibeeProvider.Id or ShisaAIProvider.Id or WayMoreProvider.Id
            or ButlerComputeProvider.Id or GeluAIProvider.Id or GPUtwProvider.Id
            or NurionProvider.Id or Db60Provider.Id or NoirdocProvider.Id
            or TrustRouteProvider.Id or EldrimProvider.Id or ModelRushProvider.Id
            or PowerspringProvider.Id or HackrouterProvider.Id or HopscotchLabsProvider.Id
            or NRouterProvider.Id or LowRouterProvider.Id or AuroraProvider.Id or SoniloProvider.Id
            or WebvinesProvider.Id or ViaProvider.Id or MorseProvider.Id
            or LuxiaProvider.Id or NamuProvider.Id
            or "gebai" or "fotohub" or "mibyan"
            or FabrykaProvider.Id or FaurInferProvider.Id or PyroisProvider.Id or SandBaseProvider.Id
            or Streaik.Providers.MeshAPI.MeshAPIProvider.Id or Streaik.Providers.Hanzo.HanzoProvider.Id
            or Streaik.Providers.Jina.JinaProvider.Id
            or Streaik.Providers.Anymize.AnymizeProvider.Id or Streaik.Providers.Kataleptic.KatalepticProvider.Id or Streaik.Providers.Aditya.AdityaProvider.Id
            or ZetaProvider.Id or CheaperInferenceProvider.Id or UltraSafeProvider.Id or XALENProvider.Id or WAIProvider.Id
            or Streaik.Providers.Nodion.NodionProvider.Id or Streaik.Providers.Occludra.OccludraProvider.Id
            or Streaik.Providers.Poolside.PoolsideProvider.Id or Streaik.Providers.RelaxAI.RelaxAIProvider.Id or Streaik.Providers.ParallelAI.ParallelProvider.Id
            or PoeProvider.Id or OpenCodeConsoleProvider.Id or OpenCodeGoProvider.Id or VercelGatewayProvider.Id or TheRouterAIProvider.Id or VeniceProvider.Id
            or TokenHubProvider.Id or UniAPIProvider.Id or Token360Provider.Id or SUMMAProvider.Id or NexosAIProvider.Id
            or FlexAIProvider.Id or GrundenProvider.Id or HelmcodeProvider.Id
            or Streaik.Providers.GeekAI.GeekAIProvider.Id or Streaik.Providers.MumeAI.MumeAIProvider.Id
             or Streaik.Providers.NeuronAI.NeuronAIProvider.Id or SUFYProvider.Id or VivgridProvider.Id
             or NeuralwattProvider.Id or PixserpProvider.Id or OpenAdapterProvider.Id
             or Streaik.Providers.MIAPI.MIAPIProvider.Id or Streaik.Providers.Sennoric.SennoricProvider.Id
             or Streaik.Providers.KissAPI.KissAPIProvider.Id or ModalProvider.Id or ModelsLabProvider.Id or MusherProvider.Id or PlungeAIProvider.Id
             or Streaik.Providers.HCompany.HCompanyProvider.Id or Streaik.Providers.ShuttleAI.ShuttleAIProvider.Id
             or FredProvider.Id or GPTProtoProvider.Id or FastRouterProvider.Id or "keiinference"
             or Streaik.Providers.GateRouter.GateRouterProvider.Id or Streaik.Providers.IonRouter.IonRouterProvider.Id;
        var preservePortMetadata = call.ProviderId is TegeurinAIProvider.Id or LahjaProvider.Id or "shengsuanyun" or Streaik.Providers.OrqAgentRuntime.OrqAgentRuntimeProvider.Id
            or Streaik.Providers.Nodebyt.NodebytProvider.Id or Streaik.Providers.TensorX.TensorXProvider.Id or Streaik.Providers.OrqRouter.OrqRouterProvider.Id
            or Streaik.Providers.Swarms.SwarmsProvider.Id or Streaik.Providers.Telnyx.TelnyxProvider.Id or Streaik.Providers.TrueFoundry.TrueFoundryProvider.Id
            or Streaik.Providers.Lara.LaraProvider.Id or Streaik.Providers.Linkup.LinkupProvider.Id or Streaik.Providers.LuminoAI.LuminoAIProvider.Id
            or Streaik.Providers.GeneralCompute.GeneralComputeProvider.Id or Streaik.Providers.GreenPT.GreenPTProvider.Id
            or Streaik.Providers.MemoryRouter.MemoryRouterProvider.Id or Streaik.Providers.RaxAI.RaxAIProvider.Id or Streaik.Providers.ModelMax.ModelMaxProvider.Id
            or Streaik.Providers.Inferel.InferelProvider.Id or Streaik.Providers.TokenFlux.TokenFluxProvider.Id or Streaik.Providers.VIABLELab.VIABLELabProvider.Id
            or Streaik.Providers.MonsterGaming.MonsterGamingProvider.Id or Streaik.Providers.Lyceum.LyceumProvider.Id or Streaik.Providers.Melious.MeliousProvider.Id
            or OndeInferenceProvider.Id or OlguProvider.Id
            or Streaik.Providers.Nextbit.NextbitProvider.Id or Streaik.Providers.Lingvanex.LingvanexProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id
            or Streaik.Providers.Thaura.ThauraProvider.Id or Streaik.Providers.VLMRun.VLMRunProvider.Id
            or NeevCloudProvider.Id or SoynadeProvider.Id
            or Streaik.Providers.TencentHunyuan.TencentHunyuanProvider.Id or Streaik.Providers.Zoom.ZoomProvider.Id or "khayaai" or Streaik.Providers.PlotWeaverProvider.Id
            or Streaik.Providers.ScalixWorld.ScalixWorldProvider.Id or Streaik.Providers.Radient.RadientProvider.Id or Streaik.Providers.SimpleLLM.SimpleLLMProvider.Id;
        var replayChatReasoning = preserveNativeChatMetadata || call.ProviderId is "deepseek" or "together" or "alibaba" or LogitsProvider.Id
            or Streaik.Providers.ZeroG.ZeroGProvider.Id or VoraComputeProvider.Id or Streaik.Providers.Nextbit.NextbitProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id;
        var preserveRouterMetadata = call.ProviderId is Streaik.Providers.Fal.FalProvider.Id or Streaik.Providers.Runware.RunwareProvider.Id or "ditfa" or "speko" or DeProcessProvider.Id;
        var nativeResponses = !useChatCompletions && !useMessages
            && (!call.PreferChatBridge || providerMcp is { Length: > 0 }) && call.Get<IResponsesProvider>() is not null;
        var openAIHistory = nativeResponses && call.ProviderId == "openai";
        var multiAgent = openAIHistory && OpenAIMultiAgent(call, request);
        var clientWait = HasClientWait(call, request);
        if (clientWait && (multiAgent || hosted is { Length: > 0 } || providerMcp is { Length: > 0 }
            || !(openAIHistory || call.ProviderId == "anthropic" && !useChatCompletions && !call.PreferChatBridge && call.Get<IMessagesProvider>() is not null)))
            throw new ContractException("Client async API Chat requires native OpenAI Responses or Anthropic Messages without a gateway-hosted tool batch.", 422);
        foreach (var message in request.Messages)
            message.Parts.RemoveAll(part => part is DataUIPart || !openAIHistory && part is ToolInvocationPart tool && IsOpenAIHostedTool(tool));
        var messagesMcp = !nativeResponses && providerMcp is { Length: > 0 } && call.ProviderId == "anthropic" && call.Get<IMessagesProvider>() is not null;
        var google = GoogleMcp.Provider(call);
        JsonElement? googleOptions = null;
        if (google is not null && request.ProviderMetadata?.TryGetValue(call.ProviderId, out var supplied) == true)
        {
            if (supplied.ValueKind != JsonValueKind.Object) throw new ContractException("Provider-specific chat options must be an object.");
            googleOptions = supplied;
        }
        var googleSearch = GoogleGeminiProvider.InteractionSearch(googleOptions);
        var googleClientSearch = googleSearch is { Execution: "client" };
        if (googleClientSearch && GatewayHostedTools.IsReserved(googleSearch!.Name))
            throw new ContractException("Client function names cannot use the Streaik hosted function prefix.");
        var googleBridge = google?.InteractionChat(googleOptions, GoogleMcp.Tools(providerMcp), replayMedia: true);
        if (providerMcp is { Length: > 0 } && !nativeResponses && !messagesMcp && googleBridge is null)
            throw new ContractException("The selected provider route cannot forward provider-executed MCP.", 422);
        if (converted && ((!nativeResponses && hosted is not { Length: > 0 }) || !upstreamReviews))
            throw new ContractException("This route cannot continue the MCP result review.", 422);
        var reviews = request.Messages.SelectMany(m => m.Parts).OfType<ToolInvocationPart>()
            .Where(tool => tool.Approval is not null || tool.State is "approval-requested" or "approval-responded").ToList();
        if (reviews.Any(tool => tool.ProviderExecuted == true && !UpstreamMcpReview.IsReview(tool) && !ProviderMcpApproval.IsApproval(tool)
            && !HostedMcpChatApproval.IsApproval(tool)))
            throw new ContractException("API Chat does not accept this type of tool approval.");
        if (request.Messages.SelectMany(m => m.Parts).OfType<ToolInvocationPart>().Any(HostedMcpChatApproval.IsContinuation)
            && !nativeResponses && hosted is not { Length: > 0 })
            throw new ContractException("This route cannot continue the hosted MCP execution approval.", 422);
        if (!nativeResponses && reviews.Any(ProviderMcpApproval.IsApproval))
            throw new ContractException("This route cannot continue provider MCP execution approval.", 422);
        // A registered, user-bound signer can be unavailable for requests without a subject.
        // That is distinct from a host intentionally running with signing disabled.
        var signingUnavailable = signer is null
            && services.GetService<IServiceProviderIsService>()?.IsService(typeof(ToolApprovalSigner)) == true;
        if (signingUnavailable && (request.Tools?.Count > 0 || reviews.Count != 0 || googleClientSearch || !useChatCompletions && HasNativeClientTools(call, request)
            || ResourceReadDefinition.ExecutableTools(hosted ?? []).Any(tool => tool is McpToolDefinition { RequireApproval: not McpApprovalPolicy.Never }
                or ApprovableHostedToolDefinition { RequireApproval: not McpApprovalPolicy.Never })))
            throw new ContractException("Tool approval signing is unavailable for this request.");
        try { signer?.ValidateIncoming(request.Messages.Select(message => new UIMessage { Id = message.Id, Role = message.Role,
            Parts = message.Parts.Where(part => part is not ToolInvocationPart tool || !HostedMcpChatApproval.IsContinuation(tool)).ToList() })); }
        catch (ToolApprovalSignatureException error) { throw new ContractException(error.Message); }

        // Google media cards are consumed only alongside a matching replay snapshot; the
        // Messages translator keeps other marked activity display-only.
        foreach (var message in request.Messages.Where(message => message.Role == Role.assistant))
            message.Parts.RemoveAll(part => part is ToolInvocationPart { ProviderExecuted: true, Approval: null } tool
                && tool.ToolMetadata?.GetValueOrDefault(HostedToolActivity.UiMetadataKey).ValueKind == JsonValueKind.True
                && (googleBridge is null || !IsGoogleReplayMediaCard(tool)) && (!openAIHistory || !HasHostedMcpReceipt(tool, call.Model)));

        Dictionary<string, HostedMcpChatApproval.Result> hostedReplay;
        try { hostedReplay = await hostedApproval.ResolveAsync(); }
        catch (ToolApprovalSignatureException error) { throw new ContractException(error.Message); }

        var nativeApprovals = call.ProviderId is OmnaraProvider.Id or DustRegistration.Id or Streaik.Providers.DevicAI.DevicAIProvider.Id or AmpProvider.Id or EverrunsProvider.Id or LatentStackProvider.Id or PlungeAIProvider.Id or NaiveProvider.Id or MobilerunProvider.Id or SimularProvider.Id or M8tesProvider.Id
            || call.ProviderId == AudomeProvider.Id && call.NativeModel == AudomeProvider.Agent;
        Func<Streaik.Responses.ResponseMcpApprovalRequestItem, Task<IReadOnlyList<UIMessagePart>>>? ConvertReview(
            Streaik.Responses.ResponseRequest native) => nativeResponses && !signingUnavailable && (upstreamReviews || providerMcp is { Length: > 0 } || nativeApprovals)
            ? item => Task.FromResult(nativeApprovals
                ? ProviderMcpApproval.Create(call, request, providerMcp, item) ?? throw new ContractException("Invalid provider approval request.", 502)
                : hostedApproval.Issue(item))
            : null;

        IAsyncEnumerable<UIMessagePart> WithApprovals(IAsyncEnumerable<UIMessagePart> parts)
        {
            parts = RequestClientToolApprovals(parts, signingUnavailable, call.Ct);
            return signer is null ? parts : signer.SignOutgoing(parts, call.Ct);
        }

        async Task<bool> WriteApprovedActivity(Func<UIMessagePart, Task> write)
        {
            if (hostedApproval.CompletedParts.Count == 0) return false;
            await write(new StartStepUIPart());
            foreach (var part in hostedApproval.CompletedParts) await write(part);
            return true;
        }

        Streaik.Responses.ResponseRequest HostedChatRound() => new() { Stream = true, ToolChoice = request.ToolChoice switch
        {
            null => null,
            "auto" or "required" or "none" => JsonSerializer.SerializeToElement(request.ToolChoice),
            var named => JsonSerializer.SerializeToElement(new { type = "function", name = named })
        } };

        var clientHistoryNames = request.Messages.Where(message => message.Role == Role.assistant).SelectMany(message => message.Parts)
            .OfType<ToolInvocationPart>().Where(tool => tool.ProviderExecuted != true && !HostedMcpChatApproval.IsContinuation(tool)).Select(ToolName);
        IAsyncEnumerable<UIMessagePart> stream;
        if (hosted is { Length: > 0 } && (useChatCompletions || googleBridge is not null))
        {
            var provider = googleBridge ?? call.GetChatBridge() ?? throw new ContractException("This provider does not support hosted tools on this route.", 422);
            var googleInteractions = googleBridge is not null || RendergridGoogle(call, request) || LinkeGemini(call, request);
            var nativeOptions = call.Get<INativeChatOptionsProvider>() is not null;
            if (!nativeOptions && !googleInteractions && request.ProviderMetadata?.ContainsKey(call.ProviderId) == true)
                throw new ContractException("Provider-specific Vercel options require a native adapter.");
            var initial = MessagesRequestFrom(call, request, viaChat: true, hosted: hosted, hostedReplay: hostedReplay);
            if (initial.Tools?.Any(tool => GatewayHostedTools.IsReserved(tool.Name)) == true)
                throw new ContractException("Client function names cannot use the Streaik hosted function prefix.");
            var choice = request.ToolChoice switch
            {
                null => null, "auto" or "none" => new MessageToolChoice { Type = request.ToolChoice },
                "required" => new MessageToolChoice { Type = "any" }, var name => new MessageToolChoice { Type = "tool", Name = name }
            };
            await call.WriteVercelStreamAsync(async write =>
            {
                var started = await WriteApprovedActivity(write);
                IReadOnlyList<MessageStreamPart> events = [];
                async Task Observe(HostedToolActivity activity)
                {
                    if (!started) { await write(new StartStepUIPart()); started = true; }
                    await write(HostedActivityPart(activity));
                }
                // Reuse the Chat Completions dialect for both input and output. Only tool calls
                // are projected to Responses for dispatch; reasoning stays in the assistant turn.
                var handled = await GatewayHostedTools.RunAsync(call, HostedChatRound(), hosted, hostedApproval, Observe, readRound: async next =>
                {
                    var round = ProtocolAdapters.PrepareHostedCompletionsRound(initial, next, choice);
                    if (googleInteractions && choice?.Type == "none")
                    {
                        round.Tools = initial.Tools;
                        round.ToolChoice = choice;
                    }
                    var native = ChatCompletionsBridge.Request(round, request.MaxOutputTokens, translatePresentation: mistralChat,
                        documentUrls: mistralChat, googleInteractions: googleInteractions, replayReasoning: replayChatReasoning, opaqueReasoning: opaqueReasoning,
                        replayImages: call.ProviderId == HopscotchLabsProvider.Id,
                        preserveDocuments: ChatAttachments.PreserveDocuments(call), openAIAudio: call.OpenAIAudioChat,
                        thauraMedia: provider is Streaik.Providers.Thaura.ThauraProvider);
                    if (request.Reasoning is { } effort) native.ReasoningEffort = new(effort);
                    if (call.RouterModel is { LegacyOnly: false } || call.ProviderId is AIANDProvider.Id or QevronProvider.Id or NoirdocProvider.Id or Db60Provider.Id or RendergridProvider.Id or LahjaProvider.Id or ZetaProvider.Id or VoraComputeProvider.Id or CheaperInferenceProvider.Id or FaurInferProvider.Id or ButlerComputeProvider.Id)
                        native.StreamOptions = new() { IncludeUsage = true };
                    if (nativeOptions) native.AdditionalProperties = ApplyNativeOptions(call, request, native, Web, hostedChat: true);
                    if (StructuredChatFormat(request.ResponseFormat) is { } format) native.ResponseFormat = format;
                    var audioFormat = call.OpenAIAudioChat ? OpenAIAudioBridge.OutputFormat(native) : null;
                    return await ProtocolAdapters.ReadHostedMessageUpdatesAsync(call,
                        ChatCompletionsBridge.Updates(provider.StreamChatAsync(native, call.Headers, call.Ct), preserveNativeFields: nativeOptions,
                            metadataProvider: preserveNativeChatMetadata || preserveRouterMetadata || preservePortMetadata || call.ProviderId is DjeliaProvider.Id or "auriko" or "beastlabai" or "llm7" or WriterProvider.Id or SarvamProvider.Id or NLPCloudProvider.Id or Streaik.Providers.GMICloud.GMICloudProvider.Id
                                or Streaik.Providers.Fikra.FikraProvider.Id or Streaik.Providers.Keyplex.KeyplexProvider.Id or "situra" or "sovereigneg" or "simplismart"
                                or Streaik.Providers.Tinfoil.TinfoilProvider.Id or Streaik.Providers.WaveSpeed.WaveSpeedProvider.Id or Streaik.Providers.ZeroG.ZeroGProvider.Id or VoraComputeProvider.Id ? call.ProviderId : null,
                            translatePresentation: mistralChat, googleInteractions: googleInteractions, replayReasoning: replayChatReasoning,
                            includeGoogleMedia: googleInteractions, openAIAudioFormat: audioFormat),
                        captureChat: parts => events = parts);
                }, clientFunctionNames: (initial.Tools ?? []).Select(tool => tool.Name).Append(googleClientSearch ? googleSearch!.Name : null),
                    clientHistoryNames: clientHistoryNames);
                return WithApprovals(HostedMessageParts(call, handled.FormPause ? [] : events, [], handled.Approval, started, hostedNames: handled.HostedNames));
            });
            return;
        }
        else if (hosted is { Length: > 0 } && call.ProviderId == "anthropic" && !call.PreferChatBridge
            && !nativeResponses && call.Get<IMessagesProvider>() is { } anthropic)
        {
            AnthropicStep? replayStep = null;
            var native = MessagesRequestFrom(call, request, hosted: hosted, hostedReplay: hostedReplay,
                captureProgramStep: step => replayStep = step, managedConnector: messagesMcp);
            if (StructuredFormat(request.ResponseFormat) is { } format) ApplyStructuredMessages(native, format, request.Reasoning);
            var headers = MessagesHeaders(call, request);
            if (MessagesMcp.WireTools(native).Any(tool => tool.ValueKind == JsonValueKind.Object
                && tool.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && GatewayHostedTools.IsReserved(name.GetString())))
                throw new ContractException("Client function names cannot use the Streaik hosted function prefix.");
            if (messagesMcp) headers = MessagesMcp.Add(providerMcp!, native, headers);
            if (request.ToolChoice is { } choice)
                native.ToolChoice ??= new() { Type = choice switch { "auto" or "none" => choice, "required" => "any", _ => "tool" },
                    Name = choice is "auto" or "required" or "none" ? null : choice };
            var tools = MessagesMcp.WireTools(native).ToArray();
            var history = native.Messages;
            var system = native.System;
            var originalContainer = native.Container;
            var programmatic = tools.Any(Streaik.Providers.Anthropic.AnthropicProvider.IsProgrammaticCodeTool);
            var round = HostedChatRound();
            await call.WriteVercelStreamAsync(async write =>
            {
                var started = false;
                IReadOnlyList<MessageStreamPart> events = [];
                List<IReadOnlyList<MessageStreamPart>> earlierMcp = [];
                var artifacts = new GatewayMessagesArtifacts.Turn(call);
                async Task Observe(HostedToolActivity activity)
                {
                    if (!started) { await write(new StartStepUIPart()); started = true; }
                    await write(HostedActivityPart(activity));
                }
                // This earlier approval receipt is replayed separately from the native
                // snapshot of the provider rounds that follow it.
                await WriteApprovedActivity(write);
                var handled = await GatewayHostedTools.RunAsync(call, round, hosted, hostedApproval, Observe, readRound: async next =>
                {
                    if (McpActivityEvents(events) is { Length: > 0 } activity) earlierMcp.Add(activity);
                    ProtocolAdapters.PrepareHostedChatRound(native, history, system, tools, next, originalContainer);
                    if (next.Input?.Items is not { Count: > 0 }) ResumeAnthropicStep(native, replayStep);
                    return await ProtocolAdapters.ReadHostedMessagesRoundAsync(call, anthropic, native, AnthropicToolSearch.Headers(headers, next.Tools), messagesMcp,
                        captureChat: parts =>
                        {
                            events = parts;
                            foreach (var part in parts) artifacts.Observe(part);
                        });
                }, clientFunctionNames: tools.Select(ProtocolAdapters.WireName), clientHistoryNames: clientHistoryNames,
                    anthropicProgrammatic: programmatic, anthropicHistory: history, anthropicContainer: originalContainer, anthropicClientTools: tools);
                // The paused assistant turn is already in the protected ticket. Replaying its
                // presentation as ordinary text would duplicate it or change the resume prefix.
                var visible = handled.FormPause ? [] : handled.AsyncApprovalPause ? events.Where(part => part.Type is "message_start" or "message_delta" or "message_stop").ToArray() : events;
                return WithApprovals(HostedMessageParts(call, visible, earlierMcp, handled.Approval, started, artifacts, handled.HostedNames,
                    suppressProgramReplay: handled.HostedProgramRan, handoff: handled.Handoff, resumable: native.Resumption?.Type == "enabled"));
            });
            return;
        }
        else if (hosted is { Length: > 0 })
        {
            var native = await ResponseRequestFromAsync(call, request, hosted, providerMcp, hostedReplay);
            if (native.AdditionalProperties?.ContainsKey(GatewayContainerArtifacts.ReplayKey) == true)
                throw new ContractException("Hosted tools cannot be combined with container artifact continuation.", 422);
            await call.StageVideoUploadsAsync(native);
            await call.WriteVercelStreamAsync(async write =>
            {
                var started = false;
                async Task Observe(HostedToolActivity activity)
                {
                    if (!started) { await write(new StartStepUIPart()); started = true; }
                    await write(HostedActivityPart(activity));
                }
                started = await WriteApprovedActivity(write);
                var automaticCompaction = OpenAICompaction.IsAutomatic(native);
                var artifacts = new GatewayContainerArtifacts.Turn(call);
                var handled = await GatewayHostedTools.RunAsync(call, native, hosted, hostedApproval, Observe,
                    clientHistoryNames: clientHistoryNames, reportMcpResult: result => write(HostedMcpResultPart(call, result)), artifacts: artifacts);
                return WithApprovals(ResponseParts(call, GatewayHostedTools.Events(handled.Events, call.Ct), artifacts,
                    native.Include?.Contains(EncryptedReasoningInclude, StringComparer.Ordinal) == true, ConvertReview(native), handled.Approval, started, multiAgent,
                    automaticCompaction: automaticCompaction, persistent: IsPersistentResponse(native),
                    hostedClientSearch: GatewayHostedTools.UsesHostedClientSearch(call, native.Tools, hosted)));
            });
            return;
        }
        else if (nativeResponses && call.Get<IResponsesProvider>() is { } responses)
        {
            var native = await ResponseRequestFromAsync(call, request, providerMcp: providerMcp, hostedReplay: hostedReplay);
            IAsyncEnumerable<Streaik.Responses.Streaming.ResponseStreamPart> NativeEvents() => responses is Streaik.Providers.MaritacaAI.MaritacaAIProvider maritaca
                ? maritaca.StreamChatResponseAsync(native, call.Headers, call.Ct)
                : responses.StreamResponseAsync(native, call.Headers, call.Ct);
            await GatewayContainerArtifacts.PrepareAsync(call, native);
            await call.StageVideoUploadsAsync(native);
            var artifacts = new GatewayContainerArtifacts.Turn(call);
            if (hostedApproval.CompletedParts.Count > 0)
            {
                await call.WriteVercelStreamAsync(async write =>
                {
                    await WriteApprovedActivity(write);
                    return WithApprovals(ResponseParts(call, NativeEvents(), artifacts,
                        native.Include?.Contains(EncryptedReasoningInclude, StringComparer.Ordinal) == true, ConvertReview(native), stepStarted: true, multiAgent: multiAgent,
                        automaticCompaction: OpenAICompaction.IsAutomatic(native), persistent: IsPersistentResponse(native)));
                });
                return;
            }
            stream = ResponseParts(call, NativeEvents(), artifacts,
                native.Include?.Contains(EncryptedReasoningInclude, StringComparer.Ordinal) == true, ConvertReview(native), multiAgent: multiAgent,
                clientAsync: clientWait, automaticCompaction: OpenAICompaction.IsAutomatic(native), persistent: IsPersistentResponse(native));
            if (call.ProviderId == Streaik.Providers.Tavily.TavilyProvider.Id && StructuredFormat(request.ResponseFormat) is { } tavilyFormat
                && tavilyFormat.GetProperty("type").ValueEquals("json_schema")) stream = StructuredDataParts(stream, tavilyFormat);
        }
        else if (!useChatCompletions && !call.PreferChatBridge && call.Get<IMessagesProvider>() is { } messages)
        {
            var opusCode = call.ProviderId == Streaik.Providers.OpusCode.OpusCodeProvider.Id;
            var native = MessagesRequestFrom(call, request, managedConnector: messagesMcp);
            if (openCode || opusCode || call.ProviderId is GenZiAIProvider.Id or CondenseChatProvider.Id or Streaik.Providers.Octen.OctenProvider.Id)
                native.AdditionalProperties = ApplyNativeOptions(call, request, native, MessagesJson.Default);
            if (StructuredFormat(request.ResponseFormat) is { } format) ApplyStructuredMessages(native, format, request.Reasoning);
            var headers = MessagesHeaders(call, request);
            if (messagesMcp)
            {
                headers = MessagesMcp.Add(providerMcp!, native, headers);
                native.ToolChoice ??= request.ToolChoice switch
                {
                    null => null, "auto" => new() { Type = "auto" }, "required" => new() { Type = "any" },
                    "none" => new() { Type = "none" }, var name => new() { Type = "tool", Name = name }
                };
            }
            var upstream = messages.StreamMessageAsync(native, headers, call.Ct);
            if (opusCode || call.ProviderId is GenZiAIProvider.Id or CondenseChatProvider.Id)
                upstream = ProtocolAdapters.PreserveProxyMessageExtensions(upstream, call.Ct, call.ProviderId);
            stream = MessageParts(call, upstream, artifacts: new(call), observeArtifacts: true, clientAsync: clientWait,
                resumable: native.Resumption?.Type == "enabled");
        }
        else if (call.GetChatBridge() is { } chat)
        {
            if (chat is Streaik.Providers.VLMRun.VLMRunProvider)
                request.Messages.RemoveAll(message => message.Role == Role.assistant && message.Parts.RemoveAll(part =>
                    part is ToolInvocationPart { ProviderExecuted: true } tool && Streaik.Providers.VLMRun.VLMRunProvider.IsDownload(tool.ToolCallId)
                    && ToolName(tool) == "download_file") > 0 && message.Parts.All(part => part is StartStepUIPart or StepStartUIPart));
            if (call.ProviderId == Streaik.Providers.Interfaze.InterfazeProvider.Id)
                request.Messages.RemoveAll(message => message.Role == Role.assistant && message.Parts.RemoveAll(part =>
                    part is ToolInvocationPart { ProviderExecuted: true } tool && InterfazePrecontext.IsActivity(tool.ToolCallId)) > 0
                    && message.Parts.All(part => part is StartStepUIPart or StepStartUIPart));
            var nativeOptions = call.Get<INativeChatOptionsProvider>() is not null;
            if ((!nativeOptions && google is null && request.ProviderMetadata?.ContainsKey(call.ProviderId) == true)
                || request.Messages.SelectMany(message => message.Parts).OfType<ToolInvocationPart>()
                    .Any(tool => tool.ProviderExecuted == true && (googleBridge is null || !IsGoogleReplayMediaCard(tool))
                        && !(call.OpenAIAudioChat && OpenAIAudioBridge.IsReceipt(tool.ToolCallId, tool.ToolName))
                        && !IsOcrReceipt(call, tool)))
                throw new ContractException("Provider-specific Vercel options require a native adapter.");
            var translatePresentation = call.ProviderId is "cohere" or "mistral" or "brave" or Streaik.Providers.JassieAI.JassieAIProvider.Id;
            var googleInteractions = call.ProviderId == "google" || openCodeApi == "generate-content" || RendergridGoogle(call, request) || LinkeGemini(call, request);
            // These native text tasks use only the last user turn; the Messages adapter can coalesce consecutive turns.
            if ((chat is Streaik.Providers.Lingvanex.LingvanexProvider or Streaik.Providers.Zoom.ZoomProvider or Streaik.Providers.KhayaAI.KhayaAIProvider or Streaik.Providers.PlotWeaverProvider
                    or Streaik.Providers.Lara.LaraProvider or DjeliaProvider or NamuProvider
                    || chat is SarashinaProvider && SarashinaProvider.IsTranslationModel(call.NativeModel)
                    || chat is BytezProvider bytez && bytez.IsTranslation(call.NativeModel)
                    || ChatAttachments.IsDocumentOnlyOcr(call) || ChatAttachments.IsJinaReader(call))
                && request.Messages.LastOrDefault(message => message.Role == Role.user) is { } lastUser)
                request.Messages.RemoveAll(message => message.Role == Role.user && !ReferenceEquals(message, lastUser));
            var native = ChatCompletionsBridge.Request(MessagesRequestFrom(call, request, viaChat: true), request.MaxOutputTokens,
                 translatePresentation, documentUrls: mistralChat, googleInteractions: googleInteractions, replayReasoning: replayChatReasoning, opaqueReasoning: opaqueReasoning,
                 replayImages: call.ProviderId == HopscotchLabsProvider.Id,
                 preserveDocuments: ChatAttachments.PreserveDocuments(call),
                 openAIAudio: call.OpenAIAudioChat,
                 thauraMedia: chat is Streaik.Providers.Thaura.ThauraProvider,
                 replayToolMetadata: ChatCompletionsBridge.ReplaysToolMetadata(call.ProviderId),
                 audioUrls: chat is SoynadeProvider,
                 preserveTextParts: chat is SoynadeProvider or STTAIProvider or Streaik.Providers.LectoAI.LectoAIProvider or PaxaLabsProvider or Streaik.Providers.Lingvanex.LingvanexProvider or Streaik.Providers.Zoom.ZoomProvider
                     or Streaik.Providers.KhayaAI.KhayaAIProvider or Streaik.Providers.PlotWeaverProvider or Streaik.Providers.Lara.LaraProvider or Streaik.Providers.Linkup.LinkupProvider);
            if (request.Reasoning is { } effort) native.ReasoningEffort = new ChatCompletionReasoningEffort(effort);
            if (call.RouterModel is { LegacyOnly: false } || call.ProviderId is AIANDProvider.Id or QevronProvider.Id or LahjaProvider.Id or ZetaProvider.Id or VoraComputeProvider.Id or CheaperInferenceProvider.Id or FaurInferProvider.Id
                or EldrimProvider.Id or ModelRushProvider.Id or ButlerComputeProvider.Id or RendergridProvider.Id or LinkeAIProvider.Id
                or NoirdocProvider.Id or Db60Provider.Id
                || chat is Streaik.Providers.Jina.JinaProvider && Streaik.Providers.Jina.JinaProvider.IsOcr(call.NativeModel))
                native.StreamOptions = new() { IncludeUsage = true };
            if (nativeOptions) native.AdditionalProperties = ApplyNativeOptions(call, request, native, Web);
            if (StructuredChatFormat(request.ResponseFormat) is { } format) native.ResponseFormat = format;
            var audioFormat = call.OpenAIAudioChat ? OpenAIAudioBridge.OutputFormat(native) : null;
            var updates = chat is Streaik.Providers.Loynd.LoyndProvider loynd
                ? loynd.StreamWithHeadersAsync(native, call.Headers, call.Ct, headers => GatewayHeaders.ForwardLoyndResponseHeaders(call.Context.Response, headers))
                : chat is TegeurinAIProvider tegeurin ? tegeurin.CompletedChatAsync(native, call.Headers, call.Ct)
                : (googleBridge ?? chat).StreamChatAsync(native, call.Headers, call.Ct);
            stream = MessageParts(call, ChatCompletionsBridge.Updates(updates, nativeOptions,
                 metadataProvider: preserveNativeChatMetadata || preserveRouterMetadata || preservePortMetadata || call.ProviderId is DjeliaProvider.Id or "auriko" or "beastlabai" or "llm7" or WriterProvider.Id or SarvamProvider.Id or NLPCloudProvider.Id or Streaik.Providers.GMICloud.GMICloudProvider.Id
                    or Streaik.Providers.Fikra.FikraProvider.Id or Streaik.Providers.Keyplex.KeyplexProvider.Id or "situra" or "sovereigneg" or "simplismart"
                    or Streaik.Providers.LectoAI.LectoAIProvider.Id or Streaik.Providers.Kilo.KiloProvider.Id or Streaik.Providers.Infomaniak.InfomaniakProvider.Id
                    or Streaik.Providers.Ainvented.AinventedProvider.Id or Streaik.Providers.ClawLite.ClawLiteProvider.Id
                    or Streaik.Providers.Tinfoil.TinfoilProvider.Id or Streaik.Providers.WaveSpeed.WaveSpeedProvider.Id or Streaik.Providers.ZeroG.ZeroGProvider.Id
                    or Streaik.Providers.JassieAI.JassieAIProvider.Id or Streaik.Providers.Krutrim.KrutrimProvider.Id or Streaik.Providers.FrontiereAI.FrontiereAIProvider.Id
                    or OpenCodeGoProvider.Id or StepFunProvider.Id or PaxaLabsProvider.Id or PerceptronProvider.Id or TierUpProvider.Id or ToAPIsProvider.Id or VoraComputeProvider.Id or VoiceMakerProvider.Id
                    or "plamo" or Streaik.Providers.Interfaze.InterfazeProvider.Id or Streaik.Providers.Loynd.LoyndProvider.Id or SonexLabsRegistration.Id or AltareProvider.Id
                    || call.OpenAIAudioChat || ChatAttachments.IsMunitoOcr(call) || ChatAttachments.IsDocumentOnlyOcr(call) ? call.ProviderId : null,
                translatePresentation: translatePresentation, googleInteractions: googleInteractions, replayReasoning: replayChatReasoning,
                includeBraveActivity: call.ProviderId == "brave", includeAinventedActivity: call.ProviderId == Streaik.Providers.Ainvented.AinventedProvider.Id,
                 includeGoogleMedia: googleBridge is not null, openAIAudioFormat: audioFormat,
                 toolReplayKey: ChatCompletionsBridge.ReplaysToolMetadata(call.ProviderId) ? call.Context.RequestServices.GetService<IProviderCredentials>()?.GetApiKey(call.ProviderId) : null));
            if (call.ProviderId == Streaik.Providers.JassieAI.JassieAIProvider.Id && StructuredFormat(request.ResponseFormat) is { } jassieFormat)
                stream = StructuredDataParts(stream, jassieFormat);
        }
        else if (call.Get<IImageProvider>() is { } images)
        {
            if (request.ResponseFormat is not null) throw new ContractException("Image Chat does not support structured output.", 422);
            await ImageAdapters.VercelAsync(call, request, images);
            return;
        }
        else
        {
            await GatewayCall.ErrorAsync(call.Context, Protocol.Vercel, 400, "Provider does not support this protocol.");
            return;
        }
        await call.WriteVercelStreamAsync(WithApprovals(stream));
    }

    private static async IAsyncEnumerable<UIMessagePart> StructuredDataParts(IAsyncEnumerable<UIMessagePart> stream, JsonElement format)
    {
        const int limit = 1024 * 1024;
        var name = format.TryGetProperty("name", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        StringBuilder? text = new();
        await foreach (var part in stream)
        {
            if (text is not null && part is TextDeltaUIMessageStreamPart delta)
            {
                if (delta.Delta.Length <= limit - text.Length) text.Append(delta.Delta);
                else text = null;
            }
            if (part is FinishUIPart { FinishReason: "stop" } && text is { Length: > 0 })
            {
                JsonElement data = default;
                try { data = JsonSerializer.Deserialize<JsonElement>(text.ToString(), Web); }
                catch (JsonException) { } // Text is still the result when the provider did not generate JSON.
                if (data.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                    yield return new DataUIPart { Type = $"data-{name ?? "unknown"}", Data = data };
            }
            yield return part;
        }
    }

    private static UIMessagePart HostedActivityPart(HostedToolActivity activity) => activity switch
    {
        { Error: { } error } => new ToolOutputErrorPart { ToolCallId = activity.CallId, ErrorText = error, ProviderExecuted = true, Dynamic = true },
        { Output: { } output } => new ToolOutputAvailablePart { ToolCallId = activity.CallId, Output = output, ProviderExecuted = true, Dynamic = true },
        _ => new ToolCallPart { ToolCallId = activity.CallId, ToolName = activity.Name, Input = activity.Input, ProviderExecuted = true, Dynamic = true,
            ToolMetadata = new() { [HostedToolActivity.UiMetadataKey] = JsonSerializer.SerializeToElement(true) } }
    };

    private static UIMessagePart HostedMcpResultPart(GatewayCall call, GatewayHostedTools.HostedMcpResult result)
    {
        Dictionary<string, Dictionary<string, object>?> metadata = new()
        {
            [call.ProviderId] = new() { [NativeItem] = JsonSerializer.SerializeToElement<Streaik.Responses.ResponseInputItem>(result.Item,
                Streaik.Responses.ResponseJson.Default), [NativeMcpApprovals.HistoryKey] = result.Receipt, ["model"] = call.Model }
        };
        return result.Error is { } error
            ? new ToolOutputErrorPart { ToolCallId = result.Item.Id!, ErrorText = error, ProviderExecuted = true, Dynamic = true, ProviderMetadata = metadata }
            : new ToolOutputAvailablePart { ToolCallId = result.Item.Id!, Output = result.Output, ProviderExecuted = true, Dynamic = true, ProviderMetadata = metadata };
    }

    private static bool HasNativeClientTools(GatewayCall call, ChatRequest request)
    {
        if (call.PreferChatBridge || Option(request, call.ProviderId, "tools") is not { ValueKind: JsonValueKind.Array } tools)
            return false;
        var responses = call.Get<IResponsesProvider>() is not null;
        if (!responses && call.Get<IMessagesProvider>() is null) return false;
        foreach (var entry in tools.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var type = entry.TryGetProperty("type", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (responses ? type is "function" or "namespace" : type is null or "custom") return true;
            if (call.ProviderId == "openai" && responses && type == "apply_patch"
                || call.ProviderId == "anthropic" && !responses && type is ("text_editor_20250124" or "text_editor_20250429" or "text_editor_20250728")) return true;
            if (call.ProviderId == "anthropic" && !responses && type == NativeMemoryType && StringField(entry, "name") == "memory") return true;
            if (responses && type == "video_read") return true;
            if (responses && type == "tool_search" && entry.TryGetProperty("execution", out var mode)
                && mode.ValueKind == JsonValueKind.String && mode.ValueEquals("client")) return true;
        }
        return false;
    }

    internal static async IAsyncEnumerable<UIMessagePart> RequestClientToolApprovals(IAsyncEnumerable<UIMessagePart> stream,
        bool signingUnavailable, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var reviewed = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var part in stream.WithCancellation(cancellationToken))
        {
            if (part is ToolCallPart { ProviderExecuted: false } && signingUnavailable)
                throw new ContractException("Tool approval signing is unavailable for this request.");
            yield return part;
            if (part is ToolCallPart { ProviderExecuted: false } tool && reviewed.Add(tool.ToolCallId))
                yield return new ToolApprovalRequestUIPart
                { ToolCallId = tool.ToolCallId, ApprovalId = Guid.NewGuid().ToString("N") };
        }
    }

    private static T? Replay<T>(Dictionary<string, Dictionary<string, object>?>? metadata, string provider, string key, JsonSerializerOptions json)
        where T : class
        => metadata?.TryGetValue(provider, out var values) == true && values?.TryGetValue(key, out var value) == true
            && value is JsonElement { ValueKind: JsonValueKind.Object } element ? element.Deserialize<T>(json) : null;

    private static T? ReplayPart<T>(Dictionary<string, object>? metadata, string provider, string key, JsonSerializerOptions json)
        where T : class
        => metadata?.TryGetValue(provider, out var value) == true && value is JsonElement { ValueKind: JsonValueKind.Object } element
            && element.TryGetProperty(key, out var native) && native.ValueKind == JsonValueKind.Object ? native.Deserialize<T>(json) : null;

    private static bool LinkeGemini(GatewayCall call, ChatRequest request) => call.ProviderId == LinkeAIProvider.Id
        && (call.LinkeGeminiDefault || Option(request, call.ProviderId, "protocol") is { ValueKind: JsonValueKind.String } mode && mode.GetString() == "gemini");

    private static bool RendergridGoogle(GatewayCall call, ChatRequest request) => call.ProviderId == RendergridProvider.Id
        && Option(request, call.ProviderId, "protocol") is { ValueKind: JsonValueKind.String } format && format.GetString() is "gemini" or "interactions";

    private static JsonElement? Option(ChatRequest request, string provider, string key, bool ignoreCase = false)
    {
        if (request.ProviderMetadata?.TryGetValue(provider, out var value) != true || value.ValueKind != JsonValueKind.Object)
            return null;
        if (!ignoreCase) return value.TryGetProperty(key, out var setting) ? setting : null;
        return value.EnumerateObject().LastOrDefault(property => property.Name.Equals(key, StringComparison.OrdinalIgnoreCase)).Value
            is { ValueKind: not JsonValueKind.Undefined } option ? option : null;
    }

    private static T? ReadNativeOption<T>(JsonElement? option, JsonSerializerOptions json, string name) where T : class
    {
        try { return option?.Deserialize<T>(json); }
        catch (JsonException) { throw new ContractException($"Invalid provider option '{name}'."); }
    }

    private static Dictionary<string, JsonElement>? ApplyNativeOptions<T>(GatewayCall call, ChatRequest request, T native, JsonSerializerOptions json,
        bool hostedChat = false)
        where T : class
    {
        if (request.ProviderMetadata?.TryGetValue(call.ProviderId, out var options) != true) return null;
        if (options.ValueKind != JsonValueKind.Object) throw new ContractException("Provider-specific chat options must be an object.");
        if (typeof(T) == typeof(ChatCompletionOptions) && (LinkeGemini(call, request) || call.Get<INativeChatOptionsProvider>()?.UsesScopedChatOptions == true))
            return new() { [call.ProviderId] = options };
        if (typeof(T) == typeof(ChatCompletionOptions) && call.ProviderId == Streaik.Providers.Ainvented.AinventedProvider.Id && !hostedChat)
            return new() { [call.ProviderId] = options };
        if (typeof(T) == typeof(ChatCompletionOptions) && call.ProviderId == OPInferenceProvider.Id)
        {
            // Keep native JSON (including nulls) without letting it replace gateway-managed tools or turns.
            var raw = options.EnumerateObject().Where(field => !OwnedRequestFields.Contains(field.Name) || field.Name == "stream_options")
                .ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
            return new() { [call.ProviderId] = JsonSerializer.SerializeToElement(raw, Web) };
        }
        // This lookup can run before the protocol options have been used to serialize a request.
        json.MakeReadOnly(populateMissingResolver: true);
        var contract = json.GetTypeInfo(typeof(T)).Properties.ToDictionary(property => property.Name, StringComparer.OrdinalIgnoreCase);
        var extensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in options.EnumerateObject())
        {
            // Hopscotch also accepts booleans and integers where OpenAI's typed contract requires a string.
            if (typeof(T) == typeof(ChatCompletionOptions) && call.ProviderId == HopscotchLabsProvider.Id
                && property.Name == "reasoning_effort" && property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number)
            {
                extensions[call.ProviderId] = JsonSerializer.SerializeToElement(new { reasoning_effort = property.Value });
                continue;
            }
            var translationInstructions = call.ProviderId == PaxaLabsProvider.Id && PaxaLabsProvider.IsTranslation(call.NativeModel)
                && property.Name == "instructions";
            var nativeUsage = typeof(T) == typeof(ChatCompletionOptions) && property.Name == "stream_options"
                && (call.RouterModel is not null || call.ProviderId is VoraComputeProvider.Id or Streaik.Providers.Jina.JinaProvider.Id);
            if (OwnedRequestFields.Contains(property.Name) && !translationInstructions && !nativeUsage || property.Name.Equals(call.ProviderId, StringComparison.OrdinalIgnoreCase)) continue;
            if (call.ProviderId == "openai" && property.Name is "agent" or "environment") continue;
            if (hostedChat && (property.Name.Equals("parallel_tool_calls", StringComparison.OrdinalIgnoreCase)
                || property.Name.Equals("n", StringComparison.OrdinalIgnoreCase))) continue;
            // The protocol's own JSON contract handles known fields; future fields remain raw JSON.
            if (!contract.TryGetValue(property.Name, out var field)) extensions[property.Name] = property.Value;
            else if (!field.IsExtensionData && field.Set is { } set)
            {
                try { set(native, property.Value.Deserialize(field.PropertyType, json)); }
                catch (JsonException) { throw new ContractException($"Invalid provider option '{field.Name}'."); }
            }
        }
        return extensions;
    }

    private static Dictionary<string, Dictionary<string, object>?> ToolMetadata(string provider, string key, JsonElement data)
        => new(StringComparer.Ordinal) { [provider] = new() { [key] = data } };

    private static MessageMetadataUIPart ProviderProgressPart(string provider, object progress) => new()
    {
        MessageMetadata = new() { ["providerMetadata"] = new Dictionary<string, object> { [provider] = progress } }
    };

    private static JsonElement ToolInput(object? value) => value as JsonElement? ?? JsonSerializer.SerializeToElement(value ?? new { }, Web);
    private static string ToolOutput(object? value) => value switch
    {
        string text => text, JsonElement element => ModelToolOutput.Text(element), _ => JsonSerializer.Serialize(value, Web)
    };

    private static string ToolName(ToolInvocationPart part) => part.ToolName
        ?? (part.Type.StartsWith("tool-", StringComparison.Ordinal) ? part.Type[5..] : throw new ContractException("Missing tool name."));

    // Approvals have already been verified against their call and signed execution kind.
    // Never read or translate any submitted output on the denial path.
    private static (string Output, bool IsError) ClientToolResult(ToolInvocationPart tool)
    {
        const string required = "Client function calls require execution approval and a result before continuing.";
        if (tool.Approval is not { } approval || string.IsNullOrWhiteSpace(approval.Id))
            throw new ContractException(required);
        if (approval.Approved == false && tool.State is "approval-responded" or "output-denied")
            return ("The user declined to run this tool.", true);
        if (approval.Approved != true
            || tool.State is not ("output-available" or "output-error" or "approval-responded")
            || (tool.Output is null && tool.ErrorText is null))
            throw new ContractException(required);
        return (tool.ErrorText ?? ToolOutput(tool.Output), tool.State == "output-error");
    }

    private static FinishUIPart Finish(GatewayCall call, string reason, int? input, int? output,
        string provider, object? nativeUsage, Dictionary<string, JsonElement>? additional, long? timestamp = null, GatewayPrice? cost = null,
        object? nativeMetadata = null, int? total = null, string? upstreamModel = null)
    {
        var metadata = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (additional?.TryGetValue("providerMetadata", out var supplied) == true && supplied.ValueKind == JsonValueKind.Object)
            foreach (var entry in supplied.EnumerateObject()) metadata[entry.Name] = entry.Value;
        if ((additional is not null || nativeMetadata is not null) && call.Get<INativeChatOptionsProvider>() is not null)
        {
            var raw = additional?.Where(pair => pair.Key is not ("providerMetadata" or "metadata" or "error")).ToDictionary();
            if (raw?.Count > 0 || nativeMetadata is not null)
            {
                var scoped = metadata.TryGetValue(provider, out var existing) && existing.ValueKind == JsonValueKind.Object
                    ? existing.EnumerateObject().ToDictionary(property => property.Name, property => property.Value) : new();
                if (raw?.Count > 0) scoped.TryAdd("raw", JsonSerializer.SerializeToElement(raw, Web));
                if (nativeMetadata is not null) scoped.TryAdd("metadata", JsonSerializer.SerializeToElement(nativeMetadata, Web));
                if (nativeUsage is not null) scoped.TryAdd("usage", JsonSerializer.SerializeToElement(nativeUsage, Web));
                metadata[provider] = JsonSerializer.SerializeToElement(scoped, Web);
            }
        }
        if (nativeUsage is not null && !metadata.ContainsKey(provider))
            metadata[provider] = JsonSerializer.SerializeToElement(new { usage = nativeUsage }, Web);
        return new FinishUIPart { FinishReason = reason, MessageMetadata = new FinishMessageMetadata
        {
            Model = call.ResponseModel(upstreamModel), Timestamp = timestamp is > 0 ? DateTimeOffset.FromUnixTimeSeconds(timestamp.Value) : DateTimeOffset.UtcNow,
            Usage = new Usage { PromptTokens = input, CompletionTokens = output,
                TotalTokens = total ?? (input.HasValue && output.HasValue ? input.Value + output.Value : null) },
            ProviderMetadata = GatewayPricing.Attach(metadata.Count == 0 ? null : metadata, cost)
        } };
    }
}
