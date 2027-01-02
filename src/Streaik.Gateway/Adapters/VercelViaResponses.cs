using System.Text.Json;
using Streaik.Providers.OrqAgentRuntime;
using Streaik.Providers.Dowse;
using Streaik.Providers.ClicheFactory;
using Streaik.Providers.Exa;
using Streaik.Providers.Twigg;
using Streaik.Providers.WebCrawlerAPI;
using Streaik.Providers.WebsearchAPI;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Providers.OpenAI;
using Streaik.Providers.SproutsData;
using Streaik.Providers.Upivia;
using Streaik.Responses;
using Streaik.Providers.TinyFish;
using Streaik.Providers.VibeKit;
using Streaik.Providers.Viktor;
using Streaik.Responses.Streaming;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string EncryptedReasoningInclude = "reasoning.encrypted_content";

    private static bool ReplaysNativeFunctionItems(string provider)
        => provider is QuiverAIProvider.Id or TrustedRouterProvider.Id or OllamaProvider.Id or "indierouter" or "openlimits";

    private static async Task<ResponseRequest> ResponseRequestFromAsync(GatewayCall call, ChatRequest request,
        HostedToolDefinition[]? hosted = null, McpToolDefinition[]? providerMcp = null,
        IReadOnlyDictionary<string, HostedMcpChatApproval.Result>? hostedReplay = null, bool extraction = false)
    {
        var nativeOptions = call.Get<INativeChatOptionsProvider>() is not null;
        var quiver = call.ProviderId == QuiverAIProvider.Id;
        var orq = call.ProviderId == OrqAgentRuntimeProvider.Id;
        var optionalReasoningInclude = quiver || orq || call.ProviderId is TrustedRouterProvider.Id or ViktorProvider.Id or VibeKitProvider.Id or TinyFishProvider.Id or "indierouter"
            or "openlimits" or Streaik.Providers.Abliteration.AbliterationProvider.Id;
        var rawReasoning = Option(request, call.ProviderId, "reasoning", ignoreCase: nativeOptions);
        var persistent = call.ProviderId == "openai" && HasPersistentReasoning(rawReasoning ?? default);
        // The outgoing options and replay checks must use the same include setting.
        var rawInclude = Option(request, call.ProviderId, "include", ignoreCase: call.ProviderId == "openai");
        List<string>? include = rawInclude is { ValueKind: JsonValueKind.Array } value
            ? ReadNativeOption<List<string>>(value, ResponseJson.Default, "include") ?? []
            : optionalReasoningInclude || call.ProviderId == "openai" && rawInclude is not null ? null : [EncryptedReasoningInclude];
        var includeEncryptedReasoning = include?.Contains(EncryptedReasoningInclude, StringComparer.Ordinal) == true;
        var clientWait = HasClientWait(call, request);
        if (!optionalReasoningInclude && (call.ProviderId != "openai" || clientWait) && !includeEncryptedReasoning)
        {
            (include ??= []).Add(EncryptedReasoningInclude);
            includeEncryptedReasoning = true;
        }
        var tools = ResponseTools(request, call.ProviderId);
        if (quiver && tools.Any(tool => tool.Type != "function"))
            throw new ContractException("Use native Responses for QuiverAI custom tools.", 422);
        if (providerMcp is { Length: > 0 }) GatewayHostedTools.AddProviderTools(tools, providerMcp);
        if (call.ProviderId == "openai" && tools.Any(tool => tool.Type == "video_read") && !includeEncryptedReasoning)
        {
            (include ??= []).Add(EncryptedReasoningInclude);
            includeEncryptedReasoning = true;
        }
        var hostedClientSearch = GatewayHostedTools.UsesHostedClientSearch(call, tools, hosted);
        var clientSearch = call.ProviderId == "openai" && tools.Any(GatewayHostedTools.IsClientSearch);
        var input = new List<ResponseInputItem>();
        var checkpoints = new HashSet<ResponseInputItem>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        HashSet<ResponseContentPart>? nativeAttachments = null;
        var protectedContainers = GatewayContainerArtifacts.Enabled(call);
        string? containerToken = null, containerId = null;
        void ReplayInterpreter(ToolInvocationPart tool, ResponseCodeInterpreterCallItem item)
        {
            if (tool is not { ProviderExecuted: true, State: "output-available", Approval: null } || tool.Preliminary == true
                || (tool.ToolName ?? (tool.Type == "tool-code_interpreter" ? CodeInterpreterTool : null)) != CodeInterpreterTool
                || item is not { Status: "completed", Id: { Length: > 0 } id } || id != tool.ToolCallId || seen.Contains(id)) return;
            if (protectedContainers)
            {
                var token = tool.ResultProviderMetadata?.GetValueOrDefault(call.ProviderId)?.GetValueOrDefault(GatewayContainerArtifacts.ReplayKey)
                    ?? tool.CallProviderMetadata?.GetValueOrDefault(call.ProviderId)?.GetValueOrDefault(GatewayContainerArtifacts.ReplayKey);
                if (token is not JsonElement { ValueKind: JsonValueKind.String } signed) return;
                containerToken = signed.GetString();
                containerId = item.ContainerId;
            }
            seen.Add(id);
            input.Add(item);
        }
        // CAMBAI translates the last user turn rather than sending conversation history to the translation API.
        var translation = call.ProviderId == "cambai";
        var vlmAgent = call.ProviderId == Streaik.Providers.VLMRun.VLMRunProvider.Id && Streaik.Providers.VLMRun.VLMRunProvider.IsAgent(call.NativeModel);
        var webTask = ProtocolAdapters.IsWebTaskProvider(call.ProviderId)
            || call.ProviderId == ExaProvider.Id && ExaProvider.IsContentsModel(call.NativeModel);
        var messages = translation || call.ProviderId == JigsawStackProvider.Id
            ? request.Messages.Where(message => message.Role == Role.user).TakeLast(1) : request.Messages;
        if (vlmAgent)
            messages = request.Messages.Where(message => message.Role == Role.system)
                .Concat(request.Messages.Where(message => message.Role == Role.user).TakeLast(1));
        var latestChatUser = call.ProviderId == OpenAIProvider.Id ? request.Messages.LastOrDefault(message => message.Role == Role.user) : null;
        ResponseInputMessage? latestUser = null;
        var multiAgent = OpenAIMultiAgent(call, request);
        var asyncReplay = clientWait ? new AsyncReplay(call, "responses") : null;
        IEnumerable<List<UIMessagePart>> ReplaySteps(UIMessage message)
        {
            if (asyncReplay?.TryAppend(message, input) == true) return [];
            // A UI message can contain multiple Responses turns. Flush a step's client results
            // before replaying the later assistant output that was generated from those results.
            return message.Role == Role.assistant ? ResponseSteps(message.Parts) : [message.Parts];
        }
        foreach (var message in messages)
        foreach (var step in ReplaySteps(message))
        {
            var (snapshot, automaticCompaction) = call.ProviderId == "openai" && message.Role == Role.assistant ? ReadOpenAIHistory(step, call.Model) : ([], false);
            if (!multiAgent && snapshot.Any(NeedsOpenAIMultiAgent)) snapshot = [];
            var replayedFunctions = AppendOpenAIHistory(call, snapshot, step, input, seen, tools, includeEncryptedReasoning, hostedClientSearch, tool =>
            {
                if ((Replay<ResponseInputItem>(tool.ResultProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default)
                    ?? Replay<ResponseInputItem>(tool.CallProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default)) is ResponseCodeInterpreterCallItem interpreter)
                    ReplayInterpreter(tool, interpreter);
            }, automaticCompaction ? checkpoints : null);
            var replayedText = snapshot.Any(item => StringField(item, "type") == "message" && StringField(item, "role") == "assistant"
                && !IsSubagent(item) && ReplayOpenAIMessage(item));
            var results = new List<ResponseInputItem>();
            var userParts = new List<ResponseContentPart>();
            foreach (var part in step)
            {
                if (translation && part is not TextUIPart) continue;
                switch (part)
                {
                    case TextUIPart text when message.Role == Role.user:
                        userParts.Add(new InputTextPart(text.Text));
                        break;
                    case TextUIPart text:
                        if (replayedText) break;
                        if (message.Role == Role.assistant && ReplayPart<ResponseInputItem>(text.ProviderMetadata,
                            call.ProviderId, NativeItem, ResponseJson.Default) is ResponseInputMessage { Role: ResponseRole.Assistant, Id: { } id, Agent: null } native)
                        {
                            if (seen.Add(id)) input.Add(native);
                        }
                        else input.Add(ProtocolAdapters.ResponseTextMessage(message.Role switch
                            { Role.assistant => ResponseRole.Assistant, Role.system => ResponseRole.System, _ => ResponseRole.User }, text.Text));
                        break;
                    case ReasoningUIPart thought when message.Role == Role.assistant:
                        if (snapshot.Length > 0) break;
                        if ((includeEncryptedReasoning || orq) && ReplayPart<ResponseInputItem>(thought.ProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default)
                            is ResponseReasoningItem { Id: { } thoughtId, Agent: null } nativeReasoning
                            && (nativeReasoning.EncryptedContent is not null || orq && nativeReasoning.AdditionalProperties?.ContainsKey(call.ProviderId) == true)
                            && seen.Add(thoughtId)) input.Add(nativeReasoning);
                        break;
                    case ToolInvocationPart tool when ProviderMcpApproval.IsApproval(tool):
                        if (message.Role != Role.assistant) throw new ContractException("Invalid provider MCP approval.", 403);
                        // A decision belongs only to the active assistant turn, not ordinary conversation history.
                        if (ReferenceEquals(message, request.Messages.LastOrDefault()) && seen.Add(tool.ToolCallId))
                            input.AddRange(ProviderMcpApproval.Resolve(call, request, providerMcp, tool));
                        break;
                    case ToolInvocationPart tool when HostedMcpChatApproval.IsContinuation(tool):
                        if (hostedReplay?.GetValueOrDefault(tool.ToolCallId) is { } completed) input.AddRange(completed.Items);
                        break;
                    case ToolInvocationPart tool when UpstreamMcpReview.IsReview(tool):
                        if (message.Role != Role.assistant || !seen.Add(tool.ToolCallId)
                            || call.Context.RequestServices.GetService<HostedToolsEnabled>() is null)
                            throw new ContractException("Invalid converted MCP result review.", 403);
                        input.AddRange(UpstreamMcpReview.Resolve(call, request, tools, tool, hosted));
                        break;
                    case ToolInvocationPart { ProviderExecuted: true } tool when message.Role == Role.assistant:
                        if (GatewayVideoUploads.IsReceipt(tool)) break;
                        if (call.ProviderId == ParelProvider.Id && ToolName(tool) == ParelProvider.SessionTool
                            && tool.ToolCallId.StartsWith(ParelProvider.ReceiptPrefix, StringComparison.Ordinal))
                        {
                            if (tool is { State: "output-available", Approval: null, Preliminary: not true } && seen.Add(tool.ToolCallId))
                                input.Add(new ResponseMcpCallItem { Id = tool.ToolCallId, Name = ParelProvider.SessionTool,
                                    ServerLabel = call.ProviderId, Status = "completed", Arguments = "{}",
                                    Output = JsonSerializer.SerializeToElement(tool.Output, ResponseJson.Default) });
                            break;
                        }
                        if ((call.ProviderId == BrowserUseProvider.Id && ToolName(tool) == BrowserUseProvider.SessionTool
                                && tool.ToolCallId.StartsWith(BrowserUseProvider.ReceiptPrefix, StringComparison.Ordinal)
                            || call.ProviderId == CodebaseProvider.Id && ToolName(tool) == CodebaseProvider.ReceiptTool
                                && tool.ToolCallId.StartsWith(CodebaseProvider.ReceiptPrefix, StringComparison.Ordinal)
                            || call.ProviderId == UpiviaProvider.Id && ToolName(tool) == UpiviaProvider.SessionTool
                                && tool.ToolCallId.StartsWith(UpiviaProvider.ReceiptPrefix, StringComparison.Ordinal)
                            || ProtocolAdapters.IsPortedSessionReceipt(call.ProviderId, ToolName(tool), tool.ToolCallId))
                            && tool is { State: "output-available", Approval: null, Preliminary: not true }
                            && seen.Add(tool.ToolCallId))
                        {
                            // Use the returned result, not the replay metadata snapshot. Its receipt is checked by the provider.
                            input.Add(new ResponseMcpCallItem { Id = tool.ToolCallId, Name = ToolName(tool),
                                ServerLabel = call.ProviderId, Status = "completed", Arguments = "{}",
                                Output = JsonSerializer.SerializeToElement(tool.Output, ResponseJson.Default) });
                            break;
                        }
                        if (NativeMcpApprovals.IsHostedHistoryId(tool.ToolCallId))
                        {
                            AppendHostedMcp(call, tool, input, seen, message.Parts);
                            break;
                        }
                        if (IsOpenAIHostedTool(tool)) break; // The ordered native history already owns this projection.
                        if (call.ProviderId == "openai" && IsShellTool(tool))
                        {
                            if (ReadShellHistory(tool) is { } shell && !seen.Contains(shell.Call.Id!) && !seen.Contains(shell.Output.Id!))
                            {
                                seen.Add(shell.Call.Id!);
                                seen.Add(shell.Output.Id!);
                                input.Add(shell.Call);
                                input.Add(shell.Output);
                            }
                            break;
                        }
                        if (call.ProviderId == "openai" && (tool.ToolName == "tool_search" || tool.Type == "tool-tool_search"))
                        {
                            var searchCall = Replay<ResponseInputItem>(tool.CallProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default);
                            var searchOutput = Replay<ResponseInputItem>(tool.ResultProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default);
                            if (tool.State == "output-available"
                                && searchCall is ResponseToolSearchCallItem { Id: { Length: > 0 } callItemId, Execution: "server", Status: "completed" } search
                                && searchOutput is ResponseToolSearchOutputItem { Id: { Length: > 0 } outputItemId, Execution: "server", Status: "completed" } outputItem
                                && tool.ToolCallId == (search.CallId ?? callItemId) && search.CallId == outputItem.CallId
                                && callItemId != outputItemId && !seen.Contains(callItemId) && !seen.Contains(outputItemId))
                            {
                                seen.Add(callItemId);
                                seen.Add(outputItemId);
                                input.Add(search);
                                input.Add(outputItem);
                            }
                            break;
                        }
                        var item = Replay<ResponseInputItem>(tool.ResultProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default)
                            ?? Replay<ResponseInputItem>(tool.CallProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default);
                        if (item is ResponseCodeInterpreterCallItem interpreter)
                        {
                            ReplayInterpreter(tool, interpreter);
                            break;
                        }
                        if (item is not null && ProviderTool(item) is ({ } nativeId, var _, true) && nativeId == tool.ToolCallId && seen.Add(nativeId))
                            input.Add(item);
                        else if (item is ResponseMcpCallItem { Id: { } mcpId, ServerLabel: { } serverLabel } mcp && mcpId == tool.ToolCallId
                            && (providerMcp?.Any(server => server.ServerLabel == serverLabel) == true
                                || IsAgentReceipt(call.ProviderId, mcp, serverLabel, mcpId)) && seen.Add(mcpId))
                            input.Add(mcp);
                        break;
                    case FileUIPart file when message.Role == Role.user:
                        ResponseContentPart attachment;
                        if (extraction && file.ProviderReference?.GetValueOrDefault(call.ProviderId) is { } fileId)
                        {
                            attachment = ChatAttachments.IsImage(file.MediaType) ? new InputImagePart { FileId = fileId }
                                : new InputFilePart { FileId = fileId };
                            (nativeAttachments ??= new(ReferenceEqualityComparer.Instance)).Add(attachment);
                        }
                        else if (call.ProviderId == "openai" && file.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                            && file.ProviderReference?.GetValueOrDefault("openai") is { Length: > 0 and <= 256 } videoReference)
                        {
                            attachment = videoReference.StartsWith("file-", StringComparison.Ordinal)
                                ? new InputVideoReferencePart { Execution = "server", FileId = videoReference }
                                : new InputVideoReferencePart { Execution = "client", VideoId = videoReference };
                        }
                        else if ((vlmAgent || call.ProviderId == RushProvider.Id) && file.ProviderReference?.GetValueOrDefault(call.ProviderId) is { Length: > 0 } vlmFile)
                            attachment = new InputFilePart { FileId = vlmFile };
                        else if (file.ProviderReference is { Count: > 0 })
                        {
                            if (!protectedContainers || !file.ProviderReference.TryGetValue(call.ProviderId, out var reference))
                                throw new ContractException("This file reference belongs to a different provider.", 422);
                            attachment = await GatewayContainerArtifacts.ReplayFileAsync(call, reference);
                            // Artifacts reopened as model inputs are not new container uploads.
                            (nativeAttachments ??= new(ReferenceEqualityComparer.Instance)).Add(attachment);
                        }
                        else if (webTask && ChatAttachments.IsLink(file.Url))
                            attachment = new InputFilePart { FileUrl = file.Url, Filename = file.Filename };
                        else if (call.ProviderId == SciSpaceProvider.Id && (ChatAttachments.IsLink(file.Url) || ChatAttachments.InlineData(file.Url, file.MediaType) is not null))
                            attachment = ChatAttachments.IsLink(file.Url) ? new InputFilePart { FileUrl = file.Url, Filename = file.Filename }
                                : new InputFilePart { FileData = file.Url, Filename = file.Filename };
                        else if (call.ProviderId == M8tesProvider.Id)
                            attachment = new InputFilePart { FileData = ChatAttachments.InlineData(file.Url, file.MediaType) is not null
                                ? file.Url : throw ChatAttachments.Unsupported(), Filename = file.Filename };
                        else if (call.ProviderId is EverrunsProvider.Id or RushProvider.Id && (ChatAttachments.IsLink(file.Url) || ChatAttachments.InlineData(file.Url, file.MediaType) is not null))
                            attachment = ChatAttachments.IsImage(file.MediaType) ? new InputImagePart { ImageUrl = file.Url }
                                : ChatAttachments.IsLink(file.Url) ? new InputFilePart { FileUrl = file.Url, Filename = file.Filename }
                                : new InputFilePart { FileData = file.Url, Filename = file.Filename };
                        else if (vlmAgent && ChatAttachments.IsLink(file.Url))
                            attachment = ChatAttachments.IsImage(file.MediaType) ? new InputImagePart { ImageUrl = file.Url }
                                : ChatAttachments.IsAudio(file.MediaType) ? new InputAudioPart { AudioUrl = file.Url }
                                : new InputFilePart { FileUrl = file.Url, Filename = file.Filename };
                        else if (ChatAttachments.IsLink(file.Url))
                            attachment = call.ProviderId is EphoProvider.Id or AgentSkyProvider.Id or BrowserUseProvider.Id or "agentcontainer" or Streaik.Providers.NaceAI.NaceAIProvider.Id || call.ProviderId == WriterProvider.Id && WriterProvider.IsAgent(call.NativeModel)
                                || call.ProviderId is DowseProvider.Id or ClicheFactoryProvider.Id or TwiggProvider.Id
                                || call.ProviderId == UpstageProvider.Id && UpstageProvider.IsDocumentParseModel(call.NativeModel)
                                ? new InputFilePart { FileUrl = file.Url, Filename = file.Filename }
                                : ChatAttachments.IsImage(file.MediaType) ? new InputImagePart { ImageUrl = file.Url }
                                : file.MediaType == "application/pdf" ? new InputFilePart { FileUrl = file.Url }
                                : new InputTextPart(ChatAttachments.LinkText(file.Url));
                        else if (ChatAttachments.InlineData(file.Url, file.MediaType) is not null)
                            attachment = call.ProviderId is TwiggProvider.Id or ClicheFactoryProvider.Id ? new InputFilePart { FileData = file.Url, Filename = file.Filename }
                                : ChatAttachments.IsAudio(file.MediaType) ? new InputAudioPart { AudioUrl = file.Url }
                                : ChatAttachments.IsImage(file.MediaType) && call.ProviderId is not (Agent37Provider.Id or AgentSkyProvider.Id or Streaik.Providers.BaguetteBot.BaguetteBotProvider.Id or WriterProvider.Id or BrowserUseProvider.Id or Streaik.Providers.CamelAI.CamelAIProvider.Id) ? new InputImagePart { ImageUrl = file.Url }
                                : new InputFilePart { FileData = file.Url, Filename = file.Filename ?? "attachment" };
                        else throw ChatAttachments.Unsupported();
                        userParts.Add(attachment);
                        break;
                    case FileUIPart when message.Role == Role.assistant: break;
                    case ToolInvocationPart tool when message.Role == Role.assistant:
                        if (call.ProviderId == "openai" && ToolName(tool) is ("video_metadata_call" or "video_read_call"))
                        {
                            if (Replay<ResponseInputItem>(tool.CallProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default)
                                is not ResponseVideoCallItem video || !ClientVideoCall(video) || video.CallId != tool.ToolCallId
                                || video.Type != ToolName(tool) || tool.State != "output-available" || tool.Approval is not null
                                || ToolInput(tool.Output) is not { ValueKind: JsonValueKind.Object or JsonValueKind.String } returned)
                                throw new ContractException("Invalid OpenAI client video call history.");
                            video.Execution = "client";
                            if (seen.Add(video.Id!)) input.Add(video);
                            ResponseVideoOutputItem result = video is ResponseVideoMetadataCallItem
                                ? new ResponseVideoMetadataCallOutputItem()
                                : new ResponseVideoReadCallOutputItem { Status = "completed" };
                            result.Execution = "client";
                            result.CallId = video.CallId;
                            result.Output = returned;
                            results.Add(result);
                            break;
                        }
                        if (hosted is { Length: > 0 } && GatewayHostedTools.IsReserved(ToolName(tool)))
                            throw new ContractException("Hosted function history must be generated by the gateway.");
                        var (output, failed) = ClientToolResult(tool);
                        if (call.ProviderId is Streaik.Providers.Hyperresearch.HyperresearchProvider.Id or OmnaraProvider.Id or EverrunsProvider.Id
                            && ToolName(tool) == EchoProvider.InputRequiredTool && tool.Approval?.Approved == false)
                            output = """{"action":"decline"}""";
                        if (call.ProviderId == "openai" && ToolName(tool) == "apply_patch"
                            && Replay<ResponseInputItem>(tool.CallProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default) is ResponseApplyPatchCallItem patch)
                        {
                            if (!tools.Any(definition => definition.Type == "apply_patch")) break;
                            if (patch is not { Id.Length: > 0, Status: "completed", Operation: not null } || patch.CallId != tool.ToolCallId
                                || !JsonElement.DeepEquals(ToolInput(tool.Input), ToolInput(ApplyPatchInput(patch))))
                                throw new ContractException("Invalid Apply Patch call history.");
                            if (seen.Add(patch.Id))
                            {
                                input.Add(patch);
                                results.Add(ApplyPatchResult(tool, patch, output));
                            }
                            break;
                        }
                        if (call.ProviderId == "openai" && ToolName(tool) == "tool_search"
                            && Replay<ResponseInputItem>(tool.CallProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default)
                                is ResponseToolSearchCallItem { Id: { Length: > 0 } searchId, Execution: "client", Status: "completed", CallId: { Length: > 0 } searchHandle } clientCall
                            && searchHandle == tool.ToolCallId)
                        {
                            if (seen.Add(searchId))
                            {
                                input.Add(clientCall);
                                input.Add(new ResponseToolSearchOutputItem { Execution = "client", Status = "completed", CallId = searchHandle,
                                    Tools = tool.Approval?.Approved == true && tool.State != "output-error" ? SelectedSearchTools(tools, output) : [] });
                            }
                            break;
                        }
                        if (!replayedFunctions.TryGetValue(tool.ToolCallId, out var caller))
                        {
                            var function = new ResponseFunctionCallItem { CallId = tool.ToolCallId, Name = ToolName(tool),
                                Namespace = tool.ToolMetadata?.TryGetValue("namespace", out var space) == true && space.ValueKind == JsonValueKind.String
                                    ? space.GetString() : null, Arguments = ToolInput(tool.Input).GetRawText() };
                            var callMetadata = tool.CallProviderMetadata?.GetValueOrDefault(call.ProviderId);
                            if (ReplaysNativeFunctionItems(call.ProviderId)
                                && callMetadata?.GetValueOrDefault("model") is JsonElement { ValueKind: JsonValueKind.String } scope && scope.ValueEquals(call.Model)
                                && Replay<ResponseInputItem>(tool.CallProviderMetadata, call.ProviderId, NativeItem, ResponseJson.Default)
                                    is ResponseFunctionCallItem { Id.Length: > 0 } saved
                                && saved.CallId == function.CallId && saved.Name == function.Name && saved.Namespace == function.Namespace
                                && JsonElement.DeepEquals(ToolInput(tool.Input), ToolInput(MessagesHistory.ParseArguments(saved.Arguments))))
                                function = saved;
                            input.Add(function);
                        }
                        var structured = call.ProviderId switch
                        {
                            "openai" => MemoryResponsesContent(tool),
                            NimblesiteProvider.Id => JsonSerializer.SerializeToElement(tool.Approval?.Approved == true && tool.ErrorText is null ? tool.Output : output, Web),
                            TwiggProvider.Id when !failed => MemoryResponsesContent(tool),
                            _ => null
                        };
                        results.Add(new ResponseFunctionCallOutputItem { CallId = tool.ToolCallId, Output = structured is null ? output : "",
                            StructuredOutput = structured, Caller = caller, Status = (call.ProviderId is NimblesiteProvider.Id or TwiggProvider.Id) && failed ? "failed" : null });
                        break;
                    case StepStartUIPart or StartStepUIPart or SourceUIPart or SourceDocumentPart or MessageMetadataUIPart: break;
                    default: throw new ContractException($"Vercel part '{part.Type}' has no Responses translation.");
                }
            }
            if (userParts.Count > 0)
            {
                var user = new ResponseInputMessage { Role = ResponseRole.User, Content = new ResponseMessageContent(userParts) };
                input.Add(user);
                if (ReferenceEquals(message, latestChatUser)) latestUser = user;
            }
            input.AddRange(results);
        }

        if (input.Count == 0) throw new ContractException("At least one message is required.");
        if (clientSearch) tools = FilterSearchCatalog(tools, function => !DeferredFunction(function));
        if (protectedContainers)
        {
            var codeTool = tools.FirstOrDefault(tool => tool.Type == "code_interpreter");
            if (codeTool is not null && containerToken is not null && codeTool.Extra?.ContainsKey(GatewayContainerArtifacts.ReplayKey) != true
                && (codeTool.Extra?.TryGetValue("container", out var containerOption) != true || containerOption.ValueKind == JsonValueKind.Object))
                (codeTool.Extra ??= [])[GatewayContainerArtifacts.ReplayKey] = JsonSerializer.SerializeToElement(containerToken);
            input.RemoveAll(item => item is ResponseCodeInterpreterCallItem code && (codeTool is null || code.ContainerId != containerId));
        }
        object? textOptions = request.Verbosity is null ? null : new { verbosity = request.Verbosity };
        var structuredFormat = StructuredFormat(request.ResponseFormat);
        var upstream = new ResponseRequest
        {
            Model = call.NativeModel, Store = false, Background = persistent ? false : null, Stream = true, Input = new ResponseInput(input),
            MaxOutputTokens = request.MaxOutputTokens, MaxToolCalls = request.MaxToolCalls, Include = include, Text = textOptions,
            Tools = tools.Count == 0 ? null : tools, ToolChoice = request.ToolChoice switch
                { null => null, "auto" or "required" or "none" => request.ToolChoice, { } name => new { type = "function", name } },
            Reasoning = !nativeOptions && rawReasoning is { ValueKind: JsonValueKind.Object }
                ? ReadNativeOption<Reasoning>(rawReasoning, ResponseJson.Default, "reasoning") : null
        };
        // A latest user message with no translatable parts must not promote old attachments.
        if (latestChatUser is not null) OpenAIProvider.SetLatestUserMessage(upstream, latestUser);
        if (nativeAttachments is not null) OpenAIProvider.KeepNativeAttachments(upstream, nativeAttachments);
        if (call.ProviderId == KiosapiProvider.Id && request.ProviderMetadata?.TryGetValue(call.ProviderId, out var kiosapiOptions) == true)
            upstream.AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(
                new Dictionary<string, JsonElement> { [call.ProviderId] = kiosapiOptions }) };
        else if (orq)
            upstream.AdditionalProperties = OrqChatReplay.Options(request, call.NativeModel);
        else if (call.ProviderId == BrowserUseProvider.Id)
        {
            if (request.ProviderMetadata?.TryGetValue(BrowserUseProvider.Id, out var options) == true)
            {
                if (options.ValueKind != JsonValueKind.Object) throw new ContractException("providerMetadata.browseruse must be an object.");
                upstream.AdditionalProperties = new(StringComparer.Ordinal);
                foreach (var property in options.EnumerateObject()) upstream.AdditionalProperties[property.Name] = property.Value;
            }
        }
        // These parameters belong to the agent rather than to the Responses wire schema.
        else if (call.ProviderId is QuiverAIProvider.Id or Agent37Provider.Id or AgDevProvider.Id or AthenaProvider.Id or Connect0Provider.Id or AgencyOSXProvider.Id or EphoProvider.Id or AgenProvider.Id or FoundenProvider.Id or Streaik.Providers.AI21.AI21Provider.Id
            or Streaik.Providers.Runtype.RuntypeProvider.Id or SundayPyjamasProvider.Id or PloriProvider.Id
            or AgenticsRegistration.Id or AgenticWorkforceMERegistration.Id or DustRegistration.Id or AmpProvider.Id or OmnaraProvider.Id or EverrunsProvider.Id or T0Provider.Id or PlungeAIProvider.Id or AudomeProvider.Id or M8tesProvider.Id
             or RetellAIProvider.Id or AuthoricProvider.Id or RushProvider.Id or LatentStackProvider.Id or CloudeCodesProvider.Id or SciSpaceProvider.Id or NimblesiteProvider.Id or NaiveProvider.Id or MobilerunProvider.Id or SimularProvider.Id
             or TwiggProvider.Id or ClicheFactoryProvider.Id
            or Streaik.Providers.Cursor.CursorProvider.Id or Streaik.Providers.DevicAI.DevicAIProvider.Id
            or Streaik.Providers.Ainvented.AinventedProvider.Id or Streaik.Providers.BaguetteBot.BaguetteBotProvider.Id
            or Streaik.Providers.AgentCommons.AgentCommonsProvider.Id or AmpersandProvider.Id or AgentSkyProvider.Id or WriterProvider.Id
            or Streaik.Providers.SippulseAI.SippulseAIProvider.Id or Streaik.Providers.Synexa.SynexaProvider.Id or Streaik.Providers.Softref.SoftrefProvider.Id
            or Streaik.Providers.AgentDiscuss.AgentDiscussProvider.Id or Streaik.Providers.CamelAI.CamelAIProvider.Id or HeyGenProvider.Id
            or Streaik.Providers.WrenAI.WrenAIProvider.Id or ParelProvider.Id or Streaik.Providers.Jenova.JenovaProvider.Id or UpiviaProvider.Id
            or Streaik.Providers.HarnessRouter.HarnessRouterProvider.Id
            or Streaik.Providers.Buildprint.BuildprintProvider.Id or CodebaseProvider.Id or JigsawStackProvider.Id or "agentcontainer" or "ellipsis" or Streaik.Providers.Nolgia.NolgiaProvider.Id
            or Streaik.Providers.TeamDay.TeamDayProvider.Id or Streaik.Providers.WAYSCloud.WAYSCloudProvider.Id
             or Streaik.Providers.Hyperresearch.HyperresearchProvider.Id or SproutsDataProvider.Id or Streaik.Providers.Mireye.MireyeProvider.Id or SpawnlabsProvider.Id or SandBaseProvider.Id
             or Streaik.Providers.TigerCity.TigerCityProvider.Id
              or Streaik.Providers.EasyAgent.EasyAgentProvider.Id or VibeKitProvider.Id
             && request.ProviderMetadata?.TryGetValue(call.ProviderId, out var parameters) == true)
            upstream.AdditionalProperties = new() { [call.ProviderId] = parameters };
        else if ((vlmAgent || call.ProviderId == Streaik.Providers.Valyu.ValyuProvider.Id || webTask)
            && request.ProviderMetadata?.TryGetValue(call.ProviderId, out var scopedNative) == true)
            upstream.AdditionalProperties = new() { [call.ProviderId] = scopedNative };
        else if (nativeOptions)
            upstream.AdditionalProperties = ApplyNativeOptions(call, request, upstream, ResponseJson.Default);
        if (structuredFormat is { } format) ApplyStructuredText(upstream, format);
        if (!persistent && request.Reasoning is { } effort && (rawReasoning is null || (rawReasoning is { ValueKind: JsonValueKind.Object } config
            && !config.EnumerateObject().Any(property => property.Name.Equals("effort", StringComparison.OrdinalIgnoreCase)))))
            (upstream.Reasoning ??= new Reasoning()).Effort = effort;
        if (checkpoints.Count > 0)
        {
            if (hosted is { Length: > 0 }) (upstream.ExecutionMetadata ??= [])[OpenAICompaction.CheckpointsKey] = checkpoints;
            else upstream.Input = new ResponseInput(OpenAICompaction.Prune(input, checkpoints));
        }
        return upstream;
    }

    private static List<ResponseToolDefinition> ResponseTools(ChatRequest request, string provider)
    {
        var tools = (request.Tools ?? []).DistinctBy(tool => tool.Name).Select(tool =>
        {
            var function = ProtocolAdapters.ResponseFunction(tool.Name, tool.Description, tool.InputSchema is null ? null : ToolInput(tool.InputSchema),
                deferLoading: tool.DeferLoading, omitDefaultStrict: provider == TwiggProvider.Id);
            var callers = tool.AllowedCallers?.Where(caller => caller is "direct" or "programmatic").Distinct().ToArray();
            if (callers is { Length: > 0 }) (function.Extra ??= [])["allowed_callers"] = JsonSerializer.SerializeToElement(callers);
            if (provider == "openai" && tool.OutputSchema is not null) (function.Extra ??= [])["output_schema"] = ToolInput(tool.OutputSchema);
            if (provider == "openai" && tool.Async && callers?.Contains("programmatic") != true)
                GatewayAsyncTools.EnableOpenAI(function);
            return function;
        }).ToList();
        if (Option(request, provider, "tools") is { ValueKind: JsonValueKind.Array } nativeTools)
            tools.AddRange(nativeTools.Deserialize<List<ResponseToolDefinition>>(ResponseJson.Default) ?? []);
        return tools;
    }

    private static string? ToolField(ResponseToolDefinition tool, string key) =>
        tool.Extra?.GetValueOrDefault(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool DeferredFunction(ResponseToolDefinition tool) => tool.Type == "function"
        && tool.Extra?.GetValueOrDefault("defer_loading").ValueKind == JsonValueKind.True;

    private static List<ResponseToolDefinition> FilterSearchCatalog(List<ResponseToolDefinition> tools, Func<ResponseToolDefinition, bool> keep)
    {
        var result = new List<ResponseToolDefinition>();
        foreach (var tool in tools)
        {
            if (tool.Type != "namespace" || tool.Extra?.GetValueOrDefault("tools") is not { ValueKind: JsonValueKind.Array } members)
            {
                if (keep(tool)) result.Add(tool);
                continue;
            }
            var selected = (members.Deserialize<List<ResponseToolDefinition>>(ResponseJson.Default) ?? []).Where(keep).ToList();
            if (selected.Count > 0) result.Add(new ResponseToolDefinition { Type = tool.Type,
                Extra = new(tool.Extra) { ["tools"] = JsonSerializer.SerializeToElement(selected, ResponseJson.Default) } });
        }
        return result;
    }

    private static List<ResponseToolDefinition> SelectedSearchTools(List<ResponseToolDefinition> catalog, string output)
    {
        // Use the approved result as a selection only. The request catalog owns the tool definitions.
        try
        {
            using var json = JsonDocument.Parse(output);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("tools", out var selected)
                || selected.ValueKind != JsonValueKind.Array) return [];
            var names = new HashSet<string>(StringComparer.Ordinal);
            void Add(JsonElement tool)
            {
                if (names.Count < 10 && tool.ValueKind == JsonValueKind.Object && tool.TryGetProperty("name", out var name)
                    && name.ValueKind == JsonValueKind.String && name.GetString() is { } value) names.Add(value);
            }
            foreach (var tool in selected.EnumerateArray())
            {
                if (tool.ValueKind == JsonValueKind.Object && tool.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("namespace")
                    && tool.TryGetProperty("tools", out var children) && children.ValueKind == JsonValueKind.Array)
                    foreach (var child in children.EnumerateArray()) Add(child);
                else Add(tool);
            }
            return FilterSearchCatalog(catalog, function => DeferredFunction(function) && ToolField(function, "name") is { } name && names.Contains(name));
        }
        catch (JsonException) { return []; }
    }

    private static async IAsyncEnumerable<UIMessagePart> ResponseParts(GatewayCall call,
        IAsyncEnumerable<ResponseStreamPart> source, GatewayContainerArtifacts.Turn artifacts, bool includeEncryptedReasoning,
        Func<ResponseMcpApprovalRequestItem, Task<IReadOnlyList<UIMessagePart>>>? convertReview = null,
         IReadOnlyList<UIMessagePart>? hostedApproval = null, bool stepStarted = false, bool multiAgent = false, bool clientAsync = false, bool automaticCompaction = false,
         bool persistent = false, bool hostedClientSearch = false)
    {
        var text = new HashSet<(string Item, int Index)>();
        var reasoning = new HashSet<string>(StringComparer.Ordinal);
        var subagents = new HashSet<string>(StringComparer.Ordinal);
        var agentOutput = call.ProviderId == "openai" ? new OpenAIAgentOutput(call.Model, multiAgent, includeEncryptedReasoning, automaticCompaction, persistent, hostedClientSearch) : null;
        var shellOutput = call.ProviderId == "openai" ? new OpenAIShellOutput() : null;
        var interpreterOutput = new CodeInterpreterOutput(call);
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        var sentCalls = new HashSet<string>(StringComparer.Ordinal);
        var completedAgentTools = new HashSet<string>(StringComparer.Ordinal);
        string? pendingParelReceipt = null;
        var hostedAgent = ProtocolAdapters.HostedAgentResponse(call.ProviderId)
            || call.ProviderId == AudomeProvider.Id && call.NativeModel == AudomeProvider.Agent;
        var searchItems = new HashSet<string>(StringComparer.Ordinal);
        var refusal = false;
        var step = stepStarted;
        string TextId((string Item, int Index) key) => $"{key.Item}/{key.Index}";
        JsonElement Serialize(ResponseInputItem item) => JsonSerializer.SerializeToElement(item, ResponseJson.Default);

        IEnumerable<UIMessagePart> AgentToolParts(ResponseMcpCallItem tool)
        {
            if (tool.Id is not { } handle || !completedAgentTools.Add(handle)) yield break;
            if (call.ProviderId == Streaik.Providers.CamelAI.CamelAIProvider.Id && tool.Name == "camelai_presented_file" && tool.Output is { } file)
            {
                if (StringField(file, "url") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0)
                    yield return new FileUIPart { Url = url, Filename = StringField(file, "name"), MediaType = StringField(file, "contentType") ?? "application/octet-stream" };
                yield break;
            }
            var raw = Serialize(tool);
            var metadata = ToolMetadata(call.ProviderId, NativeItem, raw);
            if (tool.AdditionalProperties?.GetValueOrDefault(call.ProviderId) is { ValueKind: JsonValueKind.Object } native)
                foreach (var field in native.EnumerateObject()) metadata[call.ProviderId]!.TryAdd(field.Name, field.Value);
            if (handle != pendingParelReceipt)
                yield return new ToolCallPart { ToolCallId = handle, ToolName = tool.Name!, ProviderExecuted = true, Dynamic = true,
                    Input = MessagesHistory.ParseArguments(tool.Arguments ?? "{}"), ProviderMetadata = metadata };
            if (tool.Error is { } error)
                yield return new ToolOutputErrorPart { ToolCallId = handle, ErrorText = error.ValueKind == JsonValueKind.String
                    ? error.GetString()! : "Provider tool failed.", ProviderExecuted = true, Dynamic = true,
                    ToolMetadata = new() { [call.ProviderId] = error } };
            else if (tool.Output is { } output)
            {
                yield return new ToolOutputAvailablePart { ToolCallId = handle, Output = output, ProviderExecuted = true,
                    Dynamic = true, ProviderMetadata = metadata };
                if (call.ProviderId == TinyFishProvider.Id && tool.Name == TinyFishProvider.FetchImageTool
                    && output.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    foreach (var image in content.EnumerateArray())
                        if (StringField(image, "type") == "image" && StringField(image, "data") is { } data && StringField(image, "mimeType") is { } mime)
                            yield return new FileUIPart { Url = $"data:{mime};base64,{data}", MediaType = mime };
            }
        }

        IEnumerable<UIMessagePart> SearchParts(ResponseInputItem item)
        {
            // Gateway-executed client searches are projected as completed pairs at the terminal event.
            if (call.ProviderId != "openai" || hostedClientSearch) yield break;
            if (item is ResponseToolSearchCallItem { Id: { Length: > 0 } callId, Status: "completed", Execution: "client", CallId: { Length: > 0 } handle } search
                && searchItems.Add(callId) && sentCalls.Add(handle))
                yield return new ToolCallPart { ToolCallId = handle, ToolName = "tool_search", Dynamic = true, ProviderExecuted = false,
                    Input = new { arguments = search.Arguments, call_id = search.CallId }, ProviderMetadata = SearchMetadata(callId, search) };
        }

        Dictionary<string, Dictionary<string, object>?> SearchMetadata(string id, ResponseInputItem item) => new()
            { [call.ProviderId] = new() { [NativeItem] = Serialize(item), ["itemId"] = id } };

        Dictionary<string, Dictionary<string, object>?> NativeFunctionMetadata(JsonElement item) => new()
            { [call.ProviderId] = new() { [NativeItem] = item, ["model"] = call.Model } };

        if (call.VideoUploads.Length != 0)
        {
            if (!step) { step = true; yield return new StartStepUIPart(); }
            foreach (var receipt in call.VideoUploads)
                foreach (var part in receipt.ToVercel()) yield return part;
        }
        // Delta, part, item and terminal snapshots can repeat the same citation. Dedicated
        // research adapters below also supply document sources and their own replay IDs.
        var standardSources = call.ProviderId is not (SciSpaceProvider.Id or OrqAgentRuntimeProvider.Id);
        var citedUrls = new HashSet<string>(StringComparer.Ordinal);
        SourceUIPart? Source(JsonElement citation)
        {
            if (citation.ValueKind != JsonValueKind.Object || StringField(citation, "url") is not { } url
                || !ChatAttachments.IsLink(url) || !citedUrls.Add(url)) return null;
            var raw = citation.TryGetProperty("raw", out var original) ? original : citation;
            return new() { SourceId = url, Url = url, Title = StringField(citation, "title"),
                ProviderMetadata = new() { [call.ProviderId] = new() { ["raw"] = raw } } };
        }
        await foreach (var ev in source.WithCancellation(call.Ct))
        {
            artifacts.Observe(ev);
            if (!step && ev is not (ResponseError or ResponseFailed)) { step = true; yield return new StartStepUIPart(); }
            if (multiAgent && ev is ResponseStreamItemEvent { Item: { Id: { } agentItemId } agentItem }
                && IsSubagent(agentItem.Agent ?? ev.Agent)) subagents.Add(agentItemId);
            if (agentOutput is not null)
                foreach (var part in agentOutput.Observe(ev)) yield return part;
            if (shellOutput is not null)
                foreach (var part in shellOutput.Observe(ev)) yield return part;
            foreach (var part in interpreterOutput.Observe(ev)) yield return part;
            if (standardSources && (!multiAgent || !IsSubagent(ev.Agent)))
            {
                if (ev is ResponseOutputTextAnnotationAdded { Annotation: { } added } annotationEvent && !subagents.Contains(annotationEvent.ItemId)
                    && Source(JsonSerializer.SerializeToElement(added)) is { } addedSource) yield return addedSource;
                if (ev is ResponseContentPartDone { Part.Type: "output_text" } donePart && !subagents.Contains(donePart.ItemId))
                    foreach (var entry in donePart.Part.Annotations ?? [])
                        if (Source(JsonSerializer.SerializeToElement(entry)) is { } partSource) yield return partSource;
                if (ev is ResponseOutputItemDone { Item: { Type: "message", Content: { ValueKind: JsonValueKind.Array } content } } doneItem
                    && !subagents.Contains(doneItem.Item.Id ?? ""))
                    foreach (var textPart in content.EnumerateArray())
                        if (MediaHttp.Property(textPart, "annotations") is { ValueKind: JsonValueKind.Array } entries)
                            foreach (var entry in entries.EnumerateArray())
                                if (Source(entry) is { } itemSource) yield return itemSource;
            }
            switch (ev)
            {
                case ResponseInProgress progress when StreamsProviderProgress(call.ProviderId)
                    && progress.Response?.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } metadata
                    && metadata.TryGetProperty(call.ProviderId, out var nativeProgress):
                    // Status and diagnostic events are not tool executions or replay state.
                    yield return ProviderProgressPart(call.ProviderId, nativeProgress);
                    break;
                case ResponseInProgress progress when call.ProviderId == ParelProvider.Id && pendingParelReceipt is null
                    && progress.Response?.OutputItems.OfType<ResponseMcpCallItem>().FirstOrDefault() is { Id: { } handle, Name: ParelProvider.SessionTool }
                    && progress.Response.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } parelProgress
                    && parelProgress.TryGetProperty(ParelProvider.Id, out var parel):
                    pendingParelReceipt = handle;
                    yield return new ToolCallPart { ToolCallId = handle, ToolName = ParelProvider.SessionTool, Input = parel, ProviderExecuted = true, Dynamic = true };
                    yield return new ToolOutputAvailablePart { ToolCallId = handle, Output = parel, ProviderExecuted = true, Dynamic = true, Preliminary = true };
                    break;
                case ResponseOutputTextDelta delta when !multiAgent || !IsSubagent(delta.Agent) && !subagents.Contains(delta.ItemId):
                    var key = (delta.ItemId, delta.ContentIndex);
                    if (text.Add(key)) yield return new TextStartUIMessageStreamPart { Id = TextId(key) };
                    yield return new TextDeltaUIMessageStreamPart { Id = TextId(key), Delta = delta.Delta,
                        ProviderMetadata = call.ProviderId == Streaik.Providers.Mireye.MireyeProvider.Id
                            && delta.AdditionalProperties?.TryGetValue("providerMetadata", out var deltaMetadata) == true
                            ? new() { [call.ProviderId] = deltaMetadata.GetProperty(call.ProviderId) } : null }; break;
                case ResponseRefusalDelta delta when !multiAgent || !IsSubagent(delta.Agent) && !subagents.Contains(delta.ItemId):
                    refusal = true;
                    var refusalKey = (delta.ItemId, delta.ContentIndex);
                    if (text.Add(refusalKey)) yield return new TextStartUIMessageStreamPart { Id = TextId(refusalKey) };
                    yield return new TextDeltaUIMessageStreamPart { Id = TextId(refusalKey), Delta = delta.Delta }; break;
                case ResponseReasoningSummaryTextDelta delta when !multiAgent || !IsSubagent(delta.Agent) && !subagents.Contains(delta.ItemId):
                    if (reasoning.Add(delta.ItemId)) yield return new ReasoningStartUIPart { Id = delta.ItemId };
                    yield return new ReasoningDeltaUIPart { Id = delta.ItemId, Delta = delta.Delta }; break;
                case ResponseOutputItemAdded { Item: { Type: "reasoning", Id: { } thoughtId } } when !subagents.Contains(thoughtId) && reasoning.Add(thoughtId):
                    yield return new ReasoningStartUIPart { Id = thoughtId }; break;
                case ResponseOutputItemAdded { Item: { Type: "function_call", Id: { } itemId, CallId: { } callId } item }:
                    calls[itemId] = callId;
                    yield return new ToolCallStreamingStartPart { ToolCallId = callId, ToolName = item.Name!, ProviderExecuted = false, Dynamic = true }; break;
                case ResponseFunctionCallArgumentsDelta delta when calls.TryGetValue(delta.ItemId, out var handle):
                    yield return new ToolCallDeltaPart { ToolCallId = handle, InputTextDelta = delta.Delta }; break;
                case ResponseOutputItemAdded { Item: { Type: "mcp_call", Id: { } id, Name: { } name } } when hostedAgent && !NativeMcpApprovals.IsHostedHistoryId(id):
                    yield return new ToolCallStreamingStartPart { ToolCallId = id, ToolName = name, ProviderExecuted = true, Dynamic = true }; break;
                case ResponseOutputItemDone { Item: { Type: "mcp_call" } tool } when hostedAgent && !NativeMcpApprovals.IsHostedHistoryId(tool.Id):
                    if (JsonSerializer.SerializeToElement(tool, ResponseJson.Default).Deserialize<ResponseInputItem>(ResponseJson.Default) is ResponseMcpCallItem nativeTool)
                        foreach (var part in AgentToolParts(nativeTool)) yield return part;
                    break;
                case ResponseOutputItemDone { Item: { Type: "tool_search_call" or "tool_search_output" } item }:
                    var nativeSearch = SearchItem(item);
                    if (nativeSearch is not null)
                        foreach (var part in SearchParts(nativeSearch)) yield return part;
                    break;
                case ResponseOutputItemDone { Item: { Type: "apply_patch_call", Status: "completed", Id.Length: > 0, CallId.Length: > 0, Operation: not null } item }
                    when call.ProviderId == "openai" && sentCalls.Add(item.CallId):
                    yield return ApplyPatchPart(new ResponseApplyPatchCallItem { Id = item.Id, CallId = item.CallId, Operation = item.Operation,
                        Caller = item.AdditionalProperties?.GetValueOrDefault("caller") is { ValueKind: JsonValueKind.Object } callerData
                            ? callerData.Deserialize<ResponseCaller>(ResponseJson.Default) : null,
                        CreatedBy = item.AdditionalProperties?.GetValueOrDefault("created_by") is { ValueKind: JsonValueKind.String } createdBy ? createdBy.GetString() : null });
                    break;
                case ResponseOutputItemDone { Item: { Type: "function_call", CallId: { } handle } item } when sentCalls.Add(handle):
                    yield return new ToolCallPart { ToolCallId = handle, ToolName = item.Name!, Dynamic = true, ProviderExecuted = false,
                        ToolMetadata = item.Namespace is { } space ? new() { ["namespace"] = JsonSerializer.SerializeToElement(space) } : null,
                        ProviderMetadata = ReplaysNativeFunctionItems(call.ProviderId)
                            ? NativeFunctionMetadata(JsonSerializer.SerializeToElement(item, ResponseJson.Default)) : null,
                        Input = item.Arguments is { ValueKind: JsonValueKind.String } args ? MessagesHistory.ParseArguments(args.GetString()!) : ToolInput(item.Arguments) };
                    break;
                case ResponseError error: throw new UpstreamStreamException(GatewayCall.ResponseErrorMessage(error));
                case ResponseFailed failed when call.ProviderId is DowseProvider.Id or WebCrawlerAPIProvider.Id or AuthoricProvider.Id or RushProvider.Id or TwiggProvider.Id:
                    if (failed.Response?.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } failure
                        && failure.TryGetProperty(call.ProviderId, out var diagnostic))
                        yield return ProviderProgressPart(call.ProviderId, diagnostic);
                    throw new UpstreamStreamException(failed.Response?.Error?.Message);
                case ResponseFailed failed when call.ProviderId is not (SciSpaceProvider.Id or NaiveProvider.Id or MobilerunProvider.Id or SimularProvider.Id): throw new UpstreamStreamException(failed.Response?.Error?.Message);
            }

            var result = ev switch { ResponseCompleted completed => completed.Response, ResponseIncompleteEvent incomplete => incomplete.Response,
                ResponseFailed failed when call.ProviderId is SciSpaceProvider.Id or NaiveProvider.Id or MobilerunProvider.Id or SimularProvider.Id => failed.Response, _ => null };
            if (result is null) continue;
            if (agentOutput is not null)
                foreach (var part in agentOutput.Complete(result, ev is ResponseCompleted)) yield return part;
            foreach (var item in result.OutputItems)
            {
                switch (item)
                {
                    case ResponseInputMessage { Id: { } id } message when !multiAgent || message.Role == ResponseRole.Assistant
                        && !IsSubagent(message.Agent) && !subagents.Contains(id):
                        var native = Serialize(message);
                        var parts = message.Content.Parts ?? (message.Content.Text is { } plain ? [new OutputTextPart(plain)] : []);
                        for (var index = 0; index < parts.Count; index++)
                        {
                            if (parts[index] is not OutputTextPart part) continue;
                            var key = (id, index);
                            if (!text.Remove(key))
                            {
                                yield return new TextStartUIMessageStreamPart { Id = TextId(key) };
                                yield return new TextDeltaUIMessageStreamPart { Id = TextId(key), Delta = part.Text };
                            }
                            var metadata = new Dictionary<string, object> { [NativeItem] = native };
                            yield return new TextEndUIMessageStreamPart { Id = TextId(key), ProviderMetadata = new()
                                { [call.ProviderId] = agentOutput?.WithFallback(metadata) ?? metadata } };
                        }
                        break;
                    case ResponseImageGenerationCallItem { Result.Length: > 0 } picture:
                        var mime = picture.AdditionalProperties?.GetValueOrDefault("output_format") is JsonElement { ValueKind: JsonValueKind.String } format
                            ? format.GetString() switch { "jpeg" => "image/jpeg", "webp" => "image/webp", "svg" => "image/svg+xml", _ => "image/png" } : "image/png";
                        yield return new FileUIPart { MediaType = mime, Url = $"data:{mime};base64,{picture.Result}" };
                        break;
                    case ResponseReasoningItem { Id: { } id } thought when !multiAgent || !IsSubagent(thought.Agent) && !subagents.Contains(id):
                        if (!reasoning.Remove(id))
                        {
                            yield return new ReasoningStartUIPart { Id = id };
                            var summary = string.Join('\n', thought.Summary.Select(part => part.Text));
                            if (summary.Length > 0) yield return new ReasoningDeltaUIPart { Id = id, Delta = summary };
                        }
                        var thoughtMetadata = includeEncryptedReasoning || call.ProviderId == OrqAgentRuntimeProvider.Id
                            ? new Dictionary<string, object> { [NativeItem] = Serialize(thought) } : null;
                        thoughtMetadata = agentOutput?.WithFallback(thoughtMetadata) ?? thoughtMetadata;
                        yield return new ReasoningEndUIPart { Id = id, ProviderMetadata = thoughtMetadata is null ? null : new() { [call.ProviderId] = thoughtMetadata } };
                        break;
                    case ResponseApplyPatchCallItem { Status: "completed", Id.Length: > 0, CallId.Length: > 0, Operation: not null } patch
                        when call.ProviderId == "openai" && sentCalls.Add(patch.CallId):
                        yield return ApplyPatchPart(patch);
                        break;
                    case ResponseFunctionCallItem function when sentCalls.Add(function.CallId):
                        yield return new ToolCallPart { ToolCallId = function.CallId, ToolName = function.Name, Dynamic = true,
                            ProviderExecuted = false, Input = MessagesHistory.ParseArguments(function.Arguments),
                            ProviderMetadata = ReplaysNativeFunctionItems(call.ProviderId)
                                ? NativeFunctionMetadata(Serialize(function)) : null,
                            ToolMetadata = function.Namespace is { } functionSpace ? new() { ["namespace"] = JsonSerializer.SerializeToElement(functionSpace) } : null }; break;
                    case ResponseMcpApprovalRequestItem approval:
                        if (approval.Id is { } approvalId && sentCalls.Contains(approvalId)) break;
                        if (convertReview is null || result.Status != "completed" && !SessionAgentAwaitingAction(call.ProviderId, result))
                        {
                            yield return new ErrorUIPart { ErrorText = "This provider tool requires execution approval, which API Chat does not support." };
                            yield break;
                        }
                        IReadOnlyList<UIMessagePart> review;
                        try
                        {
                            if (result.OutputItems.OfType<ResponseMcpCallItem>().Any(executed => executed.ApprovalRequestId == approval.Id))
                                throw new ContractException("The provider returned an MCP call alongside its execution approval.", 502);
                            review = await convertReview(approval);
                        }
                        catch (ContractException error) { review = [new ErrorUIPart { ErrorText = error.Message }]; }
                        foreach (var part in review) yield return part;
                        if (review.Any(part => part is ErrorUIPart)) yield break;
                        sentCalls.Add(approval.Id!);
                        break;
                    case ResponseToolSearchCallItem or ResponseToolSearchOutputItem:
                        foreach (var part in SearchParts(item)) yield return part;
                        break;
                    case ResponseShellCallItem or ResponseShellCallOutputItem when shellOutput is not null:
                        foreach (var part in shellOutput.CompleteItem(item)) yield return part;
                        break;
                    case ResponseCodeInterpreterCallItem code:
                        foreach (var part in interpreterOutput.CompleteItem(code)) yield return part;
                        break;
                    case ResponseWebSearchCallItem when multiAgent: break;
                    case ResponseMcpCallItem { Id: { } id, ApprovalRequestId: null } when agentOutput is not null && NativeMcpApprovals.IsHostedHistoryId(id):
                        break; // The signed card was projected from the terminal response by OpenAIAgentOutput.
                    case ResponseMcpCallItem tool when hostedAgent:
                        foreach (var part in AgentToolParts(tool)) yield return part;
                        if (call.ProviderId == "agentcontainer" && tool is { Name: "agentcontainer_output_file", Output: { } file }
                            && StringField(file, "url") is { } fileUrl && StringField(file, "media_type") is { } mediaType)
                            yield return new FileUIPart { Url = fileUrl, MediaType = mediaType, Filename = StringField(file, "name") };
                        if (call.ProviderId == Streaik.Providers.Yutori.YutoriProvider.Id
                            && tool is { Name: Streaik.Providers.Yutori.YutoriProvider.TrajectoryTool, Output: { } screenshot }
                            && StringField(screenshot, "url") is { } screenshotUrl)
                            yield return new FileUIPart { Url = screenshotUrl, MediaType = "image/webp", Filename = StringField(screenshot, "filename"),
                                ProviderMetadata = new() { [call.ProviderId] = new() { ["raw"] = screenshot } } };
                        break;
                    default:
                        if (agentOutput is not null && item is (ResponseMcpListToolsItem or ResponseMcpCallItem) && NativeOpenAIActivity(Serialize(item))) break;
                        if (ProviderTool(item) is ({ } handle, { } toolName, var _))
                        {
                            var raw = Serialize(item);
                            var metadata = ToolMetadata(call.ProviderId, NativeItem, raw);
                            yield return new ToolCallPart { ToolCallId = handle, ToolName = toolName, ProviderExecuted = true, Dynamic = true,
                                Input = item is ResponseMcpCallItem mcp ? MessagesHistory.ParseArguments(mcp.Arguments ?? "{}") : ToolInput(null), ProviderMetadata = metadata };
                            yield return new ToolOutputAvailablePart { ToolCallId = handle, Output = raw, ProviderExecuted = true, Dynamic = true,
                                ProviderMetadata = metadata };
                        }
                        break;
                }
            }
            if (shellOutput is not null)
                foreach (var part in shellOutput.FinishPending()) yield return part;
            foreach (var part in interpreterOutput.FinishPending()) yield return part;
            foreach (var key in text) yield return new TextEndUIMessageStreamPart { Id = TextId(key) };
            foreach (var id in reasoning) yield return new ReasoningEndUIPart { Id = id };
            if (agentOutput?.WithFallback(null) is { } replay)
            {
                var id = $"openai-replay:{Guid.NewGuid()}";
                yield return new ReasoningStartUIPart { Id = id };
                yield return new ReasoningEndUIPart { Id = id, ProviderMetadata = new() { [call.ProviderId] = replay } };
            }
            await foreach (var artifact in artifacts.DownloadAsync(result))
                foreach (var part in artifact.ToVercel()) yield return part;
            if (call.ProviderId == CortecsProvider.Id && CortecsProvider.IsOcrModel(call.NativeModel))
                foreach (var image in CortecsProvider.OcrImages(result))
                    yield return new FileUIPart { MediaType = image.MediaType, Url = image.Url, Filename = image.Filename };
            if (call.ProviderId == Streaik.Providers.MaritacaAI.MaritacaAIProvider.Id)
                foreach (var file in Streaik.Providers.MaritacaAI.MaritacaAIProvider.GeneratedFiles(result))
                    yield return new FileUIPart { MediaType = file.Mime, Url = $"data:{file.Mime};base64,{file.Data}", Filename = file.Name };
            if (standardSources)
                foreach (var annotation in result.OutputItems.OfType<ResponseInputMessage>().Where(message => !subagents.Contains(message.Id ?? ""))
                    .SelectMany(message => message.Content.Parts ?? []).OfType<OutputTextPart>().SelectMany(content => content.Annotations ?? []))
                    if (Source(JsonSerializer.SerializeToElement(annotation)) is { } finalSource) yield return finalSource;
            if (call.ProviderId == SciSpaceProvider.Id)
                foreach (var part in SciSpaceOutput.Sources(result)) yield return part;
            if (call.ProviderId == OrqAgentRuntimeProvider.Id)
                foreach (var part in OrqChatReplay.Sources(result)) yield return part;
            if (call.ProviderId == Streaik.Providers.Mireye.MireyeProvider.Id && ev is ResponseCompleted
                && result.AdditionalProperties?.TryGetValue("providerMetadata", out var mireye) == true
                && mireye.TryGetProperty(call.ProviderId, out var final))
                yield return new DataUIPart { Type = "data-mireye.final", Id = result.Id, Data = final };
            if (call.ProviderId == Streaik.Providers.Exa.ExaProvider.Id)
                await foreach (var file in Streaik.Providers.Exa.ExaProvider.ResultImagesAsync(result,
                    call.Context.RequestServices.GetRequiredService<IHttpClientFactory>(), call.Ct))
                    yield return new FileUIPart { Url = file.Url, MediaType = file.Mime, Filename = file.Name,
                        ProviderMetadata = new() { [call.ProviderId] = new() { ["raw"] = file.Raw } } };
            if (call.ProviderId is (EphoProvider.Id or AgenProvider.Id or AgentSkyProvider.Id or Streaik.Providers.BaguetteBot.BaguetteBotProvider.Id or BrowserUseProvider.Id or HeyGenProvider.Id
                or Streaik.Providers.Jenova.JenovaProvider.Id or Streaik.Providers.Runtype.RuntypeProvider.Id or WebsearchAPIProvider.Id)
                && result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } agentMetadata
                && agentMetadata.TryGetProperty(call.ProviderId, out var agentData))
            {
                if (agentData.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                    foreach (var file in files.EnumerateArray())
                        if (StringField(file, "url") is { } url && (StringField(file, "media_type") ?? StringField(file, "mediaType")) is { } mediaType)
                            yield return new FileUIPart { Url = url, MediaType = mediaType, Filename = StringField(file, "name"),
                                ProviderMetadata = call.ProviderId is HeyGenProvider.Id or Streaik.Providers.Jenova.JenovaProvider.Id or WebsearchAPIProvider.Id && file.TryGetProperty("raw", out var rawFile)
                                    ? new() { [call.ProviderId] = new() { ["raw"] = rawFile } } : null };
                if (agentData.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array)
                    foreach (var link in sources.EnumerateArray())
                        if (link.ValueKind == JsonValueKind.String && link.GetString() is { } url)
                            yield return new SourceUIPart { SourceId = url, Url = url, Title = url };
            }
            if (call.ProviderId == "amnt" && result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } amntMetadata
                && amntMetadata.TryGetProperty("amnt", out var amnt) && amnt.TryGetProperty("images", out var imageUrls) && imageUrls.ValueKind == JsonValueKind.Array)
                foreach (var image in imageUrls.EnumerateArray())
                    if (image.ValueKind == JsonValueKind.String && image.GetString() is { } url)
                        yield return new FileUIPart { MediaType = "image/png", Url = url };
            if (hostedApproval is not null)
                foreach (var approvalPart in hostedApproval) yield return approvalPart;
            if (clientAsync && ev is ResponseCompleted)
                yield return AsyncCapture(result.OutputItems.Where(item => item is not ResponseReasoningItem { EncryptedContent: null or "" })
                    .Select(item => (object)JsonSerializer.SerializeToElement(item, ResponseJson.Default)).ToArray());
            var usage = result.NormalizedUsage;
            var incompleteReason = result.IncompleteDetails is { } details ? StringField(details, "reason") : null;
            var filtered = incompleteReason == "content_filter";
            var deadlineExceeded = call.ProviderId == "openai" && incompleteReason == "reasoning_deadline_exceeded";
            var researchStatus = SciSpaceOutput.Status(result);
            yield return Finish(call, researchStatus == "failed" ? "error" : researchStatus == "cancelled" ? "other" : refusal || filtered ? "content-filter" : call.ProviderId == UpiviaProvider.Id && ProtocolAdapters.UpiviaAwaitingInput(result)
                || SessionAgentAwaitingAction(call.ProviderId, result) && sentCalls.Count > 0 ? "tool-calls"
                : deadlineExceeded || call.ProviderId is AuthoricProvider.Id or RushProvider.Id && result.Status == "incomplete"
                    || call.ProviderId == TwiggProvider.Id && incompleteReason == "cancelled" ? "other"
                : result.Status == "incomplete" ? "length"
                : sentCalls.Count > 0 || hostedApproval is not null ? "tool-calls" : "stop", usage?.InputTokens, usage?.OutputTokens, call.ProviderId,
                result.Usage, result.AdditionalProperties, result.CreatedAt,
                GatewayPricing.Cost(result) ?? await GatewayPricing.EstimateAsync(call, result.Model, result.Usage, result.ServiceTier),
                nativeMetadata: deadlineExceeded ? new() { ["incomplete_details"] = result.IncompleteDetails!.Value }
                    : call.ProviderId is "carouter" or "mixlayer" or "edenai" or BazaarLinkProvider.Id or ClankieProvider.Id or TrustedRouterProvider.Id
                     or Streaik.Providers.Haimaker.HaimakerProvider.Id or Streaik.Providers.Vapi.VapiProvider.Id or Streaik.Providers.SailResearch.SailResearchProvider.Id
                      or Streaik.Providers.ParallelAI.ParallelProvider.Id or HatzAIProvider.Id or VultrProvider.Id or ViktorProvider.Id or AltareProvider.Id
                      or HackrouterProvider.Id or HopscotchLabsProvider.Id
                      or NRouterProvider.Id or LowRouterProvider.Id or AuroraProvider.Id or SoniloProvider.Id
                      or ViaProvider.Id or MorseProvider.Id
                       or SpawnlabsProvider.Id or SandBaseProvider.Id
                     && result.Metadata?.Count > 0 ? result.Metadata : null,
                total: usage?.TotalTokens, upstreamModel: result.Model);
            yield break;
        }
        throw new IOException("Responses ended without a terminal event.");
    }

    private static bool SessionAgentAwaitingAction(string provider, ResponseResult result) => provider is AmpProvider.Id or OmnaraProvider.Id or EverrunsProvider.Id or LatentStackProvider.Id or PlungeAIProvider.Id or AudomeProvider.Id or M8tesProvider.Id
        && result.Status == "incomplete" && result.IncompleteDetails is { } details && StringField(details, "reason") == "requires_action";

    private static bool StreamsProviderProgress(string provider) => provider is
        AgDevProvider.Id or AgentSkyProvider.Id or AmpersandProvider.Id or Connect0Provider.Id or EphoProvider.Id or UpiviaProvider.Id or WriterProvider.Id or Streaik.Providers.HCompany.HCompanyProvider.Id
        or Streaik.Providers.BaguetteBot.BaguetteBotProvider.Id or Streaik.Providers.CamelAI.CamelAIProvider.Id
         or Streaik.Providers.Hyperresearch.HyperresearchProvider.Id or SproutsDataProvider.Id or Streaik.Providers.Jenova.JenovaProvider.Id or Streaik.Providers.Nolgia.NolgiaProvider.Id
         or SpawnlabsProvider.Id or SandBaseProvider.Id
        or Streaik.Providers.SippulseAI.SippulseAIProvider.Id or Streaik.Providers.Softref.SoftrefProvider.Id or Streaik.Providers.WrenAI.WrenAIProvider.Id
        or Streaik.Providers.YouCom.YouComProvider.Id or Streaik.Providers.Yutori.YutoriProvider.Id or Streaik.Providers.Exa.ExaProvider.Id
         or RetellAIProvider.Id or LatentStackProvider.Id or CloudeCodesProvider.Id or SciSpaceProvider.Id or NaiveProvider.Id or MobilerunProvider.Id or SimularProvider.Id or DowseProvider.Id or WebCrawlerAPIProvider.Id
          or Streaik.Providers.Tavily.TavilyProvider.Id or VibeKitProvider.Id or TinyFishProvider.Id;

    private static object ApplyPatchInput(ResponseApplyPatchCallItem item) => new
    {
        callId = item.CallId, itemId = item.Id,
        operation = JsonSerializer.SerializeToElement(item.Operation, ResponseJson.Default),
    };

    private static ToolCallPart ApplyPatchPart(ResponseApplyPatchCallItem item) => new()
    {
        ToolCallId = item.CallId, ToolName = "apply_patch", Input = ApplyPatchInput(item), Dynamic = true, ProviderExecuted = false,
        ProviderMetadata = new() { ["openai"] = new() { [NativeItem] = JsonSerializer.SerializeToElement<ResponseInputItem>(item, ResponseJson.Default), ["itemId"] = item.Id! } },
    };

    private static ResponseApplyPatchCallOutputItem ApplyPatchResult(ToolInvocationPart tool, ResponseApplyPatchCallItem patch, string output)
    {
        var result = new ResponseApplyPatchCallOutputItem { CallId = patch.CallId, Caller = patch.Caller, Status = "failed", Output = output };
        if (tool.Approval?.Approved != true || tool.State != "output-available") return result;
        if (tool.Output is not JsonElement { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String
            || status.GetString() is not ("completed" or "failed")
            || !data.TryGetProperty("output", out var text) || text.ValueKind != JsonValueKind.String)
            throw new ContractException("Invalid Apply Patch result.");
        result.Status = status.GetString()!;
        result.Output = text.GetString();
        return result;
    }

    private static ResponseInputItem? SearchItem(ResponseStreamItem item) => item.Type switch
    {
        "tool_search_call" => new ResponseToolSearchCallItem { Id = item.Id, CallId = item.CallId, Status = item.Status,
            Execution = item.Execution ?? "server", Arguments = item.Arguments ?? ToolInput(null), AdditionalProperties = item.AdditionalProperties },
        "tool_search_output" => new ResponseToolSearchOutputItem { Id = item.Id, CallId = item.CallId, Status = item.Status,
            Execution = item.Execution ?? "server", Tools = item.Tools?.ToList() ?? [], AdditionalProperties = item.AdditionalProperties },
        _ => null
    };

    private static bool IsAgentReceipt(string provider, ResponseMcpCallItem mcp, string label, string id)
        => provider == label && provider switch
        {
            AgencyOSXProvider.Id => mcp.Name == AgencyOSXProvider.ReceiptName && id.StartsWith(AgencyOSXProvider.ReceiptPrefix, StringComparison.Ordinal),
            EphoProvider.Id => mcp.Name == EphoProvider.SessionTool && id.StartsWith(EphoProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.Runtype.RuntypeProvider.Id => mcp.Name == Streaik.Providers.Runtype.RuntypeProvider.ReceiptTool
                && id.StartsWith(Streaik.Providers.Runtype.RuntypeProvider.ReceiptPrefix, StringComparison.Ordinal),
            AgenProvider.Id => mcp.Name == AgenProvider.SessionTool && id.StartsWith(AgenProvider.ReceiptPrefix, StringComparison.Ordinal),
            Agent37Provider.Id => mcp.Name == Agent37Provider.SessionTool && id.StartsWith(Agent37Provider.ReceiptPrefix, StringComparison.Ordinal),
            "agentcontainer" => (mcp.Name == "create_agentcontainer_conversation" && id.StartsWith("agentcontainer-conversation-", StringComparison.Ordinal))
                || (mcp.Name == "dispatch_agentcontainer_task" && id.StartsWith("agentcontainer-task-", StringComparison.Ordinal)),
            "ellipsis" => mcp.Name == "create_ellipsis_session" && id.StartsWith("ellipsis-create-session-", StringComparison.Ordinal),
            AmpersandProvider.Id => mcp.Name == AmpersandProvider.SessionTool && id.StartsWith(AmpersandProvider.ReceiptPrefix, StringComparison.Ordinal),
            AgentSkyProvider.Id => mcp.Name == AgentSkyProvider.SessionTool && id.StartsWith(AgentSkyProvider.ReceiptPrefix, StringComparison.Ordinal),
            HeyGenProvider.Id => mcp.Name == HeyGenProvider.SessionTool && id.StartsWith(HeyGenProvider.ReceiptPrefix, StringComparison.Ordinal),
            CodebaseProvider.Id => mcp.Name == CodebaseProvider.ReceiptTool && id.StartsWith(CodebaseProvider.ReceiptPrefix, StringComparison.Ordinal),
            AgenticWorkforceMERegistration.Id => mcp.Name == AgenticWorkforceMERegistration.ReceiptTool && id.StartsWith(AgenticWorkforceMERegistration.ReceiptPrefix, StringComparison.Ordinal),
            DustRegistration.Id => mcp.Name == DustRegistration.ReceiptTool && id.StartsWith(DustRegistration.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.Cursor.CursorProvider.Id => mcp.Name == Streaik.Providers.Cursor.CursorProvider.ReceiptName
                && id.StartsWith(Streaik.Providers.Cursor.CursorProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.DevicAI.DevicAIProvider.Id => mcp.Name is Streaik.Providers.DevicAI.DevicAIProvider.ThreadReceipt or Streaik.Providers.DevicAI.DevicAIProvider.ChatReceipt
                && id.StartsWith(Streaik.Providers.DevicAI.DevicAIProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.AgentCommons.AgentCommonsProvider.Id => mcp.Name == Streaik.Providers.AgentCommons.AgentCommonsProvider.SessionTool
                && id.StartsWith(Streaik.Providers.AgentCommons.AgentCommonsProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.SippulseAI.SippulseAIProvider.Id => mcp.Name == Streaik.Providers.SippulseAI.SippulseAIProvider.SessionTool
                && id.StartsWith(Streaik.Providers.SippulseAI.SippulseAIProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.Softref.SoftrefProvider.Id => mcp.Name == Streaik.Providers.Softref.SoftrefProvider.SessionTool
                && id.StartsWith(Streaik.Providers.Softref.SoftrefProvider.ReceiptPrefix, StringComparison.Ordinal),
            _ => ProtocolAdapters.IsPortedSessionReceipt(provider, mcp.Name, id)
        };

    // MCP calls are shown as provider-executed but are not submitted again on the next turn.
    private static (string? Id, string? Name, bool Replayable) ProviderTool(ResponseInputItem item) => item switch
    {
        ResponseWebSearchCallItem web => (web.Id, "web_search", web.Status == "completed"),
        ResponseFileSearchCallItem file => (file.Id, "file_search", file.Status == "completed"),
        ResponseMcpCallItem mcp => (mcp.Id, mcp.Name, false),
        _ => (null, null, false)
    };
}
