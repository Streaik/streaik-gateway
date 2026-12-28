using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string OpenAIReplayKey = "responsesReplay";
    private const string OpenAIHostedKey = "responsesHosted";
    private const string CompactionTool = "openai_compaction";

    private static bool OpenAIMultiAgent(GatewayCall call, ChatRequest request) => call.ProviderId == "openai"
        && Option(request, "openai", "multi_agent") is { ValueKind: JsonValueKind.Object } option
        && option.TryGetProperty("enabled", out var value) && value.ValueKind == JsonValueKind.True;

    private static string? StringField(JsonElement value, string field) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(field, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static bool HasPersistentReasoning(JsonElement reasoning) => reasoning.ValueKind == JsonValueKind.Object
        && reasoning.TryGetProperty("experimental", out var experimental) && experimental.ValueKind == JsonValueKind.Object
        && experimental.TryGetProperty("persistent", out var persistent) && persistent.ValueKind == JsonValueKind.Object;

    private static bool IsPersistentResponse(ResponseRequest request) => request.Reasoning?.Experimental?.Persistent is not null;

    // API Chat can replay the provider's output, but cannot submit a new deadline update as history.
    private static bool IsDeadlineUpdate(JsonElement item) => StringField(item, "type") == "configuration_update"
        && item.TryGetProperty("reasoning", out var reasoning) && HasPersistentReasoning(reasoning);

    private static bool IsSubagent(ResponseAgent? agent) => agent?.AgentName is { Length: > 0 } name && name != "/root";

    private static bool IsSubagent(JsonElement raw) => raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("agent", out var agent)
        && StringField(agent, "agent_name") is { Length: > 0 } name && name != "/root";

    private static IEnumerable<List<UIMessagePart>> ResponseSteps(IEnumerable<UIMessagePart> parts)
    {
        List<UIMessagePart> step = [];
        foreach (var part in parts)
        {
            if (step.Count != 0 && part is (StepStartUIPart or StartStepUIPart))
            {
                yield return step;
                step = [];
            }
            step.Add(part);
        }
        if (step.Count != 0) yield return step;
    }

    private static (JsonElement[] Items, bool AutomaticCompaction) ReadOpenAIHistory(List<UIMessagePart> step, string model)
    {
        foreach (var part in step)
        {
            var data = part switch
            {
                ToolInvocationPart tool when IsOpenAIHostedTool(tool) => tool.ResultProviderMetadata?.GetValueOrDefault("openai")?.GetValueOrDefault(OpenAIReplayKey)
                    ?? tool.CallProviderMetadata?.GetValueOrDefault("openai")?.GetValueOrDefault(OpenAIReplayKey),
                ToolInvocationPart { ProviderExecuted: not true, ToolName: "video_metadata_call" or "video_read_call" } tool =>
                    tool.CallProviderMetadata?.GetValueOrDefault("openai")?.GetValueOrDefault(OpenAIReplayKey),
                TextUIPart text when text.ProviderMetadata?.GetValueOrDefault("openai") is JsonElement { ValueKind: JsonValueKind.Object } raw
                    && raw.TryGetProperty(OpenAIReplayKey, out var replay) => replay,
                ReasoningUIPart thought when thought.ProviderMetadata?.GetValueOrDefault("openai") is JsonElement { ValueKind: JsonValueKind.Object } raw
                    && raw.TryGetProperty(OpenAIReplayKey, out var replay) => replay,
                _ => null
            };
            if (data is not JsonElement { ValueKind: JsonValueKind.Object } snapshot || StringField(snapshot, "model") != model
                || !snapshot.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            return (items.EnumerateArray().ToArray(), snapshot.TryGetProperty("automaticCompaction", out var automatic)
                && automatic.ValueKind == JsonValueKind.True);
        }
        return ([], false);
    }

    private static bool IsOpenAIHostedTool(ToolInvocationPart tool) => tool.ProviderExecuted == true && tool.Approval is null
        && tool.CallProviderMetadata?.GetValueOrDefault("openai")?.GetValueOrDefault(OpenAIHostedKey) is JsonElement { ValueKind: JsonValueKind.True };

    private static bool HasHostedMcpReceipt(ToolInvocationPart tool, string model) => tool.ProviderExecuted == true && tool.Approval is null
        && tool.State is ("output-available" or "output-error") && NativeMcpApprovals.IsHostedHistoryId(tool.ToolCallId)
        && tool.ResultProviderMetadata?.GetValueOrDefault("openai") is { } metadata
        && metadata.GetValueOrDefault("model") is JsonElement { ValueKind: JsonValueKind.String } scope && scope.ValueEquals(model)
        && metadata.GetValueOrDefault(NativeMcpApprovals.HistoryKey) is JsonElement { ValueKind: JsonValueKind.String };

    private static bool AppendHostedMcp(GatewayCall call, ToolInvocationPart tool, List<ResponseInputItem> input, HashSet<string> seen,
        IEnumerable<UIMessagePart> step)
    {
        if (call.ProviderId != "openai" || !HasHostedMcpReceipt(tool, call.Model)) return false;
        if (!seen.Add(tool.ToolCallId)) return true;
        if (Replay<ResponseInputItem>(tool.ResultProviderMetadata, "openai", NativeItem, ResponseJson.Default) is not
            ResponseMcpCallItem { ApprovalRequestId: null } item || item.Id != tool.ToolCallId)
            throw new ContractException("Invalid hosted MCP replay item.", 403);
        var token = (JsonElement)tool.ResultProviderMetadata!["openai"]![NativeMcpApprovals.HistoryKey];
        NativeMcpApprovals.AppendCompleted(call, item, token.GetString()!, input, step.OfType<ToolInvocationPart>()
            .Where(part => HasHostedMcpReceipt(part, call.Model)).Select(part => part.ToolCallId));
        return true;
    }

    private static bool NativeOpenAIActivity(JsonElement item) => StringField(item, "type") switch
    {
        "tool_search_call" or "tool_search_output" => StringField(item, "execution") == "server",
        "mcp_list_tools" => StringField(item, "server_label") is { Length: > 0 } server && server != "streaik",
        "mcp_call" => StringField(item, "approval_request_id") is null && StringField(item, "server_label") is { Length: > 0 } label
            && label != "streaik" && StringField(item, "id")?.StartsWith("mcp_streaik_", StringComparison.Ordinal) != true,
        _ => false
    };

    private static bool ClientSearchActivity(JsonElement item) => StringField(item, "type") is "tool_search_call" or "tool_search_output"
        && StringField(item, "execution") == "client" && StringField(item, "call_id") is { Length: > 0 };

    private static bool NeedsOpenAIMultiAgent(JsonElement item) => IsSubagent(item)
        || StringField(item, "type") is "multi_agent_call" or "multi_agent_call_output" or "agent_message";

    private static bool VideoActivity(string? type) => type is "video_metadata_call" or "video_metadata_call_output" or "video_read_call" or "video_read_call_output";

    private static bool ClientVideoCall(ResponseVideoCallItem item) => item is { Id.Length: > 0, CallId.Length: > 0, VideoId.Length: > 0, FileId: null }
        && (item.Execution == "client" || item is ResponseVideoReadCallItem { Execution: null })
        && (item is ResponseVideoMetadataCallItem || item is ResponseVideoReadCallItem { Status: "completed" });

    private static bool HostedVideoCall(ResponseVideoCallItem item) => item is { Id.Length: > 0, CallId.Length: > 0, VideoId: null }
        && (item.Execution == "server" || item.Execution is null && item.FileId is { Length: > 0 });

    private static Dictionary<string, ResponseCaller?> AppendOpenAIHistory(GatewayCall call, JsonElement[] snapshot, List<UIMessagePart> step, List<ResponseInputItem> input,
        HashSet<string> seen, List<ResponseToolDefinition> tools, bool includeEncryptedReasoning, bool hostedClientSearch, Action<ToolInvocationPart> replayInterpreter,
        HashSet<ResponseInputItem>? checkpoints)
    {
        Dictionary<string, ResponseCaller?> functions = new(StringComparer.Ordinal);
        var shells = OrderedShellHistory(snapshot, step, seen);
        var searchPairs = new HashSet<int>();
        var searches = new Dictionary<(string? Execution, string? CallId), Queue<int>>();
        var searchIds = new HashSet<string>(StringComparer.Ordinal);
        var hostedVideos = new HashSet<(string? Type, string? CallId)>();
        var searchEnabled = tools.Any(tool => tool.Type == "tool_search" && ToolField(tool, "execution") != "client");
        for (var index = 0; (searchEnabled || hostedClientSearch) && index < snapshot.Length; index++)
        {
            var entry = snapshot[index];
            var type = StringField(entry, "type");
            if (type is not ("tool_search_call" or "tool_search_output") || !(searchEnabled && NativeOpenAIActivity(entry) || hostedClientSearch && ClientSearchActivity(entry))
                || StringField(entry, "status") != "completed" || StringField(entry, "id") is { Length: > 0 } id
                    && (seen.Contains(id) || !searchIds.Add(id))) continue;
            var key = (StringField(entry, "execution"), StringField(entry, "call_id"));
            if (type == "tool_search_call")
            {
                if (!searches.TryGetValue(key, out var queue)) searches[key] = queue = new();
                queue.Enqueue(index);
            }
            else if (searches.TryGetValue(key, out var pending) && pending.TryDequeue(out var preceding))
            {
                searchPairs.Add(preceding);
                searchPairs.Add(index);
            }
        }
        for (var index = 0; index < snapshot.Length; index++)
        {
            var raw = snapshot[index];
            var id = StringField(raw, "id");
            var type = StringField(raw, "type");
            var timing = ResponseTimingItem.IsTimingType(type);
            if (IsDeadlineUpdate(raw) || timing && !tools.Any(tool => tool.Type == "clock")) continue;
            if (type == "program" && (string.IsNullOrEmpty(id) || id == StringField(raw, "call_id") || id.StartsWith("call_", StringComparison.Ordinal)))
                throw new ContractException("OpenAI program history is missing the original item ID.");
            if (id is { Length: > 0 } ? seen.Contains(id) : type != "configuration_update" && !timing && !searchPairs.Contains(index) && !VideoActivity(type)) continue;
            // The snapshot provides ordering only; validated shell cards own both native items.
            if (shells.TryGetValue(index, out var shell))
            {
                if (id is not null) seen.Add(id);
                input.Add(shell);
                continue;
            }
            if (type == "mcp_call" && NativeMcpApprovals.IsHostedHistoryId(id))
            {
                // A snapshot orders the card, but cannot supply or change its authenticated receipt.
                if (step.OfType<ToolInvocationPart>().FirstOrDefault(tool => tool.ToolCallId == id && HasHostedMcpReceipt(tool, call.Model)) is { } card)
                    AppendHostedMcp(call, card, input, seen, step);
                continue;
            }
            if (type == "code_interpreter_call")
            {
                // Like Shell, the snapshot orders the card but cannot supply replayable container state.
                foreach (var card in step.OfType<ToolInvocationPart>().Where(tool => tool.ProviderExecuted == true && tool.ToolCallId == id))
                    replayInterpreter(card);
                continue;
            }
            // MCP approvals/results, gateway-hosted functions, container state and file references must use their existing trust checks.
            if (type is not ("message" or "reasoning" or "web_search_call" or "file_search_call" or "multi_agent_call"
                or "multi_agent_call_output" or "agent_message" or "compaction" or "configuration_update" or "function_call" or "program" or "program_output")
                && !timing && !VideoActivity(type) && !searchPairs.Contains(index) && !(type is ("mcp_list_tools" or "mcp_call") && NativeOpenAIActivity(raw)
                    && tools.Any(tool => tool.Type == "mcp" && ToolField(tool, "server_label") == StringField(raw, "server_label")))) continue;
            if (type == "message" && !ReplayOpenAIMessage(raw)) continue;
            if (type == "reasoning" && (!includeEncryptedReasoning || StringField(raw, "encrypted_content") is not { Length: > 0 })) continue;
            if (type == "compaction" && StringField(raw, "encrypted_content") is not { Length: > 0 }) continue;
            ResponseInputItem? native;
            try { native = raw.Deserialize<ResponseInputItem>(ResponseJson.Default); }
            catch (JsonException) { continue; }
            if (native is null) continue;
            if (native is ResponseVideoCallItem video)
            {
                if (ClientVideoCall(video))
                {
                    if (!step.OfType<ToolInvocationPart>().Any(tool => tool.ToolCallId == video.CallId && ToolName(tool) == type
                        && tool.ProviderExecuted != true && tool.State == "output-available")) continue;
                    video.Execution = "client";
                }
                else if (!HostedVideoCall(video) || !hostedVideos.Add(($"{type}_output", video.CallId))) continue;
            }
            if (native is ResponseVideoOutputItem videoResult && !hostedVideos.Remove((type, videoResult.CallId))) continue;
            if (native is ResponseFunctionCallItem function)
            {
                if (string.IsNullOrEmpty(function.CallId) || GatewayHostedTools.IsReserved(function.Name) || functions.ContainsKey(function.CallId)) continue;
                var tool = step.OfType<ToolInvocationPart>().FirstOrDefault(tool => tool.ProviderExecuted != true && tool.ToolCallId == function.CallId
                    && ToolName(tool) == function.Name && !HostedMcpChatApproval.IsContinuation(tool) && !UpstreamMcpReview.IsReview(tool));
                if (tool is null) continue;
                var space = tool.ToolMetadata?.GetValueOrDefault("namespace");
                if (function.Namespace != (space is { ValueKind: JsonValueKind.String } name ? name.GetString() : null)) continue;
                // The validated UI tool part owns its arguments. Keep the wire form only when the JSON is equivalent.
                var args = ToolInput(tool.Input);
                try
                {
                    using var parsed = JsonDocument.Parse(function.Arguments);
                    if (!JsonElement.DeepEquals(parsed.RootElement, args)) continue;
                }
                catch (JsonException) { continue; }
                functions.Add(function.CallId, function.Caller);
            }
            if (id is not null) seen.Add(id);
            input.Add(native);
            if (native is ResponseCompactionItem) checkpoints?.Add(native);
        }
        return functions;
    }

    private static bool ReplayOpenAIMessage(JsonElement raw)
    {
        if (!raw.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return false;
        return StringField(raw, "role") switch
        {
            "assistant" => content.EnumerateArray().All(part => StringField(part, "type") is "output_text" or "refusal"),
            // Subagents may echo the user prompt; remote attachments still go through the normal attachment path.
            "user" when IsSubagent(raw) => content.EnumerateArray().All(part => StringField(part, "type") == "input_text"),
            _ => false
        };
    }

    private sealed class OpenAIAgentOutput(string model, bool multiAgent, bool includeEncryptedReasoning, bool automaticCompaction, bool persistent, bool hostedClientSearch)
    {
        private sealed class Invocation
        {
            public string? InputKey { get; set; }
            public string? OutputKey { get; set; }
            public Dictionary<string, object>? Output { get; set; }
        }
        private readonly Dictionary<string, Invocation> _tools = new(StringComparer.Ordinal);
        private readonly Dictionary<(string? Execution, string CallId), Queue<string>> _searches = new();
        private readonly HashSet<string> _nativeIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _compactionStarted = new(StringComparer.Ordinal);
        private readonly HashSet<string> _compactionCompleted = new(StringComparer.Ordinal);
        private readonly SortedDictionary<int, JsonElement> _done = [];
        private ToolOutputAvailablePart? _nativeResult;
        private static readonly JsonSerializerOptions Json = ResponseJson.Default;
        private object? _fallbackReplay;

        private static bool Projected(string? type) => type is "multi_agent_call" or "multi_agent_call_output" or "web_search_call";

        public IEnumerable<UIMessagePart> Observe(ResponseStreamPart frame)
        {
            if (frame is not ResponseStreamItemEvent { Item: { } item }) return [];
            if (persistent && frame is ResponseOutputItemDone done)
                _done[done.OutputIndex] = JsonSerializer.SerializeToElement(item, Json);
            if (frame is ResponseOutputItemDone && item.Type == "compaction" && item.Id is { Length: > 0 } id)
                return StartCompaction(id);
            if (frame is ResponseOutputItemDone && item.Type is ("tool_search_call" or "tool_search_output"))
                return ProjectNative(JsonSerializer.SerializeToElement(SearchItem(item), Json));
            if (!multiAgent || !Projected(item.Type) || frame is ResponseOutputItemAdded && item.Type == "multi_agent_call_output") return [];
            return Project(JsonSerializer.SerializeToElement(item, Json), frame is ResponseOutputItemDone, fallbackAgent: frame.Agent?.AgentName);
        }

        private IEnumerable<UIMessagePart> StartCompaction(string id)
        {
            if (_compactionStarted.Add(id)) yield return new ToolCallPart { ToolCallId = $"openai-compaction:{id}", ToolName = CompactionTool,
                Dynamic = true, ProviderExecuted = true, Input = new { }, ProviderMetadata = new()
                { ["openai"] = new() { [OpenAIHostedKey] = true, ["model"] = model, ["itemId"] = id } } };
        }

        private IEnumerable<UIMessagePart> CompleteCompactions(IEnumerable<string> ids, object? replay)
        {
            foreach (var id in ids)
            {
                if (!_compactionCompleted.Add(id)) continue;
                foreach (var part in StartCompaction(id)) yield return part;
                yield return Result($"openai-compaction:{id}", new { status = "completed" }, replay);
                replay = null; // One ordered snapshot per step, not one copy per checkpoint.
            }
        }

        private IEnumerable<UIMessagePart> ProjectNative(JsonElement item, string? fallbackId = null, bool gatewaySearch = false)
        {
            if (!(NativeOpenAIActivity(item) || gatewaySearch) || (StringField(item, "id") ?? fallbackId) is not { Length: > 0 } id || _nativeIds.Contains(id)) yield break;
            var type = StringField(item, "type");
            var key = StringField(item, "call_id") ?? "";
            var searchKey = (StringField(item, "execution"), key);
            if (type is ("tool_search_call" or "tool_search_output") && StringField(item, "status") != "completed") yield break;
            Dictionary<string, Dictionary<string, object>?> metadata = new()
            {
                ["openai"] = new() { [OpenAIHostedKey] = true, [NativeItem] = item, ["model"] = model, ["itemId"] = id }
            };
            string handle = id;
            if (type == "tool_search_output")
            {
                if (!_searches.TryGetValue(searchKey, out var pending) || !pending.TryDequeue(out var matched)) yield break;
                handle = matched;
            }
            else
            {
                var name = type == "tool_search_call" ? "tool_search" : type == "mcp_list_tools" ? "mcp_list_tools" : StringField(item, "name");
                if (name is not { Length: > 0 }) yield break;
                object input = type switch
                {
                    "tool_search_call" => new { arguments = item.GetProperty("arguments"), call_id = StringField(item, "call_id") },
                    "mcp_list_tools" => new { server_label = StringField(item, "server_label") },
                    _ => MessagesHistory.ParseArguments(StringField(item, "arguments") ?? "{}")
                };
                if (type == "tool_search_call")
                {
                    handle = key.Length == 0 ? id : key;
                    if (!_searches.TryGetValue(searchKey, out var queue)) _searches[searchKey] = queue = new();
                    queue.Enqueue(handle);
                }
                _nativeIds.Add(id);
                yield return new ToolCallPart { ToolCallId = handle, ToolName = name, Input = input, Dynamic = true, ProviderExecuted = true, ProviderMetadata = metadata };
                if (type == "tool_search_call") yield break;
            }
            _nativeIds.Add(id);
            // Keep provider errors and empty results in the native item, not in a fabricated client tool_result.
            _nativeResult = new ToolOutputAvailablePart { ToolCallId = handle, Dynamic = true, ProviderExecuted = true,
                Output = type == "tool_search_output" ? new { tools = item.GetProperty("tools") } : item, ProviderMetadata = metadata };
            yield return _nativeResult;
        }

        private static void ReadFields(Dictionary<string, object> target, string? json)
        {
            if (string.IsNullOrEmpty(json)) return;
            try
            {
                using var data = JsonDocument.Parse(json);
                if (data.RootElement.ValueKind != JsonValueKind.Object) return;
                foreach (var field in data.RootElement.EnumerateObject())
                    if (field.Name is ("task_name" or "target" or "timeout_ms" or "timed_out" or "fork_turns")
                        && field.Value.ValueKind is (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                        target[field.Name] = field.Value.Clone();
            }
            catch (JsonException) { }
        }

        private IEnumerable<UIMessagePart> Project(JsonElement item, bool finished, bool terminal = false, string? fallbackAgent = null)
        {
            var type = StringField(item, "type");
            var search = type == "web_search_call";
            var result = type == "multi_agent_call_output";
            var id = StringField(item, search ? "id" : "call_id");
            var name = search ? "web_search" : StringField(item, "action");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) yield break;
            var agent = (item.TryGetProperty("agent", out var owner) ? StringField(owner, "agent_name") : null) ?? fallbackAgent ?? "/root";
            Dictionary<string, Dictionary<string, object>?> metadata = new() { ["openai"] = new() { [OpenAIHostedKey] = true, ["agent"] = agent } };
            if (!_tools.TryGetValue(id, out var tool))
            {
                _tools[id] = tool = new();
                if (!finished) yield return new ToolCallStreamingStartPart { ToolCallId = id, ToolName = name,
                    ProviderExecuted = true, Dynamic = true, ProviderMetadata = metadata };
            }
            if (!finished) yield break;
            var inputChanged = false;
            if (tool.InputKey is null || !result)
            {
                Dictionary<string, object> input = new() { ["agent"] = agent };
                if (search && item.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Object)
                {
                    foreach (var field in action.EnumerateObject())
                        if (field.Name is "type" or "query" or "queries" or "url" or "pattern") input[field.Name] = field.Value;
                }
                else ReadFields(input, StringField(item, "arguments"));
                var key = JsonSerializer.Serialize(input, Json);
                if (tool.InputKey != key)
                {
                    inputChanged = true;
                    tool.InputKey = key;
                    yield return new ToolCallPart { ToolCallId = id, ToolName = name, Input = input, ProviderExecuted = true, Dynamic = true,
                        ProviderMetadata = metadata };
                }
            }
            if (result || search || terminal && tool.Output is null)
            {
                var status = search ? StringField(item, "status") : result ? "completed" : "no_result";
                Dictionary<string, object> output = new() { ["status"] = status is "searching" or "in_progress" ? "stopped" : status ?? "completed" };
                if (status == "failed") output["isError"] = true;
                if (result && item.TryGetProperty("output", out var parts) && parts.ValueKind == JsonValueKind.Array)
                    ReadFields(output, StringField(parts.EnumerateArray().FirstOrDefault(part => StringField(part, "type") == "output_text"), "text"));
                var key = JsonSerializer.Serialize(output, Json);
                if (tool.OutputKey != key)
                {
                    tool.OutputKey = key;
                    tool.Output = output;
                    inputChanged = true;
                }
            }
            if (inputChanged && tool.Output is { } current) yield return Result(id, current);
        }

        private static ToolOutputAvailablePart Result(string id, object output, object? replay = null) => new()
        {
            ToolCallId = id, Output = output, Dynamic = true, ProviderExecuted = true,
            ProviderMetadata = replay is null ? null : new() { ["openai"] = new() { [OpenAIReplayKey] = replay } }
        };

        public IEnumerable<UIMessagePart> Complete(ResponseResult result, bool complete)
        {
            var terminalItems = result.Output.Select(item => item is JsonElement element ? element
                : JsonSerializer.SerializeToElement(item, item.GetType(), Json)).ToArray();
            var items = (terminalItems.Length == 0 ? _done.Values.AsEnumerable() : terminalItems)
                .Where(item => !IsDeadlineUpdate(item))
                .Where(item => StringField(item, "type") != "reasoning" ||
                    includeEncryptedReasoning && StringField(item, "encrypted_content") is { Length: > 0 }).ToArray();
            var compactions = items.Where(item => StringField(item, "type") == "compaction" && StringField(item, "encrypted_content") is { Length: > 0 })
                .Select(item => StringField(item, "id")).OfType<string>().Where(id => id.Length > 0).ToArray();
            var results = items.Where(item => StringField(item, "type") == "multi_agent_call_output")
                .Select(item => StringField(item, "call_id")).ToHashSet(StringComparer.Ordinal);
            var completedSearches = hostedClientSearch ? items.Where(item => ClientSearchActivity(item) && StringField(item, "type") == "tool_search_output"
                && StringField(item, "status") == "completed").Select(item => StringField(item, "call_id")).ToHashSet(StringComparer.Ordinal) : [];
            bool GatewaySearch(JsonElement item) => ClientSearchActivity(item) && completedSearches.Contains(StringField(item, "call_id"));
            for (var index = 0; index < items.Length; index++)
            {
                var item = items[index];
                foreach (var part in ProjectNative(item, $"openai-hosted:{result.Id}:{index}", GatewaySearch(item))) yield return part;
                if (multiAgent && Projected(StringField(item, "type")))
                    foreach (var part in Project(item, true, !results.Contains(StringField(item, "call_id")))) yield return part;
            }
            if (items.Any(IsProgramItem))
            {
                var programPending = complete && !items.Any(item => StringField(item, "type") == "message"
                    && StringField(item, "role") == "assistant" && !IsSubagent(item));
                object programReplay = automaticCompaction && compactions.Length > 0
                    ? new { model, items, programPending, automaticCompaction = true } : new { model, items, programPending };
                foreach (var part in CompleteCompactions(compactions, null)) yield return part;
                var parents = items.Where(item => StringField(item, "type") == "program")
                    .Select(item => StringField(item, "call_id")).ToHashSet(StringComparer.Ordinal);
                var outputs = items.Where(item => StringField(item, "type") == "program_output").ToLookup(item => StringField(item, "call_id"));
                var anchorProgram = true;
                foreach (var item in items.Where(IsProgramItem))
                {
                    var callId = StringField(item, "call_id");
                    var isOutput = StringField(item, "type") == "program_output";
                    if (isOutput && parents.Contains(callId)) continue;
                    var handle = $"openai-program:{StringField(item, "id") ?? callId}";
                    Dictionary<string, Dictionary<string, object>?> Metadata(JsonElement native, bool includeReplay = false)
                    {
                        Dictionary<string, object> metadata = new() { [OpenAIHostedKey] = true, [NativeItem] = native, ["model"] = model };
                        if (includeReplay) metadata[OpenAIReplayKey] = programReplay;
                        return new() { ["openai"] = metadata };
                    }
                    yield return new ToolCallPart { ToolCallId = handle, ToolName = "programmatic_tool_calling", Dynamic = true, ProviderExecuted = true,
                        Input = isOutput ? new { } : (object)new { code = StringField(item, "code") }, ProviderMetadata = Metadata(item, anchorProgram) };
                    anchorProgram = false;
                    var output = isOutput ? item : outputs[callId].LastOrDefault();
                    if (output.ValueKind == JsonValueKind.Object)
                        yield return new ToolOutputAvailablePart { ToolCallId = handle, Dynamic = true, ProviderExecuted = true,
                            Output = new { result = StringField(output, "result"), status = StringField(output, "status") }, ProviderMetadata = Metadata(output) };
                }
                yield break;
            }
            // Ordinary Responses also need ordered replay when a later turn uses the native endpoint.
            var replay = new { model, items = items.Where(item => StringField(item, "type") is
                "message" or "reasoning" or "function_call" or "web_search_call" or "file_search_call" or "compaction" or "configuration_update"
                or "multi_agent_call" or "multi_agent_call_output" or "agent_message" or "shell_call" or "shell_call_output" or "code_interpreter_call"
                || NativeOpenAIActivity(item) || GatewaySearch(item) || VideoActivity(StringField(item, "type")) || ResponseTimingItem.IsTimingType(StringField(item, "type"))
                || StringField(item, "type") == "mcp_call" && NativeMcpApprovals.IsHostedHistoryId(StringField(item, "id")))
                .Select(item => StringField(item, "type") == "code_interpreter_call"
                    ? JsonSerializer.SerializeToElement(new { type = "code_interpreter_call", id = StringField(item, "id") }, Json)
                    : item).ToArray() };
            if (replay.items.Length == 0) yield break;
            var videoCalls = new Dictionary<(string? Type, string CallId), string>();
            var videoAnchor = false;
            foreach (var raw in replay.items.Where(item => VideoActivity(StringField(item, "type"))))
            {
                var item = raw.Deserialize<ResponseInputItem>(Json);
                if (item is ResponseVideoCallItem { CallId: { } callId } call && (HostedVideoCall(call) || complete && ClientVideoCall(call)))
                {
                    var client = ClientVideoCall(call);
                    var handle = client ? callId : call.Id!;
                    if (!videoCalls.TryAdd(($"{call.Type}_output", callId), handle)) continue;
                    var metadata = new Dictionary<string, object> { [NativeItem] = raw, [OpenAIHostedKey] = !client, ["model"] = model };
                    if (!videoAnchor) { metadata[OpenAIReplayKey] = replay; videoAnchor = true; }
                    yield return new ToolCallPart { ToolCallId = handle, ToolName = call.Type!, Input = raw, Dynamic = true,
                        ProviderExecuted = !client, ProviderMetadata = new() { ["openai"] = metadata } };
                }
                else if (item is ResponseVideoOutputItem { CallId: { } outputId } output
                    && videoCalls.TryGetValue((output.Type, outputId), out var handle))
                    yield return new ToolOutputAvailablePart { ToolCallId = handle, Output = output.Output ?? raw, Dynamic = true, ProviderExecuted = true };
            }
            if (compactions.Length > 0)
            {
                foreach (var part in CompleteCompactions(compactions, automaticCompaction
                    ? new { model, replay.items, automaticCompaction = true } : replay)) yield return part;
                yield break;
            }
            var anchor = _tools.LastOrDefault(pair => pair.Value.Output is not null);
            if (_nativeResult is { } native)
            {
                var metadata = new Dictionary<string, object>(native.ProviderMetadata!["openai"]!) { [OpenAIReplayKey] = replay };
                yield return new ToolOutputAvailablePart { ToolCallId = native.ToolCallId, Dynamic = true, ProviderExecuted = true,
                    Output = native.Output, ProviderMetadata = new() { ["openai"] = metadata } };
            }
            else if (anchor.Value?.Output is { } output) yield return Result(anchor.Key, output, replay);
            else if (!videoAnchor) _fallbackReplay = replay;
        }

        private static bool IsProgramItem(JsonElement item) => StringField(item, "type") is "program" or "program_output";

        public Dictionary<string, object>? WithFallback(Dictionary<string, object>? metadata)
        {
            if (_fallbackReplay is not { } replay) return metadata;
            metadata ??= new();
            metadata[OpenAIReplayKey] = replay;
            _fallbackReplay = null;
            return metadata;
        }
    }
}
