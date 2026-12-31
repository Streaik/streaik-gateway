using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Tools;

namespace Streaik.Gateway;

internal static partial class ProtocolAdapters
{
    internal static async Task HostedNativeChatAsync(GatewayCall call, ChatCompletionOptions request, GatewayHostedTools.Tools tools)
    {
        ValidateHostedModel(call);
        ValidateChatHistory(request);
        var includeUsage = request.StreamOptions?.IncludeUsage == true;
        var messages = call.Get<IMessagesProvider>();
        var responses = call.ProviderId == CloudflareProvider.Id ? null : call.Get<IResponsesProvider>();
        var chat = call.Get<IChatCompletionsProvider>();
        var google = tools.Provider.Length != 0 ? GoogleMcp.Provider(call) : null;
        if (google is not null) chat = google.InteractionChat(null, GoogleMcp.Tools(tools.Provider));
        if ((tools.Provider.Length == 0 || google is not null) && chat is not null)
        {
            var (result, events) = await HostedChatRoundsAsync(call, chat, request, tools.Local);
            if (request.Stream == true) await call.WriteChatStreamAsync(NativeEvents(google is not null && !includeUsage
                ? events.Where(chunk => chunk.Usage is null) : events, call.Ct));
            else await call.WriteAsync(result!);
            return;
        }

        if (messages is not null && (call.ProviderId == "anthropic" && tools.Provider.Length != 0
            || tools.Provider.Length == 0 && (!call.PreferResponsesForTranslatedChat || responses is null)))
        {
            var native = HostedChatToMessages(request);
            var (result, events) = await HostedMessageRoundsAsync(call, messages, native, tools);
            if (request.Stream == true)
                await call.WriteChatStreamAsync(ChatUpdates(call, WithoutMessageMcp(events, call.Ct), includeUsage));
            else
            {
                if (tools.Provider.Length != 0) result!.Content.RemoveAll(block => IsMessageMcp(block.Type));
                await call.WriteAsync(ChatResult(result!));
            }
            return;
        }

        ValidateHostedResponsesRoute(call, responses, tools);
        var metadataProvider = call.Get<INativeChatOptionsProvider>() is not null ? call.ProviderId : null;
        var extensions = TakeHostedBridgeOptions(request.AdditionalProperties, metadataProvider);
        var bridged = ToResponses(HostedChatToMessages(request, viaResponses: true));
        bridged.AdditionalProperties = extensions;
        bridged.MaxOutputTokens = request.MaxCompletionTokens ?? request.MaxTokens;
        var round = await HostedResponsesRoundsAsync(call, bridged, tools);
        if (request.Stream == true)
            await call.WriteChatStreamAsync(ChatUpdates(call, MessageUpdates(NativeEvents(round.Events, call.Ct), metadataProvider), includeUsage, metadataProvider));
        else
        {
            var result = ChatResult(ToMessages(round.Result));
            if (metadataProvider is not null) result.MetadataExtensions = ResponseBridgeMetadata(round.Result, metadataProvider);
            await call.WriteAsync(result);
        }
    }

