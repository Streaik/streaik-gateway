using System.Text;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.Anthropic;
using Streaik.Providers.Octen;
using Streaik.Responses;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string ClientToolSearch = "client_tool_search";
    private const string McpListingsMetadata = "streaikAnthropicMcpListings";
    private const string ResumptionContent = "resumptionContent";
    private static readonly HashSet<string> OwnedMessagesFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "messages", "system", "stream", "max_tokens", "tools", "tool_choice", "additionalProperties",
        "authorization", "api_key", "apiKey", "x-api-key", "headers", "anthropic-version", "anthropic-beta", "anthropic", "container"
    };

    private static MessagesRequest MessagesRequestFrom(GatewayCall call, ChatRequest request, bool viaChat = false, HostedToolDefinition[]? hosted = null,
        IReadOnlyDictionary<string, HostedMcpChatApproval.Result>? hostedReplay = null, Action<AnthropicStep?>? captureProgramStep = null,
        bool managedConnector = false, bool extraction = false)
    {
        if (request.Verbosity is not null || request.MaxToolCalls is not null)
            throw new ContractException("This Vercel option has no Messages translation.");
        var anthropic = !viaChat && call.ProviderId == AnthropicProvider.Id;
        var replayListings = anthropic && MessagesMcp.CanReplayListings(call.Headers, managedConnector);
        var replayNativeBlocks = !viaChat && call.ProviderId is OctenProvider.Id or Streaik.Providers.OpusCode.OpusCodeProvider.Id;
        var replayChatTools = viaChat && ChatCompletionsBridge.ReplaysToolMetadata(call.ProviderId);
        var stageAttachments = anthropic && (request.ToolChoice is null or "auto" or "required" or AnthropicProvider.CodeExecutionName)
            && request.Tools?.Any(tool => tool.Name == AnthropicProvider.CodeExecutionName) != true
            && Option(request, call.ProviderId, "tools") is { ValueKind: JsonValueKind.Array } requestedTools
            && requestedTools.EnumerateArray().Any(AnthropicProvider.IsCodeExecutionTool);
        var preserveDocuments = extraction || viaChat && ChatAttachments.PreserveDocuments(call);
        var thauraMedia = viaChat && call.ProviderId == Streaik.Providers.Thaura.ThauraProvider.Id;
        var translation = viaChat && call.ProviderId == Streaik.Providers.LectoAI.LectoAIProvider.Id;
        var latestUser = stageAttachments || preserveDocuments || translation ? request.Messages.LastOrDefault(message => message.Role == Role.user) : null;
        var history = new MessagesHistory();
        var resumption = anthropic ? ReadNativeOption<MessagesResumptionRequest>(Option(request, call.ProviderId, "resumption"), MessagesJson.Default, "resumption") : null;
        var prefix = resumption is { Type: "enabled", Token.Length: > 0 }
            && request.Messages.LastOrDefault() is { Role: Role.assistant, Parts: [ReasoningUIPart marker] } tail
            && marker.ProviderMetadata?.GetValueOrDefault(AnthropicProvider.Id) is JsonElement { ValueKind: JsonValueKind.Object } providerMetadata
            && providerMetadata.TryGetProperty(ResumptionContent, out var content) && content.ValueKind == JsonValueKind.Array
            ? (Message: tail, Content: content) : default;
        var googleInteractions = viaChat && (call.ProviderId == "google" || call.OpenCodeModel?.ChatApi == "generate-content" || RendergridGoogle(call, request) || LinkeGemini(call, request));
        var deferred = !viaChat && call.ProviderId == "anthropic" && request.Tools?.Any(tool => tool.Name == ClientToolSearch) == true
            ? request.Tools.Where(tool => tool.DeferLoading == true && tool.Name != ClientToolSearch).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal)
            : [];
        var seenReviews = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> replayedSteps = new(StringComparer.Ordinal);
        HashSet<string> parentIds = new(StringComparer.Ordinal);
        HashSet<string> sandboxIds = new(StringComparer.Ordinal);
        AnthropicStep? lastAnthropicStep = null;
        var asyncReplay = anthropic && HasClientWait(call, request) ? new AsyncReplay(call, "messages") : null;
        // LectoAI translates the latest turn only; select it before adjacent user turns are coalesced.
        foreach (var message in request.Messages.Where(message => !ReferenceEquals(message, prefix.Message) && (!translation || ReferenceEquals(message, latestUser))))
        foreach (var step in (anthropic || googleInteractions) && message.Role == Role.assistant ? MessageSteps(message.Parts) : [message.Parts])
        {
            if ((thauraMedia || call.ProviderId == SoynadeProvider.Id) && message.Role == Role.user) history.StartTurn();
            if (asyncReplay?.TryAppend(message, history) == true) { lastAnthropicStep = null; continue; }
            if (anthropic && message.Role == Role.assistant)
            {
                if (ReplayAnthropicStep(call, history, step, deferred, replayedSteps, parentIds, sandboxIds, replayListings) is { } restored)
                {
                    lastAnthropicStep = restored;
                    continue;
                }
                if (step.Any(part => part is TextUIPart or ToolInvocationPart { ProviderExecuted: not true })) lastAnthropicStep = null;
            }
            var snapshots = googleInteractions && message.Role == Role.assistant
                ? step.OfType<ReasoningUIPart>().Select(part => GoogleSnapshot(part, call.ProviderId)).Where(snapshot => StringField(snapshot, "model") == call.NativeModel).ToArray()
                : [];
            var googleMedia = snapshots.Any(GoogleGeminiProvider.HasReplayMedia);
            if (googleMedia && snapshots.Length != 1) throw new ContractException("Invalid Google media replay round.", 422);
            var results = new List<(string Id, MessagesContent Output, bool IsError)>();
            void FlushResults()
            {
                foreach (var (id, output, isError) in results) history.Result(id, output, isError);
                results.Clear();
            }
            if (message.Role == Role.assistant && anthropic && ReferenceEquals(step.FirstOrDefault(), message.Parts.FirstOrDefault())
                && replayListings
                && message.Metadata?.GetValueOrDefault(McpListingsMetadata) is JsonElement { ValueKind: JsonValueKind.Array } listings)
                foreach (var listing in listings.EnumerateArray())
                    if (listing.Deserialize<MessageContentBlock>(MessagesJson.Default) is { Type: "mcp_tool_listing" } nativeListing)
                        history.Add("assistant", nativeListing);
            foreach (var part in step)
                switch (part)
                {
                    case StepStartUIPart or StartStepUIPart when googleInteractions:
                        // useChat can append multiple gateway requests to one assistant message.
                        // Keep parallel calls together, then replay their results before the next model step.
                        FlushResults();
                        break;
                    case TextUIPart { Citations.Count: > 0 } text when replayNativeBlocks && message.Role == Role.assistant:
                        history.Add("assistant", new() { Type = "text", Text = text.Text,
                            Citations = text.Citations.Select(citation => citation.Deserialize<MessageCitation>(MessagesJson.Default)!).ToList() });
                        break;
                    case TextUIPart text: history.Text(message.Role.ToString(), text.Text); break;
                    case FileUIPart file when extraction && file.ProviderReference?.GetValueOrDefault(call.ProviderId) is { } fileId:
                        history.Add("user", new() { Type = ChatAttachments.IsImage(file.MediaType) ? "image" : "document",
                            Source = new() { Type = "file", FileId = fileId } });
                        break;
                    case FileUIPart file when viaChat && call.ProviderId == SoynadeProvider.Id && message.Role == Role.user
                        && ChatAttachments.IsAudio(file.MediaType) && ChatAttachments.IsLink(file.Url):
                        history.Add("user", new() { Type = "document", Source = new() { Type = "url", Url = file.Url, MediaType = file.MediaType } });
                        break;
                    case FileUIPart file when message.Role == Role.user && thauraMedia:
                        if (file.ProviderReference is { Count: > 0 }) throw ChatAttachments.Unsupported();
                        history.Add("user", ChatAttachments.ThauraAttachment(file.Url, file.MediaType, file.Filename));
                        break;
                    case FileUIPart file when message.Role == Role.user:
                        var rekaVideo = viaChat && call.ProviderId == Streaik.Providers.RekaAI.RekaAIProvider.Id
                            && file.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
                        var multimodalChat = viaChat && (call.ProviderId == WaibeeProvider.Id
                            || call.ProviderId == WayMoreProvider.Id && call.NativeModel != WayMoreProvider.Ocr);
                        if (preserveDocuments && !multimodalChat && !rekaVideo && !ReferenceEquals(message, latestUser)) break;
                        var attachment = ChatAttachments.ToMessages(file, viaChat, viaChat && call.ProviderId == "mistral", stageAttachments, preserveDocuments);
                        if (multimodalChat && attachment.Source?.Type == "url" && file.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
                            attachment.Type = "video";
                        if (rekaVideo && attachment.Source?.Type == "url")
                            attachment.Title = Streaik.Providers.RekaAI.RekaAIProvider.VideoFilenamePrefix + file.Filename;
                        // Filter by the original chat turn before MessagesHistory coalesces adjacent user messages.
                        if (stageAttachments && !ReferenceEquals(message, latestUser) && attachment.Source?.Type == "base64")
                            attachment = new() { Type = "text", Text = EmbeddedAttachment.HistoryText(file.Filename) };
                        history.Add("user", attachment);
                        break;
                    case FileUIPart when message.Role == Role.assistant: break;
                    case ReasoningUIPart reasoning when message.Role == Role.assistant && viaChat && call.ProviderId == Streaik.Providers.JassieAI.JassieAIProvider.Id:
                        // JassieAI accepts plain-text history, including prior thoughts, not signed thinking blocks.
                        history.Text("assistant", reasoning.Text);
                        break;
                    case ReasoningUIPart reasoning when message.Role == Role.assistant:
                        if (!googleInteractions && ReplayPart<MessageContentBlock>(reasoning.ProviderMetadata, call.ProviderId, NativeBlock, MessagesJson.Default)
                            is { Type: "thinking" or "redacted_thinking" } block) history.Add("assistant", block);
                        break;
                    case ToolInvocationPart tool when HostedMcpChatApproval.IsContinuation(tool):
                        if (hostedReplay?.GetValueOrDefault(tool.ToolCallId) is { Items: [ResponseFunctionCallItem approved, ResponseFunctionCallOutputItem approvedOutput] } replay)
                        {
                            history.Tool(approved.CallId, approved.Name, MessagesHistory.ParseArguments(approved.Arguments));
                            results.Add((approved.CallId, new MessagesContent(approvedOutput.Output), replay.Denied));
                        }
                        break;
                    case ToolInvocationPart tool when UpstreamMcpReview.IsReview(tool):
                        if (message.Role != Role.assistant || hosted is not { Length: > 0 } || !seenReviews.Add(tool.ToolCallId)
                            || UpstreamMcpReview.Resolve(call, request, [], tool, hosted) is not [ResponseFunctionCallItem reviewed, ResponseFunctionCallOutputItem reviewedOutput])
                            throw new ContractException("Invalid converted MCP result review.", 403);
                        history.Tool(reviewed.CallId, reviewed.Name, MessagesHistory.ParseArguments(reviewed.Arguments));
                        results.Add((reviewed.CallId, new MessagesContent(reviewedOutput.Output), tool.Approval?.Approved == false));
                        break;
                    case ToolInvocationPart { ProviderExecuted: true } tool when GatewayMessagesArtifacts.IsDownload(tool.ToolCallId, ToolName(tool)):
                        break;
                    case ToolInvocationPart { ProviderExecuted: true } tool when viaChat && call.OpenAIAudioChat
                        && message.Role == Role.assistant && OpenAIAudioBridge.IsReceipt(tool.ToolCallId, ToolName(tool)):
                        if (tool.Output is not null) history.Add("assistant", OpenAIAudioBridge.Replay(JsonSerializer.SerializeToElement(tool.Output, Web)));
                        break;
                    case ToolInvocationPart tool when googleInteractions && message.Role == Role.assistant && IsGoogleReplayMediaCard(tool):
                        if (googleMedia) history.Add("assistant", ReadGoogleMediaCard(tool));
                        break;
                    case ToolInvocationPart tool when viaChat && call.ProviderId == HopscotchLabsProvider.Id && message.Role == Role.assistant
                        && IsGoogleReplayMediaCard(tool) && GoogleMediaCardKind(tool) == "image":
                        history.Add("assistant", ReadGoogleMediaCard(tool));
                        break;
                    case ToolInvocationPart tool when message.Role == Role.assistant && IsOcrReceipt(call, tool):
                        // OCR cards are completed presentation artifacts; the next job only reads new attachments.
                        break;
                    case ToolInvocationPart { ProviderExecuted: true } tool when message.Role == Role.assistant:
                        var native = Replay<MessageContentBlock>(tool.CallProviderMetadata, call.ProviderId, NativeBlock, MessagesJson.Default);
                        if (native is { Type: "server_tool_use" or "mcp_tool_use" } && native.Id == tool.ToolCallId)
                        {
                            var result = Replay<MessageContentBlock>(tool.ResultProviderMetadata, call.ProviderId, NativeBlock, MessagesJson.Default);
                            // Legacy API Chat records can replay a complete Bash/editor pair, but not a pending call.
                            if (anthropic && SandboxCall(native))
                            {
                                if (native.Name == AnthropicProvider.CodeExecutionName || result?.ToolUseId != native.Id
                                    || result.Type != $"{native.Name}_tool_result") break;
                                sandboxIds.Add(tool.ToolCallId);
                            }
                            if (anthropic && AnthropicHostedSearch(native)
                                && (result is not { Type: "tool_search_tool_result" } || result.ToolUseId != tool.ToolCallId
                                    || tool.CallProviderMetadata?.GetValueOrDefault(call.ProviderId)?.GetValueOrDefault("model") is JsonElement scope
                                        && (scope.ValueKind != JsonValueKind.String || !scope.ValueEquals(call.Model)))) break;
                            history.Add("assistant", native);
                            if (result?.ToolUseId == tool.ToolCallId && IsServerResult(result.Type)) history.Add("assistant", result);
                        }
                        break;
                    case ToolInvocationPart tool when message.Role == Role.assistant:
                        if (anthropic && Replay<MessageContentBlock>(tool.CallProviderMetadata, call.ProviderId, NativeBlock, MessagesJson.Default)
                            is { } nativeCall && ProgrammaticCall(nativeCall)
                            && tool.CallProviderMetadata?.GetValueOrDefault(call.ProviderId)?.GetValueOrDefault("model") is JsonElement scopeModel
                            && scopeModel.ValueKind == JsonValueKind.String && scopeModel.ValueEquals(call.Model))
                            throw new ContractException("The Anthropic programmatic call is missing its native step history.");
                        if (hosted is { Length: > 0 } && GatewayHostedTools.IsReserved(ToolName(tool)))
                            throw new ContractException("Hosted function history must be generated by the gateway.");
                        var (output, isError) = ClientToolResult(tool);
                        var name = ToolName(tool);
                        var arguments = ToolInput(tool.Input);
                        var nativeTool = replayNativeBlocks || replayChatTools && tool.CallProviderMetadata?.GetValueOrDefault(call.ProviderId)?
                            .GetValueOrDefault("model") is JsonElement { ValueKind: JsonValueKind.String } toolModel && toolModel.ValueEquals(call.Model)
                            ? Replay<MessageContentBlock>(tool.CallProviderMetadata, call.ProviderId, NativeBlock, MessagesJson.Default) : null;
                        if (nativeTool is { Type: "tool_use", Input: { } original } && nativeTool.Id == tool.ToolCallId
                            && nativeTool.Name == name && JsonElement.DeepEquals(original, arguments))
                        {
                            if (replayChatTools && nativeTool.AdditionalProperties?.GetValueOrDefault(ChatCompletionsBridge.NativeToolItem) is { ValueKind: JsonValueKind.Object } toolItem)
                                history.Add("assistant", new() { Type = "tool_use", Id = tool.ToolCallId, Name = name, Input = arguments,
                                    AdditionalProperties = new() { [ChatCompletionsBridge.NativeToolItem] = toolItem } });
                            else if (replayNativeBlocks) history.Add("assistant", nativeTool);
                            else history.Tool(tool.ToolCallId, name, arguments);
                        }
                        else history.Tool(tool.ToolCallId, name, arguments);
                        var references = name == ClientToolSearch && !isError ? AnthropicToolSearch.References(output, deferred, wrapped: true) : null;
                        results.Add((tool.ToolCallId, references ?? (anthropic && !isError ? MemoryMessagesContent(tool) : null) ?? new MessagesContent(output), isError));
                        break;
                    case StepStartUIPart or StartStepUIPart or SourceUIPart or SourceDocumentPart or MessageMetadataUIPart: break;
                    default: throw new ContractException($"Vercel part '{part.Type}' has no Messages translation.");
                }
            foreach (var snapshot in snapshots)
                history.Add("assistant", new() { Type = GoogleGeminiProvider.InteractionReplayKey, Data = snapshot.GetRawText() });
            FlushResults();
        }
        var maxTokens = request.MaxOutputTokens;
        JsonElement? options = null;
        if (anthropic)
        {
            if (request.ProviderMetadata?.TryGetValue(call.ProviderId, out var selected) == true)
            {
                if (selected.ValueKind != JsonValueKind.Object) throw new ContractException("Provider-specific chat options must be an object.");
                options = selected;
                if (selected.TryGetProperty("max_tokens", out var limit))
                {
                    if (limit.ValueKind != JsonValueKind.Number || !limit.TryGetInt32(out var value) || value <= 0)
                        throw new ContractException("Anthropic requires a positive max_tokens value.");
                    maxTokens = value;
                }
            }
            // API Chat does not require callers to know Anthropic's native token limit field.
            // Keep the existing validation for explicit values and plain chat requests.
            if (maxTokens is null && request.ResponseFormat is not null) maxTokens = 4096;
            StreaikGateway.ValidateAnthropicMessageInputs(call, maxTokens);
        }
        var nativeRequest = history.Build(call.NativeModel, maxTokens, temperature: null, topP: null, stream: true);
        nativeRequest.Resumption = resumption;
        if (prefix.Message is not null && prefix.Content.GetArrayLength() > 0)
            nativeRequest.Messages = [.. nativeRequest.Messages, new() { Role = "assistant", Content = new(prefix.Content) }];
        var tools = (request.Tools ?? []).DistinctBy(tool => tool.Name).Select(tool => new MessageToolDefinition
        { Name = tool.Name, Description = tool.Description, InputSchema = ToolInput(tool.InputSchema ?? new ToolSchema { Type = "object" }),
            DeferLoading = tool.DeferLoading,
            AllowedCallers = tool.AllowedCallers?.ToList() }).ToList();
        if (!viaChat && !anthropic && Option(request, call.ProviderId, "tools") is { ValueKind: JsonValueKind.Array } nativeTools)
            tools.AddRange(nativeTools.Deserialize<List<MessageToolDefinition>>(MessagesJson.Default) ?? []);
        var toolsAllowed = request.ToolChoice != "none" || deferred.Count > 0 || googleInteractions;
        var hasTools = toolsAllowed && tools.Count != 0;
        if (options is { } supplied)
        {
            if (supplied.TryGetProperty("container", out var container)) nativeRequest.Container = container;
            // Copy the selected provider's JSON without deserializing individual
            // options. Routing, translated history and tool policy still belong here.
            var extensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in supplied.EnumerateObject())
                if (!OwnedMessagesFields.Contains(property.Name) && (!anthropic || !property.Name.Equals("resumption", StringComparison.OrdinalIgnoreCase)))
                    extensions[property.Name] = property.Value;
            if (toolsAllowed && supplied.TryGetProperty("tools", out var rawTools))
            {
                if (rawTools.ValueKind != JsonValueKind.Array) throw new ContractException("Invalid provider option 'tools'.");
                var names = tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
                var merged = tools.Select(tool => JsonSerializer.SerializeToElement(tool, MessagesJson.Default)).ToList();
                merged.AddRange(rawTools.EnumerateArray().Where(tool => tool.ValueKind != JsonValueKind.Object
                    || !tool.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || !names.Contains(name.GetString())));
                extensions["tools"] = JsonSerializer.SerializeToElement(merged);
                hasTools = merged.Count != 0;
            }
            nativeRequest.AdditionalProperties = extensions;
        }
        // Extension data adds properties; it does not replace typed ones.
        if (hasTools && nativeRequest.AdditionalProperties?.ContainsKey("tools") != true) nativeRequest.Tools = tools;
        if ((hasTools || googleInteractions) && request.ToolChoice is { } choice)
            nativeRequest.ToolChoice = choice switch
            { "auto" => new MessageToolChoice(), "required" => new MessageToolChoice { Type = "any" },
                "none" => new MessageToolChoice { Type = "none" },
                _ => new MessageToolChoice { Type = "tool", Name = choice } };
        if (anthropic && request.Reasoning is { } anthropicEffort)
        {
            var thinking = Option(request, call.ProviderId, "thinking", ignoreCase: true);
            if (thinking is null) nativeRequest.Thinking = new MessagesThinkingConfig { Type = "adaptive" };
            var adaptive = thinking is null || (thinking is { ValueKind: JsonValueKind.Object } config
                && config.TryGetProperty("type", out var mode) && mode.ValueKind == JsonValueKind.String && mode.ValueEquals("adaptive"));
            if (adaptive && Option(request, call.ProviderId, "output_config", ignoreCase: true) is null)
                nativeRequest.OutputConfig = new MessagesOutputConfig { Effort = anthropicEffort };
        }
        else if (!viaChat && !anthropic)
        {
            var thinking = Option(request, call.ProviderId, "thinking");
            var config = Option(request, call.ProviderId, "output_config");
            nativeRequest.Thinking = ReadNativeOption<MessagesThinkingConfig>(thinking, MessagesJson.Default, "thinking");
            nativeRequest.OutputConfig = ReadNativeOption<MessagesOutputConfig>(config, MessagesJson.Default, "output_config");
            if (request.Reasoning is { } effort)
            {
                if (thinking is null) nativeRequest.Thinking = new MessagesThinkingConfig { Type = "adaptive" };
                // Explicit disabled or budget-based thinking owns the reasoning behavior.
                if (nativeRequest.Thinking?.Type == "adaptive" && (config is null || (config is { ValueKind: JsonValueKind.Object } outputOptions
                    && !outputOptions.EnumerateObject().Any(property => property.Name.Equals("effort", StringComparison.OrdinalIgnoreCase)))))
                    (nativeRequest.OutputConfig ??= new MessagesOutputConfig()).Effort = effort;
            }
        }
        if (anthropic)
        {
            ResumeAnthropicStep(nativeRequest, lastAnthropicStep, toolsPrepared: captureProgramStep is null);
            captureProgramStep?.Invoke(lastAnthropicStep);
        }
        return nativeRequest;
    }

    private static IReadOnlyDictionary<string, string> MessagesHeaders(GatewayCall call, ChatRequest request)
    {
        if (call.ProviderId != "anthropic" || request.Tools?.Any(tool => tool.Name == ClientToolSearch) != true
            || !request.Tools.DistinctBy(tool => tool.Name).Any(tool => tool.Name != ClientToolSearch && tool.DeferLoading == true)) return call.Headers;
        return AnthropicToolSearch.WithBeta(call.Headers);
    }

    private static MessageStreamPart[] McpActivityEvents(IReadOnlyList<MessageStreamPart> events)
    {
        var indices = events.Where(part => part is { Index: not null, ContentBlock.Type: "mcp_tool_listing" or "mcp_tool_use" or "mcp_tool_result" })
            .Select(part => part.Index!.Value).ToHashSet();
        return indices.Count == 0 ? [] : events.Where(part => part.Index is { } index ? indices.Contains(index)
            : part.Type is "message_start" or "message_stop").ToArray();
    }

    private static async IAsyncEnumerable<UIMessagePart> HostedMessageParts(GatewayCall call, IReadOnlyList<MessageStreamPart> events,
        IReadOnlyList<IReadOnlyList<MessageStreamPart>> earlierMcp, IReadOnlyList<UIMessagePart>? approval, bool stepStarted,
        GatewayMessagesArtifacts.Turn? artifacts = null, IReadOnlySet<string>? hostedNames = null, bool suppressProgramReplay = false,
        GatewayHostedTools.AnthropicHandoff? handoff = null, bool resumable = false)
    {
        var resolved = handoff?.Results.Select(block => block.ToolUseId).ToHashSet(StringComparer.Ordinal);
        HashSet<int> hidden = approval is null ? [] : events.Where(part => part.Index.HasValue && part.ContentBlock is { Type: "tool_use" } block
            && (GatewayHostedTools.IsReserved(block.Name) || block.Name is { } name && hostedNames?.Contains(name) == true)).Select(part => part.Index!.Value).ToHashSet();
        static async IAsyncEnumerable<MessageStreamPart> Replay(IEnumerable<MessageStreamPart> parts)
        {
            await Task.CompletedTask;
            foreach (var part in parts) yield return part;
        }
        List<JsonElement> listings = [];
        foreach (var earlier in earlierMcp)
            await foreach (var part in MessageParts(call, Replay(earlier), stepStarted: true, listings: listings, mcpActivityOnly: true))
                yield return part;
        var visible = events.Where(part => part.Index is not { } index || !hidden.Contains(index));
        await foreach (var part in MessageParts(call, Replay(visible), stepStarted, listings, artifacts: artifacts, suppressProgramReplay: suppressProgramReplay,
            handoff: handoff, resolvedHostedCalls: resolved, resumable: resumable))
        {
            if (part is FinishUIPart && approval is not null)
                foreach (var approvalPart in approval) yield return approvalPart;
            yield return part;
        }
    }

    private static async IAsyncEnumerable<UIMessagePart> MessageParts(GatewayCall call, IAsyncEnumerable<MessageStreamPart> source,
        bool stepStarted = false, List<JsonElement>? listings = null, bool mcpActivityOnly = false,
        GatewayMessagesArtifacts.Turn? artifacts = null, bool observeArtifacts = false, bool suppressProgramReplay = false,
         GatewayHostedTools.AnthropicHandoff? handoff = null, IReadOnlySet<string?>? resolvedHostedCalls = null, bool clientAsync = false, bool resumable = false)
    {
        var blocks = new Dictionary<int, (MessageContentBlock Block, StringBuilder Arguments)>();
        var usage = new MessagesUsage();
        var id = "";
        string? upstreamModel = null;
        string? stop = null;
        MessagesStopDetails? stopDetails = null;
        HashSet<int> complete = [];
        long estimatedThinkingTokens = 0;
        MessagesContainer? container = null;
        var anthropic = call.ProviderId == AnthropicProvider.Id && !mcpActivityOnly;
        var octen = call.ProviderId == OctenProvider.Id;
        var metadata = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        listings ??= [];
        var parallel = call.ProviderId == Streaik.Providers.ParallelAI.ParallelProvider.Id;
        var linkup = call.ProviderId == Streaik.Providers.Linkup.LinkupProvider.Id;
        HashSet<string>? sourceUrls = parallel || linkup || call.ProviderId is "kraftonai" or "cohere" or "brave" or Streaik.Providers.JassieAI.JassieAIProvider.Id
            or Streaik.Providers.GreenPT.GreenPTProvider.Id or Streaik.Providers.VeniceProvider.Id ? new(StringComparer.Ordinal) : null;
        var braveActivity = call.ProviderId == "brave" ? new BraveActivity(call) : null;
        var googleActivity = call.ProviderId == "google" ? new GoogleHostedActivity() : null;
        var preserveNativeFields = call.Get<Streaik.Providers.INativeChatOptionsProvider>() is not null;
        string PartId(int index) => $"{id}/{index}";
        JsonElement WireBlock(MessageContentBlock block) => JsonSerializer.SerializeToElement(block, MessagesJson.Default);
        Dictionary<string, Dictionary<string, object>?> Meta(MessageContentBlock block)
        {
            var metadata = ToolMetadata(call.ProviderId, NativeBlock, WireBlock(block));
            if (call.ProviderId == "anthropic" && (CodeExecutionBlock(block) || AnthropicHostedSearch(block) || block.Type == "tool_search_tool_result"))
                metadata[call.ProviderId]!["model"] = call.Model;
            if (ChatCompletionsBridge.ReplaysToolMetadata(call.ProviderId) && block.AdditionalProperties?.ContainsKey(ChatCompletionsBridge.NativeToolItem) == true)
                metadata[call.ProviderId]!["model"] = call.Model;
            return metadata;
        }
        await foreach (var part in source.WithCancellation(call.Ct))
        {
            if (googleActivity is not null && part.Type == "ping"
                && part.AdditionalProperties?.GetValueOrDefault(GoogleGeminiProvider.InteractionHostedActivityKey) is { } googleFrame)
            {
                foreach (var card in googleActivity.Parts(id, googleFrame)) yield return card;
                continue;
            }
            if (call.ProviderId == "google" && part.Type == "ping"
                && part.AdditionalProperties?.GetValueOrDefault(GoogleGeminiProvider.InteractionMediaKey) is { ValueKind: JsonValueKind.Array } files)
            {
                foreach (var file in files.EnumerateArray())
                {
                    var mime = file.GetProperty("mediaType").GetString()!;
                    yield return new FileUIPart { MediaType = mime, Url = $"data:{mime};base64,{file.GetProperty("data").GetString()}" };
                }
                continue;
            }
            if (call.ProviderId == "ainvented" && part.Type == "ping"
                && part.AdditionalProperties?.GetValueOrDefault("ainvented") is { ValueKind: JsonValueKind.Object } ainvented)
            {
                var annotations = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                if (ainvented.TryGetProperty("context_truncation", out var truncation))
                    annotations["context_truncation"] = truncation;
                if (ainvented.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
                    && choices.GetArrayLength() > 0 && choices[0].ValueKind == JsonValueKind.Object
                    && choices[0].TryGetProperty("delta", out var nativeDelta) && nativeDelta.ValueKind == JsonValueKind.Object)
                {
                    if (nativeDelta.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
                        foreach (var image in images.EnumerateArray())
                            if (image.ValueKind == JsonValueKind.String && image.GetString() is { } url
                                && (ChatAttachments.IsLink(url) || ChatAttachments.InlineData(url, "image/png") is not null))
                                yield return new FileUIPart { MediaType = "image/png", Url = url };
                    if (nativeDelta.TryGetProperty("image_meta", out var imageMeta))
                        annotations["image_meta"] = imageMeta;
                    if (nativeDelta.TryGetProperty("task_results", out var results))
                        annotations["task_results"] = results;
                }
                if (annotations.Count != 0) yield return ProviderProgressPart(call.ProviderId, annotations);
                continue;
            }
            if (braveActivity is not null && part.Type == "ping"
                && part.AdditionalProperties?.GetValueOrDefault(BraveProvider.EventsKey) is { ValueKind: JsonValueKind.Array } braveEvents)
            {
                await foreach (var activity in braveActivity.PartsAsync(braveEvents)) yield return activity;
                continue;
            }
            if (parallel && part.Type == "ping"
                && part.AdditionalProperties?.GetValueOrDefault(Streaik.Providers.ParallelAI.ParallelProvider.ProgressKey) is { ValueKind: JsonValueKind.Object } progress)
            {
                yield return new DataUIPart { Type = "data-parallel-task-progress", Data = progress, Transient = true };
                continue;
            }
            if (linkup && part.Type == "ping"
                && part.AdditionalProperties?.GetValueOrDefault(Streaik.Providers.Linkup.LinkupProvider.ProgressKey) is { ValueKind: JsonValueKind.Object } job)
            {
                yield return new DataUIPart { Type = "data-linkup-research-task", Data = job, Transient = true };
                continue;
            }
            if (observeArtifacts) artifacts?.Observe(part);
            var index = part.Index ?? -1;
            var partId = PartId(index);
            if (part.Metadata is not null) foreach (var (key, value) in part.Metadata) metadata[key] = value;
            if (part.AdditionalProperties is { } additional)
                foreach (var (key, value) in additional)
                    if (key == "providerMetadata" || preserveNativeFields) metadata[key] = value;
            switch (part)
            {
                case { Type: "message_start", Message: { } message }:
                    id = message.Id ?? throw new IOException("Missing upstream message ID.");
                    upstreamModel = message.Model;
                    container = message.Container;
                    MessagesHistory.MergeUsage(usage, message.Usage);
                    if (message.AdditionalProperties is not null)
                        foreach (var (key, value) in message.AdditionalProperties) metadata[key] = value;
                    if (!stepStarted) yield return new StartStepUIPart();
                    break;
                case { Type: "content_block_start", ContentBlock: { } block }:
                    blocks.Add(index, (block, new StringBuilder()));
                    if (block.Type == "text")
                    {
                        yield return new TextStartUIMessageStreamPart { Id = partId };
                        if (!string.IsNullOrEmpty(block.Text)) yield return new TextDeltaUIMessageStreamPart { Id = partId, Delta = block.Text };
                    }
                    else if (block.Type is "thinking" or "redacted_thinking")
                    {
                        yield return new ReasoningStartUIPart { Id = partId };
                        if (!string.IsNullOrEmpty(block.Thinking)) yield return new ReasoningDeltaUIPart { Id = partId, Delta = block.Thinking };
                    }
                    else if (IsTool(block.Type))
                    {
                        if (resolvedHostedCalls?.Contains(block.Id) != true) yield return new ToolCallStreamingStartPart
                    { ToolCallId = block.Id!, ToolName = block.Name!, ProviderExecuted = block.Type != "tool_use", Dynamic = true };
                    }
                    else if (!resumable && block.Type != "mcp_tool_listing" && !(call.ProviderId == "google" && ChatCompletionsBridge.GoogleMediaKind(block.Type) is not null)
                        && !(call.ProviderId == HopscotchLabsProvider.Id && block.Type == "image")
                        && !IsServerResult(block.Type))
                        throw new IOException("Unsupported Messages content block for Vercel chat.");
                    break;
                case { Type: "content_block_delta", Delta: { } delta } when blocks.TryGetValue(index, out var current):
                    if (resumable && part.Replayed == true && (delta.Text is not null || !string.IsNullOrEmpty(delta.Thinking)))
                        yield return ProviderProgressPart(call.ProviderId, new { resumptionEvent = new { id = partId, replayed = true } });
                    if (anthropic && delta.Type == "thinking_delta" && part.Replayed != true && delta.EstimatedTokens is >= 0 and { } estimate)
                    {
                        estimatedThinkingTokens += estimate;
                        yield return ProviderProgressPart(call.ProviderId, new { estimatedThinkingTokens });
                    }
                    if (delta.Text is { } text)
                    {
                        if (anthropic) current.Block.Text += text;
                        if (!resumable || current.Block.Type == "text") yield return new TextDeltaUIMessageStreamPart { Id = partId, Delta = text };
                    }
                    if (delta.Thinking is { } thought && current.Block.Type == "thinking")
                    { current.Block.Thinking += thought; yield return new ReasoningDeltaUIPart { Id = partId, Delta = thought }; }
                    if (delta.Signature is { } signature) current.Block.Signature += signature;
                    if (octen && delta.AdditionalProperties?.GetValueOrDefault("thought_signature") is { ValueKind: JsonValueKind.String } thoughtSignature)
                        (current.Block.AdditionalProperties ??= [])["thought_signature"] = thoughtSignature;
                    if (delta.PartialJson is { } args && IsTool(current.Block.Type))
                    {
                        current.Arguments.Append(args);
                        if (resolvedHostedCalls?.Contains(current.Block.Id) != true)
                            yield return new ToolCallDeltaPart { ToolCallId = current.Block.Id!, InputTextDelta = args };
                    }
                    if (delta.Citation is { } citation)
                    {
                        (current.Block.Citations ??= []).Add(citation);
                        if (citation.Url is { } url && sourceUrls?.Add(url) == true)
                            yield return new SourceUIPart { SourceId = $"{id}/source/{sourceUrls.Count}", Url = url, Title = citation.Title,
                                ProviderMetadata = citation.AdditionalProperties?.GetValueOrDefault("brave") is { ValueKind: JsonValueKind.Object } raw
                                    ? new() { ["brave"] = new() { ["raw"] = raw } }
                                    : (parallel || call.ProviderId == Streaik.Providers.VeniceProvider.Id)
                                        && citation.AdditionalProperties?.GetValueOrDefault(call.ProviderId) is { ValueKind: JsonValueKind.Object } nativeSource
                                        ? new() { [call.ProviderId] = new() { ["raw"] = nativeSource } } : null };
                    }
                    break;
                case { Type: "content_block_stop" } when blocks.TryGetValue(index, out var completed):
                    var output = completed.Block;
                    if (part.Incomplete == true)
                    {
                        blocks.Remove(index);
                        if (resumable) yield return ProviderProgressPart(call.ProviderId, new { resumptionEvent = new { id = partId, incomplete = true } });
                        if (output.Type == "text") yield return new TextEndUIMessageStreamPart { Id = partId };
                        else if (output.Type is "thinking" or "redacted_thinking") yield return new ReasoningEndUIPart { Id = partId };
                        break;
                    }
                    complete.Add(index);
                    if (output.Type == "text") yield return new TextEndUIMessageStreamPart { Id = partId,
                        Citations = output.Citations?.Select(citation => JsonSerializer.SerializeToElement(citation, MessagesJson.Default)).ToList() };
                    else if (output.Type is "thinking" or "redacted_thinking") yield return new ReasoningEndUIPart { Id = partId,
                        ProviderMetadata = new() { [call.ProviderId] = new() { [NativeBlock] = WireBlock(output) } } };
                    else if ((call.ProviderId == "google" || call.ProviderId == HopscotchLabsProvider.Id && output.Type == "image")
                        && ChatCompletionsBridge.GoogleMediaKind(output.Type) is { } kind
                        && output is { Source: { Type: "base64", MediaType: { } mime, Data: { } data } })
                    {
                        var (name, title) = GoogleMediaTool(kind);
                        var mediaId = $"{partId}/{kind}";
                        var blob = new { type = "resource", resource = new { uri = $"streaik://{call.ProviderId}/{mediaId}", mimeType = mime, blob = data } };
                        yield return new ToolCallPart { ToolCallId = mediaId, ToolName = name, Title = title,
                            Input = new { }, Dynamic = true, ProviderExecuted = true,
                            ToolMetadata = new() { [HostedToolActivity.UiMetadataKey] = JsonSerializer.SerializeToElement(true) } };
                        yield return new ToolOutputAvailablePart { ToolCallId = mediaId, Dynamic = true, ProviderExecuted = true,
                            Output = new { content = new[] { kind == "image" ? (object)new { type = "image", mimeType = mime, data } : blob } } };
                    }
                    else if (IsTool(output.Type))
                    {
                        if (completed.Arguments.Length > 0) output.Input = MessagesHistory.ParseArguments(completed.Arguments.ToString());
                        if (resolvedHostedCalls?.Contains(output.Id) != true) yield return new ToolCallPart { ToolCallId = output.Id!, ToolName = output.Name!, Input = ToolInput(output.Input),
                            ProviderExecuted = output.Type != "tool_use", Dynamic = true,
                             ProviderMetadata = output.Type == "tool_use" && !octen && call.ProviderId != Streaik.Providers.OpusCode.OpusCodeProvider.Id
                                && !(ChatCompletionsBridge.ReplaysToolMetadata(call.ProviderId) && output.AdditionalProperties?.ContainsKey(ChatCompletionsBridge.NativeToolItem) == true)
                                && !(anthropic && ProgrammaticCall(output)) ? null : Meta(output) };
                    }
                    else if (IsServerResult(output.Type) && output.ToolUseId is { } toolId)
                    {
                        // The original tool part may be in a previous response or even a previous UI message.
                        if (anthropic && SandboxResult(output.Type)
                            && !blocks.Values.Any(entry => entry.Block is { Type: "server_tool_use", Id: { } parent } && parent == toolId))
                        {
                            toolId = partId;
                            yield return new ToolCallPart { ToolCallId = toolId, ToolName = AnthropicProvider.CodeExecutionName,
                                Input = new { }, ProviderExecuted = true, Dynamic = true };
                        }
                        var result = call.OpenAIAudioChat && OpenAIAudioBridge.IsReceipt(toolId)
                            && output.Content?.Text is { } audioResult ? JsonSerializer.Deserialize<JsonElement>(audioResult) : WireBlock(output);
                        yield return new ToolOutputAvailablePart { ToolCallId = toolId, Output = result,
                            ProviderExecuted = true, Dynamic = true, ProviderMetadata = Meta(output) };
                    }
                    else if (output.Type == "mcp_tool_listing") listings.Add(WireBlock(output));
                    break;
                case { Type: "message_delta" }:
                    stop = part.Delta?.StopReason ?? stop;
                    stopDetails = part.Delta?.StopDetails ?? stopDetails;
                    container = part.Delta?.Container ?? container;
                    MessagesHistory.MergeUsage(usage, part.Usage); break;
                case { Type: "message_stop" }:
                    if (mcpActivityOnly) yield break;
                    if (resumable) yield return ProviderProgressPart(call.ProviderId, new { resumptionEvent = new
                    {
                        stop_reason = stop, stop_details = stopDetails, container, usage,
                        content = blocks.Where(entry => complete.Contains(entry.Key)).OrderBy(entry => entry.Key).Select(entry => WireBlock(entry.Value.Block)).ToArray()
                    } });
                    if (clientAsync && stop is "tool_use" or "end_turn")
                        yield return AsyncCapture(blocks.OrderBy(entry => entry.Key).Select(entry => (object)WireBlock(entry.Value.Block)).ToArray(), stop);
                    if (anthropic && (handoff is not null || !suppressProgramReplay && blocks.Values.Any(entry => CodeExecutionBlock(entry.Block))))
                    {
                        var replay = SealAnthropicStep(call, new AnthropicStep(call.Model, id, stop, container,
                            blocks.OrderBy(entry => entry.Key).Select(entry => entry.Value.Block).ToList(), handoff));
                        var replayId = $"{id}/anthropic-messages";
                        yield return new ReasoningStartUIPart { Id = replayId };
                        yield return new ReasoningEndUIPart { Id = replayId, ProviderMetadata = new()
                            { [AnthropicProvider.Id] = new() { [NativeMessagesStep] = JsonSerializer.SerializeToElement(replay, Web) } } };
                    }
                    if (artifacts is not null)
                        await foreach (var artifact in artifacts.DownloadAsync())
                            foreach (var downloadPart in artifact.ToVercel()) yield return downloadPart;
                    var googleReplay = part.AdditionalProperties?.GetValueOrDefault(GoogleGeminiProvider.InteractionReplayKey)
                        ?? MediaHttp.Property(MediaHttp.Property(part.Metadata?.GetValueOrDefault(call.ProviderId) ?? default, "raw"), GoogleGeminiProvider.InteractionReplayKey);
                    if ((call.ProviderId is "google" or RendergridProvider.Id or LinkeAIProvider.Id || call.OpenCodeModel?.ChatApi == "generate-content")
                        && googleReplay is { ValueKind: JsonValueKind.Object } snapshot)
                    {
                        // A metadata-only reasoning part survives browser round-trips without displaying the signature.
                        var replayId = $"{id}/google-interactions-replay";
                        yield return new ReasoningStartUIPart { Id = replayId };
                        yield return new ReasoningEndUIPart { Id = replayId, ProviderMetadata = new()
                            { [call.ProviderId] = new() { [GoogleGeminiProvider.InteractionReplayKey] = snapshot } } };
                    }
                    if (listings.Count != 0) yield return new MessageMetadataUIPart { MessageMetadata = new() { [McpListingsMetadata] = listings } };
                    if ((call.ProviderId is LinkeAIProvider.Id or FabrykaProvider.Id or FaurInferProvider.Id
                        or WaibeeProvider.Id or WayMoreProvider.Id or ShisaAIProvider.Id
                        or PowerspringProvider.Id or HackrouterProvider.Id or HopscotchLabsProvider.Id
                        or NRouterProvider.Id or LowRouterProvider.Id or AuroraProvider.Id or SoniloProvider.Id
                        or WebvinesProvider.Id or ViaProvider.Id or MorseProvider.Id
                        or LuxiaProvider.Id or NamuProvider.Id
                        or OndeInferenceProvider.Id or OlguProvider.Id
                        or ZetaProvider.Id or DjeliaProvider.Id or "paxalabs" or "perceptron" or "plamo" or NeuralwattProvider.Id or Streaik.Providers.Interfaze.InterfazeProvider.Id
                        or Streaik.Providers.Jina.JinaProvider.Id
                        or OpenCodeConsoleProvider.Id or OpenCodeGoProvider.Id or RendergridProvider.Id
                        or Streaik.Providers.Loynd.LoyndProvider.Id or Streaik.Providers.OpusCode.OpusCodeProvider.Id
                        || ChatAttachments.IsMunitoOcr(call) || ChatAttachments.IsDocumentOnlyOcr(call))
                        && part.Metadata?.ContainsKey(call.ProviderId) == true)
                    {
                        var scoped = metadata[call.ProviderId];
                        metadata.Remove(call.ProviderId);
                        if (call.ProviderId == Streaik.Providers.Loynd.LoyndProvider.Id && scoped.ValueKind == JsonValueKind.Object)
                        {
                            var headers = GatewayHeaders.LoyndResponseHeaders.Where(call.Context.Response.Headers.ContainsKey)
                                .ToDictionary(name => name, name => call.Context.Response.Headers[name].ToString());
                            if (headers.Count > 0)
                            {
                                var loynd = scoped.Deserialize<Dictionary<string, JsonElement>>(Web)!;
                                loynd["headers"] = JsonSerializer.SerializeToElement(headers, Web);
                                scoped = JsonSerializer.SerializeToElement(loynd, Web);
                            }
                        }
                        metadata["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [call.ProviderId] = scoped }, Web);
                        if (linkup && scoped.TryGetProperty("output", out var researchOutput)
                            && !(researchOutput.ValueKind == JsonValueKind.Object && researchOutput.TryGetProperty("answer", out _) && researchOutput.TryGetProperty("sources", out _)))
                            yield return new DataUIPart { Type = "data-linkup.structured-output", Data = researchOutput };
                        if (ChatAttachments.IsMunitoOcr(call) || ChatAttachments.IsDocumentOnlyOcr(call))
                            foreach (var card in OcrCards(call, scoped)) yield return card;
                        if (call.ProviderId == NamuProvider.Id && MediaHttp.String(scoped, "audio") is { Length: > 0 } wav)
                            yield return new FileUIPart { MediaType = "audio/wav", Url = $"data:audio/wav;base64,{wav}" };
                    }
                    var reportedCost = call.ProviderId is NeuralwattProvider.Id or CheaperInferenceProvider.Id or Streaik.Providers.Veralens.VeralensProvider.Id or InferenceAPIsProvider.Id or AltareProvider.Id
                        or WaibeeProvider.Id or WayMoreProvider.Id
                        or HackrouterProvider.Id or HopscotchLabsProvider.Id
                        or NRouterProvider.Id or LowRouterProvider.Id or AuroraProvider.Id or SoniloProvider.Id
                        or ViaProvider.Id or MorseProvider.Id
                        or OpenCodeConsoleProvider.Id or OpenCodeGoProvider.Id or RendergridProvider.Id
                        || ChatAttachments.IsCohereParse(call) || call.ProviderId == "evalmatch" || call.UsesProviderAudioPricing
                        ? GatewayPricing.Cost(part.Metadata) : null;
                    if (reportedCost is not null) metadata.Remove("gateway");
                    // Chat totals include cache reads and writes. Price the original counters, not the Messages projection.
                    object? billingUsage = usage;
                    if (call.ProviderId is WaibeeProvider.Id or WayMoreProvider.Id)
                    {
                        var nativeUsage = MediaHttp.Property(part.Metadata?.GetValueOrDefault(call.ProviderId) ?? default, "usage");
                        billingUsage = nativeUsage.ValueKind == JsonValueKind.Object ? nativeUsage.Deserialize<ChatCompletionUsage>(Web) : null;
                    }
                    yield return Finish(call, stop switch { "tool_use" => "tool-calls", "max_tokens" or "model_context_window_exceeded" => "length",
                        "refusal" => "content-filter", "pause_turn" or "server_timeout" => "other", "schema_enforcement_failed" => "error", _ => "stop" }, MessagesHistory.TotalInput(usage), usage.OutputTokens,
                        call.ProviderId, JsonSerializer.SerializeToElement(usage, MessagesJson.Default), metadata,
                        cost: reportedCost ?? await GatewayPricing.EstimateAsync(call, upstreamModel, billingUsage), upstreamModel: upstreamModel);
                    yield break;
                case { Type: "error" }: throw new UpstreamStreamException(part.Error?.Message);
            }
        }
        throw new IOException("Messages ended without message_stop.");
    }

    private static bool IsTool(string type) => type is "tool_use" or "server_tool_use" or "mcp_tool_use";

    private static JsonElement GoogleSnapshot(ReasoningUIPart part, string providerId)
    {
        if (part.ProviderMetadata?.GetValueOrDefault(providerId) is JsonElement { ValueKind: JsonValueKind.Object } provider
            && provider.TryGetProperty(GoogleGeminiProvider.InteractionReplayKey, out var snapshot)) return snapshot;
        if (providerId != "google") return default;
        // The Responses SDK stores opaque reasoning in its own metadata namespace.
        return part.ProviderMetadata?.GetValueOrDefault("openai") is JsonElement { ValueKind: JsonValueKind.Object } responses
            && responses.TryGetProperty("reasoningEncryptedContent", out var encrypted) && encrypted.ValueKind == JsonValueKind.String
            ? ProtocolAdapters.ReadGoogleResponsesReplay(encrypted.GetString()) ?? default : default;
    }

    private static (string Name, string Title) GoogleMediaTool(string kind) => kind switch
    {
        "image" => ("image_generation", "Generate image"),
        "audio" => ("audio_generation", "Generate audio"),
        "video" => ("video_generation", "Generate video"),
        _ => ("document_generation", "Generate document")
    };

    private static string? GoogleMediaCardKind(ToolInvocationPart tool) => ToolName(tool) switch
    {
        "image_generation" => "image", "audio_generation" => "audio", "video_generation" => "video", "document_generation" => "document", _ => null
    };

    private static bool IsGoogleReplayMediaCard(ToolInvocationPart tool) => tool is { ProviderExecuted: true, Approval: null }
        && GoogleMediaCardKind(tool) is { } kind && tool.ToolCallId.EndsWith("/" + kind, StringComparison.Ordinal)
        && tool.ToolMetadata?.GetValueOrDefault(HostedToolActivity.UiMetadataKey).ValueKind == JsonValueKind.True;

    private static MessageContentBlock ReadGoogleMediaCard(ToolInvocationPart tool)
    {
        var kind = GoogleMediaCardKind(tool)!;
        if (tool is { State: "output-available", Preliminary: not true, Output: JsonElement { ValueKind: JsonValueKind.Object } output }
            && output.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array && content.GetArrayLength() == 1)
        {
            var block = content[0];
            if (kind == "image" && StringField(block, "type") == "image")
                return ToBlock(block, "data");
            if (kind != "image" && StringField(block, "type") == "resource" && block.TryGetProperty("resource", out var resource))
                return ToBlock(resource, "blob");
        }
        throw new ContractException("Invalid Google generated media history.", 422);

        MessageContentBlock ToBlock(JsonElement block, string dataField) => StringField(block, "mimeType") is { Length: > 0 } mime
            && StringField(block, dataField) is { Length: > 0 } data
            ? new() { Type = kind == "image" ? "image" : ChatCompletionsBridge.GoogleMediaBlockPrefix + kind,
                Source = new() { Type = "base64", MediaType = mime, Data = data } }
            : throw new ContractException("Invalid Google generated media history.", 422);
    }

    private static bool AnthropicHostedSearch(MessageContentBlock block) => block.Type == "server_tool_use"
        && block.Name is "tool_search_tool_regex" or "tool_search_tool_bm25";
    private static bool IsServerResult(string type) => type != "tool_result" && type.EndsWith("_tool_result", StringComparison.Ordinal);
}
