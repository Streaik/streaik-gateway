using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Providers;
using Streaik.Providers.Blackbox;
using Streaik.Providers.ByteIT;
using Streaik.Providers.Copilot;
using Streaik.Providers.EmpirioLabsAI;
using Streaik.Providers.EUrouter;
using Streaik.Providers.Loynd;
using Streaik.Providers.Thaura;
using Streaik.Providers.Waslo;
using Streaik.Responses;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private const string JsonMediaType = "application/json";
    private const string EventStreamMediaType = "text/event-stream";

    public static IEndpointRouteBuilder MapStreaikGateway(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/models", ModelsAsync).WithTags("OpenAI").Produces<ModelResponse>();
        MapGatewayPost<ChatCompletionOptions>(endpoints, "/v1/chat/completions", ChatAsync)
            .Produces<ChatCompletion>(200, JsonMediaType, EventStreamMediaType);
        MapGatewayPost<ResponseRequest>(endpoints, "/v1/responses", ResponsesAsync, Protocol.Responses)
            .Produces<ResponseResult>(200, JsonMediaType, EventStreamMediaType);
        MapGatewayPost<MessagesRequest>(endpoints, "/v1/messages", MessagesAsync, Protocol.Messages)
            .Produces<MessagesResponse>(200, JsonMediaType, EventStreamMediaType);
        MapGatewayPost<ChatRequest>(endpoints, "/api/chat", VercelAsync, Protocol.Vercel)
            .Produces<string>(200, EventStreamMediaType);
        MapDecisions(endpoints);
        MapGatewayPost<ExtractionRequest>(endpoints, "/api/extractions", ExtractionsAsync, Protocol.Vercel)
            .Produces<ExtractionResponse>(200, JsonMediaType);
        MapMedia(endpoints);
        MapSkills(endpoints);
        return endpoints;
    }

    private static RouteHandlerBuilder MapGatewayPost<TRequest>(IEndpointRouteBuilder endpoints, string path,
        Func<HttpContext, Task> action, Protocol protocol = Protocol.Chat, GatewayMultipartBody? multipart = null)
        => MapGatewayPost(endpoints, path, action, new GatewayRequestBodyMetadata(typeof(TRequest), multipart), protocol);

    private static RouteHandlerBuilder MapGatewayPost(IEndpointRouteBuilder endpoints, string path,
        Func<HttpContext, Task> action, GatewayRequestBodyMetadata body, Protocol protocol = Protocol.Chat)
        => endpoints.MapPost(path, GatewayHandler(action, protocol))
            .WithTags(path switch
            {
                "/v1/messages" => "Anthropic",
                _ when path.StartsWith("/api/", StringComparison.Ordinal) => "Vercel",
                _ => "OpenAI"
            })
            .WithMetadata(body); // Accepts metadata would affect content-type matching before the handler runs.

    // Returning Delegate selects the discoverable route-handler overload, not the raw RequestDelegate overload.
    private static Delegate GatewayHandler(Func<HttpContext, Task> action, Protocol protocol = Protocol.Chat)
        => (HttpContext context) => RunAsync(context, action, protocol);

    private static async Task<IResult> ModelsAsync(HttpContext context, IEnumerable<ProviderRegistration> registrations,
        IConfiguration configuration, ILoggerFactory logs, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var models = new List<Model>();
        var credentials = context.RequestServices.GetService<IProviderCredentials>();
        var capabilities = context.RequestServices.GetRequiredService<IServiceProviderIsKeyedService>();
        foreach (var registration in registrations)
        {
            var id = registration.Id;
            if (!capabilities.IsKeyedService(typeof(IModelListingProvider), id)) continue;
            try
            {
                // Discovery has no model to bind a bearer credential to. Echo's named header is only a local opt-in.
                var include = id == "echo" ? GatewayHeaderAuth.ReadProviderKeyHeader(context.Request.Headers, id) is not null
                    // This provider checks independent service credentials for each static model.
                    : id == AlemPlusProvider.Id ? credentials is IModelCredentials
                    : capabilities.IsKeyedService(typeof(IHostAuthenticatedModelProvider), id)
                        ? credentials is not IHeaderProviderCredentials && context.User.Identity?.IsAuthenticated == true
                        : !string.IsNullOrWhiteSpace(credentials?.GetApiKey(id))
                            || configuration.GetValue<bool>($"Providers:{id}:AllowKeylessModelListing");
                if (!include) continue;
                if (credentials is IHeaderProviderCredentials) GatewayHeaderAuth.RequireSettings(context, id);
                var provider = context.RequestServices.GetRequiredKeyedService<IModelListingProvider>(id);
                var listing = GatewayModelCatalog.ListAsync(provider, GatewayHeaders.Select(context.Request.Headers, registration), ct);
                await foreach (var model in listing.WithCancellation(ct))
                {
                    if (string.IsNullOrWhiteSpace(model.Id)) continue;
                    var entry = GatewayModelCatalog.Describe(model, id);
                    if (entry.Type == "moderation") continue;
                    models.Add(entry);
                    if (GatewayModelMetadata.HasRealtimeSpeechVariant(id, model.Id))
                        models.Add(GatewayModelCatalog.Describe(model, id, "speech"));
                }
            }
            catch (Exception error) when (!ct.IsCancellationRequested && (error is HttpRequestException or JsonException or OperationCanceledException
                || error is ProviderRequestException && credentials is IHeaderProviderCredentials))
            {
                logs.CreateLogger("Streaik.Models").LogWarning("Model listing failed for {ProviderId}.", id);
            }
        }
        return Results.Json(new ModelResponse { Data = models });
    }

    private static async Task ChatAsync(HttpContext context)
    {
        var request = await ReadAsync<ChatCompletionOptions>(context, JsonSerializerOptions.Web, Protocol.Chat);
        var call = new GatewayCall(context, request.Model);
        if (await ManagedAgentSteering.TryCancelSessionRunAsync(call, request.AdditionalProperties)) return;
        if (request.Messages is null) throw new ContractException("'messages' is required.");
        if (request.Store == true) throw new ContractException("Streaik does not store Chat Completions.");
        var hosted = GatewayHostedTools.Extract(request);
        if (hosted.Selection is { } selection)
        {
            HostedMcpForms.RejectReselection(context);
            call = await GatewayHostedModelSelection.SelectAsync(call, selection, request);
        }
        var tools = await ExtractAttachmentsAsync(call, hosted.Definitions, request);
        if (call.ProviderId == Streaik.Providers.Anymize.AnymizeProvider.Id && Streaik.Providers.Anymize.AnymizeProvider.IsAgent(call.NativeModel))
            RejectManagedAgentHostedTools(tools);
        HostedMcpForms.ValidateTools(call, tools.Local);
        if (tools.Any) ValidateHostedNativeRoute(call);
        if (tools.HasAsync) throw new ContractException("Chat Completions cannot represent async tool history. Use Responses or Messages.", 422);
        if (OpenAIManagedAgents.MatchesNative(call, request.AdditionalProperties))
        {
            RejectManagedAgentHostedTools(tools);
            await OpenAIManagedAgents.RunAsync(call, Protocol.Chat, JsonSerializer.SerializeToElement(request, JsonSerializerOptions.Web), request.Stream == true);
            return;
        }
        if (ManagedAgents.Matches(call))
        { await ManagedAgents.RunAsync(call, Protocol.Chat, JsonSerializer.SerializeToElement(request, JsonSerializerOptions.Web), request.Stream == true); return; }
        if (MoonshotAgents.Matches(call))
        { await MoonshotAgents.RunAsync(call, Protocol.Chat, JsonSerializer.SerializeToElement(request, JsonSerializerOptions.Web), request.Stream == true); return; }
        request.Store = false;
        request.Model = call.NativeModel;
        if (IsLyriaChat(call)) { await LyriaChatAsync(call, JsonSerializer.SerializeToElement(request, Web), Protocol.Chat, request.Stream == true, tools.Any); return; }
        await call.ResolveCatalogModelAsync();
        if (tools.Any) { await ProtocolAdapters.HostedNativeChatAsync(call, request, tools); return; }
        if (await ImageRouteAsync(call) is { } image) { await ImageAdapters.ChatAsync(call, request, image); return; }
        if (VideoRoute(call) is { } video) { await VideoViaChatAsync(call, request, video); return; }
        if (call.ProviderId != Streaik.Providers.KalpaLabs.KalpaLabsProvider.Id && await TryChatAudioAsync(call, request)) return;
        if (call.Get<IChatCompletionsProvider>() is not { } native)
        {
            if (call.PreferResponsesForTranslatedChat && call.Get<IResponsesProvider>() is { } preferred)
                await ProtocolAdapters.ChatViaResponsesAsync(call, request, preferred);
            else if (call.Get<IMessagesProvider>() is { } messages) await ProtocolAdapters.ChatViaMessagesAsync(call, request, messages);
            else if (call.Get<IResponsesProvider>() is { } responses) await ProtocolAdapters.ChatViaResponsesAsync(call, request, responses);
            else if (call.ProviderId != "deapi" && call.Get<IImageProvider>() is { } images) await ImageAdapters.ChatAsync(call, request, images);
            else await GatewayCall.ErrorAsync(context, Protocol.Chat, 400, "Provider does not support this protocol.");
            return;
        }
        if (native is LoyndProvider loynd)
        {
            void OnHeaders(System.Net.Http.Headers.HttpResponseHeaders headers) => GatewayHeaders.ForwardLoyndResponseHeaders(context.Response, headers);
            if (request.Stream == true) await call.WriteChatStreamAsync(loynd.StreamWithHeadersAsync(request, call.Headers, call.Ct, OnHeaders));
            else await call.WriteAsync(await loynd.CompleteWithHeadersAsync(request, call.Headers, call.Ct, OnHeaders));
            return;
        }
        if (request.Stream == true) await call.WriteChatStreamAsync(native.StreamChatAsync(request, call.Headers, call.Ct),
            includeUsage: ChatAttachments.IsCohereParse(call) ? request.StreamOptions?.IncludeUsage == true
                : call.RouterModel is not null ? request.StreamOptions?.IncludeUsage : null);
        else await call.WriteAsync(await native.CompleteChatAsync(request, call.Headers, call.Ct));
    }

    private static async Task ResponsesAsync(HttpContext context)
    {
        var request = await ReadAsync<ResponseRequest>(context, ResponseJson.Default, Protocol.Responses);
        var call = new GatewayCall(context, request.Model);
        if (await ManagedAgentSteering.TryCancelSessionRunAsync(call, request.AdditionalProperties)) return;
        // Raw Perplexity response IDs are account-scoped upstream. Do not expose that state through a host-shared key.
        var perplexityContinuation = call.ProviderId == PerplexityProvider.Id && PerplexityProvider.IsAgent(call.NativeModel)
            && context.RequestServices.GetService<IProviderCredentials>() is IHeaderProviderCredentials;
        if (request.PreviousResponseId is not null && !perplexityContinuation || request.Conversation is not null || request.Store == true || request.Background == true
            || request.Input?.Items?.Any(item => item is ResponseItemReference) == true)
            throw new ContractException("Streaik Responses require inline history and do not support stored or background responses.");
        if (GatewayHostedTools.ExtractSelection(request) is { } selection)
        {
            if (request.PreviousResponseId is not null)
                throw new ContractException("A continued response cannot select a different model.", 422);
            HostedMcpForms.RejectReselection(context);
            call = await GatewayHostedModelSelection.SelectAsync(call, selection, request);
        }
        var tools = await ExtractAttachmentsAsync(call, GatewayHostedTools.Extract(request), request);
        if (OpenAIManagedAgents.MatchesNative(call, request.AdditionalProperties))
        {
            RejectManagedAgentHostedTools(tools);
            await OpenAIManagedAgents.RunAsync(call, Protocol.Responses, JsonSerializer.SerializeToElement(request, ResponseJson.Default), request.Stream == true);
            return;
        }
        if (ManagedAgents.Matches(call))
        { await ManagedAgents.RunAsync(call, Protocol.Responses, JsonSerializer.SerializeToElement(request, ResponseJson.Default), request.Stream == true); return; }
        if (MoonshotAgents.Matches(call))
        {
            if (tools.Any) throw MoonshotAgentHostedToolsUnsupported();
            await MoonshotAgents.RunAsync(call, Protocol.Responses, JsonSerializer.SerializeToElement(request, ResponseJson.Default), request.Stream == true);
            return;
        }
        request.Store = false;
        request.Model = call.NativeModel;
        if (IsLyriaChat(call)) { await LyriaChatAsync(call, JsonSerializer.SerializeToElement(request, ResponseJson.Default), Protocol.Responses, request.Stream == true, tools.Any); return; }
        await call.ResolveCatalogModelAsync(translatedResponses: true);
        var hosted = tools.Local;
        HostedMcpForms.ValidateTools(call, hosted);
        if (call.ProviderId == CopilotProvider.Id && tools.Any)
            throw CopilotHostedToolsUnsupported();
        // These native Responses endpoints cannot execute remote MCP connectors themselves.
        if (call.ProviderId is "groq" or "deepseek" or "together"
            && (tools.Provider.Length != 0 || request.Tools?.Any(tool => tool.Type == "mcp") == true))
            throw new ContractException("The selected provider route cannot forward provider-executed MCP.", 422);
        var native = call.GetNativeResponses(request.Stream == true);
        if (native is null && request.Tools?.Any(tool => tool.Type == "mcp"
            && tool.Extra?.GetValueOrDefault("allowed_tools") is { ValueKind: JsonValueKind.Object } filter
            && filter.TryGetProperty("read_only", out var readOnly) && readOnly.ValueKind is JsonValueKind.True or JsonValueKind.False) == true)
            throw new ContractException("The selected provider route cannot forward a native MCP read-only filter.", 422);
        IMessagesProvider? messagesMcp = null;
        var googleMcp = GoogleMcp.ResponsesBridge(call, request, tools.Provider);
        if (tools.Provider.Length != 0)
        {
            if (native is not null)
                GatewayHostedTools.AddProviderTools(request.Tools ??= [], tools.Provider);
            else if (call.ProviderId == "anthropic" && call.Get<IMessagesProvider>() is { } messages) messagesMcp = messages;
            else if (googleMcp is null)
                throw new ContractException("The selected provider route cannot forward provider-executed MCP.", 422);
        }
        var nativeApprovals = new NativeMcpApprovals(call, request, hosted);
        var decisions = nativeApprovals.Validate(request);
        if (hosted.Length != 0)
        {
            await call.StageVideoUploadsAsync(request);
            var reportActivity = request.Stream == true && context.Request.Headers[Streaik.Tools.HostedToolActivity.ResponsesHeader] == "1";
            // The approval proof lives on the public Responses envelope, not in native Messages options.
            var readRound = call.ProviderId == "anthropic" && !call.PreferChatBridge && native is null
                && call.Get<IMessagesProvider>() is { } anthropic
                ? ProtocolAdapters.HostedMessagesReader(call, anthropic, request, tools.Provider) : null;
            if (googleMcp is not null) readRound = next => ProtocolAdapters.ReadGoogleHostedResponsesAsync(call, next, googleMcp);
            var hostedArtifacts = call.Get<IContainerFilesProvider>() is not null ? new GatewayContainerArtifacts.Turn(call) : null;
            var handled = await GatewayHostedTools.RunAsync(call, request, hosted, observe: reportActivity ? call.WriteHostedActivityAsync : null,
                nativeApprovals: nativeApprovals, decisions: decisions, readRound: readRound, artifacts: hostedArtifacts);
            if (request.Stream == true) await call.WriteResponsesStreamAsync(GatewayHostedTools.Events(reportActivity
                ? handled.Events.Where(part => part.Type != Streaik.Tools.HostedToolActivity.ResponsesEvent) : handled.Events, call.Ct), hostedArtifacts);
            else await call.WriteAsync(handled.Result, hostedArtifacts);
            return;
        }
        if (request.Input?.Items is { } history) request.Input = nativeApprovals.RestoreHistory(request, history.ToList());
        if (messagesMcp is not null) { await ProtocolAdapters.ResponsesViaMessagesAsync(call, request, messagesMcp, tools.Provider); return; }
        if (googleMcp is not null) { await ProtocolAdapters.ResponsesViaChatAsync(call, request, googleMcp, googleInteractions: true); return; }
        if (tools.Provider.Length == 0)
        {
            if (SharedAudioModel(call) && HasTranscriptionFile(request))
            { await TranscriptionViaResponsesAsync(call, request); return; }
            if (call.ProviderId != Streaik.Providers.KalpaLabs.KalpaLabsProvider.Id && UseSpeechFileAdapter(call)) { await SpeechViaResponsesAsync(call, request); return; }
            if (UseTranscriptionFileAdapter(call)) { await TranscriptionViaResponsesAsync(call, request); return; }
            if (ChatAttachments.IsMunitoOcr(call) || ChatAttachments.IsAxForgeOcr(call))
            { await ProtocolAdapters.ResponsesViaChatAsync(call, request, call.Require<IChatCompletionsProvider>()); return; }
            if (await ImageRouteAsync(call) is { } image) { await ImageAdapters.ResponsesAsync(call, request, image); return; }
            if (VideoRoute(call) is { } video) { await VideoViaResponsesAsync(call, request, video); return; }
        }
        if (native is null)
        {
            if (!call.PreferChatBridge && call.Get<IMessagesProvider>() is { } messages) await ProtocolAdapters.ResponsesViaMessagesAsync(call, request, messages);
            else if (call.GetChatBridge() is { } chat) await ProtocolAdapters.ResponsesViaChatAsync(call, request, chat, googleInteractions: call.ProviderId == "google");
            else if (call.ProviderId != "deapi" && call.Get<IImageProvider>() is { } images) await ImageAdapters.ResponsesAsync(call, request, images);
            else await GatewayCall.ErrorAsync(context, Protocol.Responses, 400, "Provider does not support this protocol.");
            return;
        }
        await GatewayContainerArtifacts.PrepareAsync(call, request);
        await call.StageVideoUploadsAsync(request);
        var artifacts = new GatewayContainerArtifacts.Turn(call);
        if (request.Stream == true) await call.WriteResponsesStreamAsync(nativeApprovals.Observe(native.StreamResponseAsync(request, call.Headers, call.Ct), call.Ct), artifacts);
        else await call.WriteAsync(nativeApprovals.Observe(await native.CreateResponseAsync(request, call.Headers, call.Ct)), artifacts);
    }

    private static async Task MessagesAsync(HttpContext context)
    {
        var raw = await ReadAsync<JsonElement>(context, MessagesJson.Default);
        MessagesRequest request;
        try
        {
            raw = HostedMcpForms.ReadRequest(context, raw, Protocol.Messages);
            request = raw.Deserialize<MessagesRequest>(MessagesJson.Default) ?? throw new JsonException();
        }
        catch (JsonException) { throw new ContractException("Invalid request for this protocol."); }
        var call = new GatewayCall(context, request.Model);
        if (await ManagedAgentSteering.TryCancelSessionRunAsync(call, request.AdditionalProperties)) return;
        var hosted = GatewayHostedTools.Extract(request, raw, out var retainedWireTools);
        if (hosted.Selection is { } selection)
        {
            HostedMcpForms.RejectReselection(context);
            call = await GatewayHostedModelSelection.SelectAsync(call, selection, request);
        }
        var definitions = hosted.Definitions;
        var tools = await ExtractAttachmentsAsync(call, definitions, request);
        if (tools != definitions) raw = JsonSerializer.SerializeToElement(request, MessagesJson.Default);
        HostedMcpForms.ValidateTools(call, tools.Local);
        if (tools.Any) ValidateHostedNativeRoute(call);
        if (OpenAIManagedAgents.MatchesNative(call, request.AdditionalProperties))
        {
            RejectManagedAgentHostedTools(tools);
            await OpenAIManagedAgents.RunAsync(call, Protocol.Messages, JsonSerializer.SerializeToElement(request, MessagesJson.Default), request.Stream == true);
            return;
        }
        if (ManagedAgents.Matches(call))
        { await ManagedAgents.RunAsync(call, Protocol.Messages, JsonSerializer.SerializeToElement(request, MessagesJson.Default), request.Stream == true); return; }
        if (MoonshotAgents.Matches(call))
        { await MoonshotAgents.RunAsync(call, Protocol.Messages, raw, request.Stream == true); return; }
        GatewayMessagesArtifacts.StripHistory(request);
        request.Model = call.NativeModel;
        if (IsLyriaChat(call)) { await LyriaChatAsync(call, JsonSerializer.SerializeToElement(request, MessagesJson.Default), Protocol.Messages, request.Stream == true, tools.Any); return; }
        await call.ResolveCatalogModelAsync();
        if (tools.Any)
        {
            if (call.ProviderId == "anthropic" && call.Get<IMessagesProvider>() is not null
                || call.ProviderId == ThauraProvider.Id && !ChatAttachments.NeedsThauraChatMedia(request)) PreserveNativeMessagesOptions();
            await ProtocolAdapters.HostedNativeMessagesAsync(call, request, tools);
            return;
        }
        if (SharedAudioModel(call) && request.Messages?.LastOrDefault(x => x.Role == "user")?.Content.Blocks?.Any(x => x.Type == "document") == true)
        { await TranscriptionViaMessagesAsync(call, request); return; }
        if (call.ProviderId != Streaik.Providers.KalpaLabs.KalpaLabsProvider.Id && UseSpeechFileAdapter(call)) { await SpeechViaMessagesAsync(call, request); return; }
        if (UseTranscriptionFileAdapter(call)) { await TranscriptionViaMessagesAsync(call, request); return; }
        if (call.ProviderId == ThauraProvider.Id && ChatAttachments.NeedsThauraChatMedia(request))
        {
            await ProtocolAdapters.MessagesViaChatAsync(call, request, call.Require<IChatCompletionsProvider>());
            return;
        }
        if (ChatAttachments.IsMunitoOcr(call) || ChatAttachments.IsAxForgeOcr(call))
        { await ProtocolAdapters.MessagesViaChatAsync(call, request, call.Require<IChatCompletionsProvider>()); return; }
        if (await ImageRouteAsync(call) is { } image) { await ImageAdapters.MessagesAsync(call, request, image); return; }
        if (VideoRoute(call) is { } video) throw new ContractException(video.Inline is not null
            ? "Use streaming Chat Completions, Responses, or SDK chat for this video model."
            : "Use the video endpoint for video generation with Messages.", 422);
        if (call.GetNativeMessages(request.Stream == true) is not { } native || IsAppNZAgent(call))
        {
            if (!call.PreferChatBridge && call.ProviderId is not (PixserpProvider.Id or Streaik.Providers.OrqAgentRuntime.OrqAgentRuntimeProvider.Id)
                && call.Get<IResponsesProvider>() is { } responses
                && (responses is not EUrouterProvider eu || await eu.SupportsResponsesAsync(call.NativeModel, call.Ct)))
                await ProtocolAdapters.MessagesViaResponsesAsync(call, request, responses);
            else if (call.GetChatBridge() is { } chat) await ProtocolAdapters.MessagesViaChatAsync(call, request, chat);
            else if (call.ProviderId != "deapi" && call.Get<IImageProvider>() is { } images) await ImageAdapters.MessagesAsync(call, request, images);
            else await GatewayCall.ErrorAsync(context, Protocol.Messages, 400, "Provider does not support this protocol.");
            return;
        }
        ValidateAnthropicMessageInputs(call, request.MaxTokens);
        if (call.ProviderId == "anthropic")
        {
            PreserveNativeMessagesOptions();
            var artifacts = new GatewayMessagesArtifacts.Turn(call);
            if (request.Stream == true) await call.WriteMessagesStreamAsync(artifacts.AppendAsync(native.StreamMessageAsync(request, call.Headers, call.Ct)));
            else await call.WriteAsync(await artifacts.AppendAsync(await native.CreateMessageAsync(request, call.Headers, call.Ct)));
        }
        else
        {
            if (call.ProviderId == ThauraProvider.Id) PreserveNativeMessagesOptions();
            if (request.Stream == true) await call.WriteMessagesStreamAsync(native.StreamMessageAsync(request, call.Headers, call.Ct));
            else await call.WriteAsync(await native.CreateMessageAsync(request, call.Headers, call.Ct));
        }

        void PreserveNativeMessagesOptions()
        {
            // Never restore stripped hosted descriptors from the original wire array.
            if (retainedWireTools is not null)
            {
                if (retainedWireTools.Length != 0)
                    (request.AdditionalProperties ??= new(StringComparer.Ordinal))["tools"] = JsonSerializer.SerializeToElement(retainedWireTools);
                request.Tools = null;
            }
            else if (PreserveOption("tools", request.Tools)) request.Tools = null;
            if (PreserveOption("thinking", request.Thinking)) request.Thinking = null;
            if (PreserveOption("output_config", request.OutputConfig)) request.OutputConfig = null;
        }

        bool PreserveOption(string name, object? validated)
        {
            if (validated is null) return false;
            var value = raw.EnumerateObject().Where(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(field => field.Value).Last();
            (request.AdditionalProperties ??= new(StringComparer.Ordinal))[name] = value;
            return true;
        }
    }

    private static void ValidateHostedNativeRoute(GatewayCall call)
    {
        if (call.ProviderId == CopilotProvider.Id) throw CopilotHostedToolsUnsupported();
        if (IsAppNZAgent(call)) throw new ContractException("AppNZ agent tasks do not accept hosted tools.", 422);
        if (IsZaiAgent(call)) throw new ContractException("Z.AI agents do not accept hosted tools.", 422);
        if (MoonshotAgents.Matches(call)) throw MoonshotAgentHostedToolsUnsupported();
        if (OpenAIManagedAgents.Matches(call) || ManagedAgents.Matches(call))
            throw new ContractException("Streaik hosted tools are not supported on managed agent routes for this protocol.", 422);
    }

    private static void RejectManagedAgentHostedTools(GatewayHostedTools.Tools tools)
    {
        if (tools.Any) throw new ContractException("Streaik hosted tools are not supported on OpenAI agent routes.", 422);
    }

    private static ContractException CopilotHostedToolsUnsupported() => new("Microsoft 365 Copilot uses built-in grounding and does not support hosted tools.", 422);
    private static ContractException MoonshotAgentHostedToolsUnsupported() => new("Kimi Hosted Agents do not accept Streaik-hosted tools.", 422);

    private static bool IsAppNZAgent(GatewayCall call) => call.ProviderId == AppNZProvider.Id && AppNZProvider.IsAgentModel(call.NativeModel);

    private static bool IsZaiAgent(GatewayCall call) => call.ProviderId == ZaiProvider.Id && ZaiProvider.IsAgentModel(call.NativeModel);

    internal static void ValidateAnthropicMessageInputs(GatewayCall call, int? maxTokens)
    {
        if (call.ProviderId != "anthropic") return;
        if (maxTokens is not > 0) throw new ContractException("Anthropic requires a positive max_tokens value.");
        if (string.IsNullOrWhiteSpace(call.Headers.GetValueOrDefault("anthropic-version")))
            throw new ContractException("Anthropic requires the anthropic-version header.");
    }

    private static async Task VercelAsync(HttpContext context)
    {
        var request = await ReadAsync<ChatRequest>(context, JsonSerializerOptions.Web, Protocol.Vercel);
        if (request.Reasoning is not (null or "low" or "medium" or "high"))
            throw new ContractException("reasoning must be null, low, medium, or high.");
        var call = new GatewayCall(context, request.Model);
        if (await ManagedAgentSteering.TryCancelSessionRunAsync(call, request.ProviderMetadata)) return;
        if (GatewayHostedTools.ExtractSelection(request) is { } selection)
        {
            HostedMcpForms.RejectReselection(context);
            call = await GatewayHostedModelSelection.SelectAsync(call, selection, request);
            request.Model = call.Model;
        }
        var tools = await ExtractAttachmentsAsync(call, GatewayHostedTools.Extract(request), request);
        if (OpenAIManagedAgents.MatchesVercel(call, request))
        {
            RejectStructuredOutput(request);
            RejectManagedAgentHostedTools(tools);
            await OpenAIManagedAgents.RunVercelAsync(call, request);
            return;
        }
        if (ManagedAgents.Matches(call)) { RejectStructuredOutput(request); await ManagedAgents.RunVercelAsync(call, request); return; }
        if (MoonshotAgents.Matches(call))
        {
            RejectStructuredOutput(request);
            if (tools.Any) throw MoonshotAgentHostedToolsUnsupported();
            await MoonshotAgents.RunAsync(call, Protocol.Vercel, JsonSerializer.SerializeToElement(request, JsonSerializerOptions.Web), true);
            return;
        }
        // Local descriptors require hosted tools to be enabled even if none are executable on this turn.
        if (IsLyriaChat(call)) { await LyriaChatAsync(call, JsonSerializer.SerializeToElement(request, Web), Protocol.Vercel, true, tools.Any); return; }
        if (call.ProviderId == "aderra" && Streaik.Providers.Aderra.AderraProvider.IsMusicModel(call.NativeModel))
        {
            RejectStructuredOutput(request);
            if (tools.Any) throw new ContractException("Aderra music tasks do not support tools.", 422);
            await AderraMusicChatAsync(call, request);
            return;
        }
        if (tools.Local.Length != 0 && context.RequestServices.GetService<HostedToolsEnabled>() is null)
            throw new ContractException("Streaik hosted tools are not enabled on this gateway.", 422);
        await call.ResolveCatalogModelAsync(vercel: true, conversationId: request.Id);
        if (call.ProviderId == "fotohub" && call.CatalogModelType == "music")
        {
            RejectStructuredOutput(request);
            if (tools.Any || request.Tools?.Any() == true) throw new ContractException("FOTOhub audio generation does not support tools.", 422);
            await FOTOhubAudioChatAsync(call, request);
            return;
        }
        if (call.ProviderId is AudomeProvider.Id or FluenceProvider.Id or CicoraProvider.Id or BytezProvider.Id && call.CatalogModelType is "music" or "sfx")
        {
            RejectStructuredOutput(request);
            if (tools.Any || call.ProviderId is FluenceProvider.Id or CicoraProvider.Id or BytezProvider.Id && request.Tools?.Any() == true) throw new ContractException("Audio generation does not accept client tools.", 422);
            await GeneratedAudioChatAsync(call, request, call.CatalogModelType);
            return;
        }
        HostedMcpForms.ValidateTools(call, tools.Local);
        if (IsZaiAgent(call) && call.Get<IChatCompletionsProvider>() is ZaiProvider zai)
        {
            RejectStructuredOutput(request);
            if (tools.Any) throw new ContractException("Z.AI agents do not accept hosted tools.", 422);
            await call.WriteVercelStreamAsync(zai.StreamVercelAgentAsync(request, call.NativeModel, call.Headers, call.Ct));
            return;
        }
        if (IsAppNZAgent(call) && call.Get<IChatCompletionsProvider>() is AppNZProvider appnz)
        {
            RejectStructuredOutput(request);
            if (tools.Any) throw new ContractException("AppNZ agent tasks do not accept hosted tools.", 422);
            await call.WriteVercelStreamAsync(appnz.StreamVercelAgentAsync(request, call.Headers, call.Ct));
            return;
        }
        if (call.Get<IChatCompletionsProvider>() is Streaik.Providers.KalpaLabs.KalpaLabsProvider kalpa)
        {
            if (tools.Any) throw new ContractException("KalpaLabs chat does not accept hosted tools.", 422);
            await call.WriteVercelStreamAsync(kalpa.StreamVercelAsync(request, call.NativeModel, call.Headers, call.Ct));
            return;
        }
        if (call.Get<IChatCompletionsProvider>() is ByteITProvider byteIT)
        {
            RejectStructuredOutput(request);
            if (tools.Any) throw new ContractException("ByteIT document jobs do not accept hosted tools.", 422);
            await call.WriteVercelStreamAsync(byteIT.StreamVercelAsync(request, call.NativeModel, call.Ct));
            return;
        }
        if (call.Get<IChatCompletionsProvider>() is WasloProvider waslo)
        {
            RejectStructuredOutput(request);
            if (tools.Any) throw new ContractException("Waslo does not accept hosted tools.", 422);
            var trustedUser = context.RequestServices.GetService<IWasloEndUserIdResolver>()?.Resolve(request, context.User);
            await call.WriteVercelStreamAsync(waslo.StreamVercelAsync(request, call.NativeModel, trustedUser, call.Headers, call.Ct));
            return;
        }
        if (call.ProviderId == BlackboxProvider.Id && BlackboxTasks.Matches(call.NativeModel)
            && call.Get<IChatCompletionsProvider>() is BlackboxProvider blackbox)
        {
            RejectStructuredOutput(request);
            if (tools.Any) throw new ContractException("BLACKBOX cloud tasks do not accept hosted tools.", 422);
            await call.WriteVercelStreamAsync(blackbox.StreamVercelAsync(request, call.NativeModel, call.Ct));
            return;
        }
        if (EmpirioLabsAIProvider.IsManus(call.NativeModel) && call.Get<IChatCompletionsProvider>() is EmpirioLabsAIProvider empirio)
        {
            RejectStructuredOutput(request);
            if (tools.Any) throw new ContractException("EmpirioLabsAI Manus does not accept hosted tools.", 422);
            await call.WriteVercelStreamAsync(empirio.StreamManusAsync(request, call.Headers, call.Ct));
            return;
        }
        if (call.ProviderId == CopilotProvider.Id && call.Get<IChatCompletionsProvider>() is CopilotProvider copilot)
        {
            RejectStructuredOutput(request);
            if (tools.Any) throw CopilotHostedToolsUnsupported();
            await call.WriteVercelStreamAsync(copilot.StreamVercelAsync(request, call.NativeModel, call.Ct));
            return;
        }
        request.Messages?.RemoveAll(message => message.Parts.RemoveAll(CopilotProvider.IsCreationActivity) > 0
            && message.Role == Role.assistant && message.Parts.All(part => part is StartStepUIPart or StepStartUIPart));
        if (tools.Any) await VercelAdapter.RunAsync(call, request, tools.Local, tools.Provider);
        else if (await ImageRouteAsync(call) is { } image) { RejectStructuredOutput(request); await ImageAdapters.VercelAsync(call, request, image); }
        else if ((GoogleVideoChatRoute(call, request) ?? VideoRoute(call)) is { } video) { RejectStructuredOutput(request); await VideoViaVercelAsync(call, request, video); }
        else if (!await TryVercelAudioChatAsync(call, request))
        {
            if (call.ProviderId == "deapi") throw new ContractException("Provider model does not support chat.", 422);
            await VercelAdapter.RunAsync(call, request);
        }
    }

    private static void RejectStructuredOutput(ChatRequest request)
    {
        if (request.ResponseFormat is not null) throw new ContractException("The selected route does not support structured output.", 422);
    }

    private static async Task<IImageProvider?> ImageRouteAsync(GatewayCall call)
        => call.ProviderId == "google" && GoogleModelIds.IsConversationalImage(call.NativeModel) ? null
            : call.CatalogModelType == "image" ? call.Get<IImageProvider>()
            : call.Get<IImageModelRoutingProvider>() is { } provider && await provider.IsImageModelAsync(call.NativeModel, call.Ct) ? provider : null;

    private static async Task<T> ReadAsync<T>(HttpContext context, JsonSerializerOptions options, Protocol? conversation = null)
    {
        if (!context.Request.HasJsonContentType()) throw new ContractException("Expected application/json.", 415);
        try
        {
            if (conversation is not { } protocol)
                return await context.Request.ReadFromJsonAsync<T>(options, context.RequestAborted) ?? throw new JsonException();
            var body = await context.Request.ReadFromJsonAsync<JsonElement>(options, context.RequestAborted);
            return HostedMcpForms.ReadRequest(context, body, protocol).Deserialize<T>(options) ?? throw new JsonException();
        }
        catch (JsonException) { throw new ContractException("Invalid request for this protocol."); }
    }

    private static async Task RunAsync(HttpContext context, Func<HttpContext, Task> run, Protocol protocol = Protocol.Chat)
    {
        var ct = context.RequestAborted;
        try { await run(context); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (HostedMcpFormPause pause) when (protocol != Protocol.Vercel)
        {
            if (!ct.IsCancellationRequested) await HostedMcpForms.WriteNativeAsync(pause);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or OperationCanceledException
            or ContractException or ProviderCredentialException or ProviderRequestException or Streaik.Tools.HostedToolFailure or System.Net.WebSockets.WebSocketException)
        {
            if (ct.IsCancellationRequested) return;
            var diagnostic = error switch
            {
                GatewayRetryException retry => GatewayCall.SafeProviderMessage(context, retry.Diagnostic),
                UpstreamHttpException upstream => GatewayCall.SafeProviderMessage(context, upstream.Diagnostic),
                UpstreamStreamException upstream => GatewayCall.SafeProviderMessage(context, upstream.Diagnostic),
                ProviderRequestException => GatewayCall.SafeProviderMessage(context, error.Message),
                ContractException or ProviderCredentialException or Streaik.Tools.HostedToolFailure => error.Message,
                _ => null
            };
            if (context.Response.HasStarted)
            {
                if (context.Response.ContentType == EventStreamMediaType) await GatewayCall.StreamErrorAsync(context, protocol, diagnostic);
                else context.Abort(); // Never append an SSE frame to a binary response.
                return;
            }
            var (status, fallback) = error switch
            {
                ContractException contract => (contract.Status, contract.Message),
                Streaik.Tools.HostedToolFailure failure => (failure.Status, failure.Message),
                ProviderCredentialException => (401, error.Message),
                ProviderRequestException provider => (provider.Status, "The upstream provider rejected the request."),
                HttpRequestException http when (int?)http.StatusCode >= 400 =>
                    ((int)http.StatusCode!.Value, "The upstream provider rejected the request."),
                _ => (502, "The upstream response could not be read.")
            };
            var retryHint = error switch
            {
                GatewayRetryException retry => retry.Retry,
                UpstreamHttpException upstream => upstream.Retry,
                _ => null
            };
            if (error is UpstreamHttpException { RetryAfter: { } retryAfter }) context.Response.Headers.RetryAfter = retryAfter;
            await GatewayCall.ErrorAsync(context, protocol, status, diagnostic ?? fallback, retryHint, (error as GatewayRetryException)?.Checkpoint,
                (error as UpstreamHttpException)?.NativeCode);
        }
    }
}

internal enum Protocol { Chat, Responses, Messages, Vercel }
internal sealed class UpstreamStreamException(string? diagnostic) : IOException("The upstream reported an error.")
{
    internal string? Diagnostic { get; } = diagnostic;
}

internal sealed class ContractException(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}