    internal static async Task HostedNativeMessagesAsync(GatewayCall call, MessagesRequest request, GatewayHostedTools.Tools tools)
    {
        ValidateHostedModel(call);
        RejectHostedHistory((request.Messages ?? []).SelectMany(message => message.Content.Blocks ?? [])
            .Where(block => block.Type == "tool_use").Select(block => block.Name));
        RejectHostedNames(MessagesMcp.WireTools(request).Select(tool => WireName(tool)));
        var thauraMedia = call.ProviderId == Streaik.Providers.Thaura.ThauraProvider.Id && ChatAttachments.NeedsThauraChatMedia(request);
        if (!thauraMedia && call.GetNativeMessages(request.Stream == true) is { } messages && (tools.Provider.Length == 0 || call.ProviderId == "anthropic"))
        {
            var reportActivity = request.Stream == true && call.Context.Request.Headers[HostedToolActivity.ResponsesHeader] == "1";
            var (result, events) = await HostedMessageRoundsAsync(call, messages, request, tools,
                reportActivity ? call.WriteHostedActivityAsync : null);
            var artifacts = call.ProviderId == "anthropic" ? new GatewayMessagesArtifacts.Turn(call) : null;
            if (request.Stream == true)
            {
                var stream = NativeEvents(events, call.Ct);
                await call.WriteMessagesStreamAsync(artifacts is null ? stream : artifacts.AppendAsync(stream));
            }
            else await call.WriteAsync(artifacts is null ? result! : await artifacts.AppendAsync(result!));
            return;
        }

        var responses = call.ProviderId == CloudflareProvider.Id ? null : call.Get<IResponsesProvider>();
        var google = tools.Provider.Length != 0 ? GoogleMcp.Provider(call) : null;
        if (google is null && (tools.Provider.Length != 0 || !call.PreferChatBridge && responses is not null))
        {
            ValidateHostedResponsesRoute(call, responses, tools);
            var metadataProvider = call.ProviderId is "dataforseo" or "carouter" or "mixlayer" or SpaceXSIProvider.Id or EuGPTProvider.Id ? call.ProviderId : null;
            var extensions = TakeHostedBridgeOptions(request.AdditionalProperties, metadataProvider);
            var bridged = ToResponses(request);
            bridged.AdditionalProperties = extensions;
            var round = await HostedResponsesRoundsAsync(call, bridged, tools);
            if (request.Stream == true) await call.WriteMessagesStreamAsync(MessageUpdates(NativeEvents(round.Events, call.Ct), metadataProvider));
            else
            {
                var result = ToMessages(round.Result);
                if (metadataProvider is not null) result.Metadata = ResponseBridgeMetadata(round.Result, metadataProvider);
                await call.WriteAsync(result);
            }
            return;
        }

        if (call.GetChatBridge() is not { } chat) throw UnsupportedHostedRoute();
        if (google is not null) chat = google.InteractionChat(null, GoogleMcp.Tools(tools.Provider));
        var provider = call.Get<INativeChatOptionsProvider>() is not null ? call.ProviderId : null;
        var options = TakeChatOptions(call, provider, request.AdditionalProperties);
        if (thauraMedia) ValidateThauraMessagesTranslation(request);
        var native = ChatCompletionsBridge.Request(request, request.MaxTokens, thauraMedia: thauraMedia);
        native.AdditionalProperties = options;
        var (completion, updates) = await HostedChatRoundsAsync(call, chat, native, tools.Local);
        if (request.Stream == true)
            await call.WriteMessagesStreamAsync(ChatCompletionsBridge.Updates(NativeEvents(updates, call.Ct), provider is not null, provider));
        else await call.WriteAsync(ChatCompletionsBridge.Result(completion!, provider));
    }

    private static async Task<(MessagesResponse? Result, IReadOnlyList<MessageStreamPart> Events)> HostedMessageRoundsAsync(
        GatewayCall call, IMessagesProvider provider, MessagesRequest native, GatewayHostedTools.Tools tools,
        Func<HostedToolActivity, Task>? observe = null)
    {
        StreaikGateway.ValidateAnthropicMessageInputs(call, native.MaxTokens);
        var choice = native.ToolChoice;
        var mode = choice?.Type switch { null or "auto" => "auto", "any" => "required", _ => "none" };
        var roundRequest = new ResponseRequest { Model = call.NativeModel, Stream = native.Stream, ToolChoice = mode };
        if (tools.Provider.Any(tool => tool.RequireApproval is not (null or McpApprovalPolicy.Never)))
            throw GatewayHostedTools.ApprovalRequiresResponses();
        var headers = tools.Provider.Length == 0 ? call.Headers : MessagesMcp.Add(tools.Provider, native, call.Headers);
        var initial = native.Messages.ToList();
        var clientNames = MessagesMcp.WireTools(native).Select(WireName).ToArray();
        var anthropic = call.ProviderId == "anthropic";
        var programmatic = anthropic && MessagesMcp.WireTools(native).Any(Streaik.Providers.Anthropic.AnthropicProvider.IsProgrammaticCodeTool);
        var clientHistory = initial.SelectMany(message => message.Content.Blocks ?? [])
            .Where(block => block.Type == "tool_use").Select(block => block.Name).ToArray();
        var system = native.System;
        var typedTools = native.Tools;
        var extensions = native.AdditionalProperties;
        var originalContainer = native.Container;
        MessagesResponse? result = null;
        IReadOnlyList<MessageStreamPart> events = [];
        await RunHostedNativeAsync(call, roundRequest, tools.Local, async round =>
        {
            native.AdditionalProperties = extensions is null ? null : new(extensions, extensions.Comparer);
            native.Tools = typedTools;
            native.System = round.Instructions is not { } instructions ? system : system switch
            {
                { Blocks: { } blocks } => new MessagesContent([.. blocks, new() { Type = "text", Text = instructions }]),
                { Text: { } text } => new MessagesContent($"{text}\n\n{instructions}"),
                _ => new MessagesContent(instructions)
            };
            native.ToolChoice = choice;
            if (mode != "none" && round.Tools is { Count: > 0 } generated)
            {
                if (native.AdditionalProperties?.ContainsKey("tools") == true || anthropic)
                    MessagesMcp.AppendTools(native, generated.Select(tool => JsonSerializer.SerializeToElement(MessageFunction(tool, anthropic), MessagesJson.Default)));
                else native.Tools = [.. typedTools ?? [], .. generated.Select(MessageFunction)];
                native.ToolChoice = new() { Type = round.ToolChoice is "required" ? "any" : "auto",
                    DisableParallelToolUse = anthropic && MessagesMcp.WireTools(native).Any(Streaik.Providers.Anthropic.AnthropicProvider.HasProgrammaticCallers)
                        ? choice?.DisableParallelToolUse : true, AdditionalProperties = choice?.AdditionalProperties };
            }
            // Stripping the only declaration can leave no tools to apply an Anthropic choice to.
            else if (call.ProviderId == "anthropic" && choice?.Type is "none" or "auto" && !MessagesMcp.WireTools(native).Any())
                native.ToolChoice = null;
            if (round.Input?.Items is { Count: > 0 } items)
            {
                var continuation = new MessagesHistory();
                AddHostedMessageHistory(continuation, items, anthropic ? AnthropicToolSearch.DeferredFunctions(round.Tools) : null);
                native.Messages = [.. initial, .. continuation.Build(native.Model, native.MaxTokens, null, null, native.Stream).Messages];
            }
            else native.Messages = [.. initial];
            if (anthropic) ApplyHostedMessagesContainer(native, round, originalContainer);
            var roundHeaders = call.ProviderId == "anthropic" ? AnthropicToolSearch.Headers(headers, round.Tools) : headers;
            if (native.Stream == true)
                return await ReadHostedMessageUpdatesAsync(call, provider.StreamMessageAsync(native, roundHeaders, call.Ct),
                    captureChat: parts => events = parts, requireToolStop: true, resumable: native.Resumption?.Type == "enabled");

            result = await provider.CreateMessageAsync(native, roundHeaders, call.Ct);
            var id = result.Id ?? throw new IOException("Missing upstream message ID.");
            var calls = result.Content.Where(block => block.Type == "tool_use").Select((block, index) => OutputItem(id, index, block)).ToList();
            var projected = ResponseResultFrom(id, 0, calls, null, result.StopReason);
            if (calls.Count != 0 && result.StopReason != "tool_use") projected.Status = "incomplete";
            return new(projected, [], NativeAssistantTurn: new NativeAssistantTurn(result.Content, result.StopReason, result.Container),
                MessagesPaused: native.Resumption?.Type == "enabled" && result.StopReason is "max_tokens" or "pause_turn" or "server_timeout");
        }, clientNames, clientHistory, observe, anthropicProgrammatic: programmatic,
            anthropicHistory: anthropic ? initial : null, anthropicContainer: originalContainer);
        return (result, events);
    }

    private static async Task<GatewayHostedTools.Round> HostedResponsesRoundsAsync(GatewayCall call, ResponseRequest request, GatewayHostedTools.Tools tools)
    {
        if (tools.Provider.Length != 0) GatewayHostedTools.AddProviderTools(request.Tools ??= [], tools.Provider);
        var round = await RunHostedNativeAsync(call, request, tools.Local, next => GatewayHostedTools.ReadRoundAsync(call, next));
        // The translated protocols have no Responses MCP activity items. Keep those internal to the provider turn.
        round.Result.Output = round.Result.OutputItems.Where(item => item is not (ResponseMcpListToolsItem or ResponseMcpCallItem)).ToArray();
        var events = round.Events.Where(part => part is not (ResponseOutputItemAdded { Item.Type: "mcp_list_tools" or "mcp_call" }
            or ResponseOutputItemDone { Item.Type: "mcp_list_tools" or "mcp_call" })).ToArray();
        return round with { Events = events };
    }

    private static async Task<GatewayHostedTools.Round> RunHostedNativeAsync(GatewayCall call, ResponseRequest request, HostedToolDefinition[] tools,
        Func<ResponseRequest, Task<GatewayHostedTools.Round>> read, IEnumerable<string?>? clientFunctionNames = null,
        IEnumerable<string?>? clientHistoryNames = null, Func<HostedToolActivity, Task>? observe = null, bool anthropicProgrammatic = false,
        IReadOnlyList<MessageParam>? anthropicHistory = null, JsonElement? anthropicContainer = null)
    {
        if (tools.Length != 0)
        {
            if (request.ToolChoice is null or "auto" or "required" || HostedMcpForms.Get(call.Context)?.HasFrontier == true)
                return await GatewayHostedTools.RunAsync(call, request, tools, observe: observe, readRound: read, nativeProtocol: true,
                    clientFunctionNames: clientFunctionNames, clientHistoryNames: clientHistoryNames, anthropicProgrammatic: anthropicProgrammatic,
                    anthropicHistory: anthropicHistory, anthropicContainer: anthropicContainer);
            if (call.Context.RequestServices.GetService<HostedToolsEnabled>() is null)
                throw new ContractException("Streaik hosted tools are not enabled on this gateway.", 422);
        }
        var round = await read(request);
        GatewayHostedTools.RejectApproval(round);
        if (round.Result.OutputItems.OfType<ResponseFunctionCallItem>().Any(tool => GatewayHostedTools.IsReserved(tool.Name)))
            throw new ContractException("The provider returned an unexpected hosted tool call.", 502);
        return round;
    }

    private static MessagesRequest HostedChatToMessages(ChatCompletionOptions request, bool viaResponses = false)
    {
        var native = ToMessages(request, viaResponses: viaResponses);
        // The normal bridge maps choice only when client tools remain. Hosted functions are appended later.
        if (native.ToolChoice is null && request.ToolChoiceOption is not null)
        {
            native.ToolChoice = request.ToolChoiceOption switch
            {
                ChatCompletionNamedToolChoice named => new() { Type = "tool", Name = named.Function.Name },
                _ when request.ToolChoice is "none" or "auto" => new() { Type = request.ToolChoice },
                _ when request.ToolChoice == "required" => new() { Type = "any" },
                _ => throw new ContractException("Unsupported tool_choice.")
            };
        }
        return native;
    }

    private static void ValidateHostedModel(GatewayCall call)
    {
        if (call.CatalogModelType is "image" or "video" or "speech" or "transcription" or "embedding" or "reranking" or "realtime")
            throw UnsupportedHostedRoute();
    }

    private static void ValidateHostedResponsesRoute(GatewayCall call, IResponsesProvider? responses, GatewayHostedTools.Tools tools)
    {
        if (tools.Provider.Length != 0 && (responses is null || call.ProviderId is "groq" or "deepseek" or "together"))
            throw new ContractException("The selected provider route cannot forward provider-executed MCP.", 422);
        if (responses is null) throw UnsupportedHostedRoute();
    }

    private static ContractException UnsupportedHostedRoute() => new("This provider model does not support hosted tools on this route.", 422);

    private static void RejectHostedNames(IEnumerable<string?> names)
    {
        if (names.Any(GatewayHostedTools.IsReserved)) throw new ContractException("Client function names cannot use the Streaik hosted function prefix.");
    }

    private static void RejectHostedHistory(IEnumerable<string?> names)
    {
        if (names.Any(GatewayHostedTools.IsReserved)) throw new ContractException("Hosted function history must be generated by the gateway.");
    }

    internal static string? WireName(JsonElement value) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;

    private static Dictionary<string, JsonElement>? TakeHostedBridgeOptions(Dictionary<string, JsonElement>? extensions, string? provider)
        => provider == Streaik.Providers.Octagon.OctagonProvider.Id ? TakeAgentOptions(extensions, provider)
            : provider is not null ? TakeScopedOptions(extensions, provider) : null;

    private static bool IsMessageMcp(string type) => type is "mcp_tool_listing" or "mcp_tool_use" or "mcp_tool_result";

    private static async IAsyncEnumerable<MessageStreamPart> WithoutMessageMcp(IReadOnlyList<MessageStreamPart> events,
        [EnumeratorCancellation] CancellationToken ct)
    {
        HashSet<int> hidden = [];
        await foreach (var part in NativeEvents(events, ct))
        {
            if (part.Index is { } index && part.ContentBlock is { } block && IsMessageMcp(block.Type)) hidden.Add(index);
            if (part.Index is not { } current || !hidden.Contains(current)) yield return part;
        }
    }

    private static async IAsyncEnumerable<T> NativeEvents<T>(IEnumerable<T> events, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        foreach (var part in events) { ct.ThrowIfCancellationRequested(); yield return part; }
    }
}
