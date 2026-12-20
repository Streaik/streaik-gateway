using System.Text.Json;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string AsyncCaptureKey = "streaikNativeAsyncTurn";
    private const string AsyncReplayKey = "streaikNativeAsyncReplay";
    private static bool OpenAIWaitSchema(JsonElement fields) => fields.ValueKind == JsonValueKind.Object
        && fields.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
        && properties.TryGetProperty("task_handles", out var handles) && StringField(handles, "type") == "array"
        && handles.TryGetProperty("items", out var items) && StringField(items, "type") == "string"
        && fields.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
        && required.GetArrayLength() == 1 && required[0].ValueKind == JsonValueKind.String && required[0].ValueEquals("task_handles");

    private static bool HasClientWait(GatewayCall call, ChatRequest request)
    {
        if (call.ProviderId == "openai" && request.Tools?.Any(tool => tool.Name == WaitToolDefinition.OpenAIName
            && !tool.Async && tool.InputSchema is { } schema && OpenAIWaitSchema(ToolInput(schema))) == true) return true;
        if (Option(request, call.ProviderId, "tools") is not { ValueKind: JsonValueKind.Array } tools) return false;
        return tools.EnumerateArray().Any(tool => call.ProviderId switch
        {
            "anthropic" => StringField(tool, "name") == "wait" && StringField(tool, "type") == WaitToolDefinition.AnthropicType,
            "openai" => StringField(tool, "type") == "function" && StringField(tool, "name") == WaitToolDefinition.OpenAIName
                && tool.TryGetProperty("parameters", out var schema) && OpenAIWaitSchema(schema)
                && (!tool.TryGetProperty("async", out var asynchronous) || asynchronous.ValueKind == JsonValueKind.False),
            _ => false
        });
    }
    private static MessageMetadataUIPart AsyncCapture(IEnumerable<object> items, string? stop = null) => new()
    {
        MessageMetadata = new() { [AsyncCaptureKey] = new { id = Guid.NewGuid().ToString("N"), stop, items } }
    };

    // API Chat clients still submit their signed approval records. Native history contributes
    // ordering and result timing, never permission to execute a local or hosted tool.
    private sealed class AsyncReplay(GatewayCall call, string dialect)
    {
        private readonly Dictionary<string, (bool Approved, bool Async, int Round)> calls = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ToolInvocationPart> memoryReads = new(StringComparer.Ordinal);
        private readonly HashSet<string> finished = new(StringComparer.Ordinal);
        private readonly HashSet<string> running = new(StringComparer.Ordinal);
        private readonly HashSet<UIMessage> consumed = new(ReferenceEqualityComparer.Instance);
        private int round;

        internal bool TryAppend(UIMessage message, List<ResponseInputItem> output)
        {
            if (Read(message) is not { } items) return false;
            if (!consumed.Add(message)) return true;
            foreach (var raw in items.EnumerateArray())
            {
                var item = raw.Deserialize<ResponseInputItem>(ResponseJson.Default);
                switch (item)
                {
                    case ResponseInputMessage { Role: ResponseRole.Assistant, Agent: null } when ReplayOpenAIMessage(raw):
                    case ResponseReasoningItem { Agent: null, EncryptedContent.Length: > 0 }:
                        output.Add(item);
                        break;
                    case ResponseFunctionCallItem function when function.Caller is (null or { Type: "direct" }) && !IsSubagent(raw):
                        Register(message, function.CallId, function.Name, JsonSerializer.Deserialize<JsonElement>(function.Arguments), function.Async == true);
                        output.Add(function);
                        break;
                    case ResponseFunctionCallOutputItem { CallId: { } id, Caller: null } result when result.StructuredOutput is null || memoryReads.ContainsKey(id):
                        if (!Answer(id, false, messages: false)) { result.Output = "The user declined to run this tool."; result.StructuredOutput = null; }
                        else if (memoryReads.TryGetValue(id, out var memory) && result.StructuredOutput is not null)
                        {
                            result.StructuredOutput = MemoryResponsesContent(memory) ?? throw InvalidAsyncHistory();
                            result.Output = "";
                        }
                        output.Add(result);
                        break;
                    default: throw InvalidAsyncHistory();
                }
            }
            return true;
        }

        internal bool TryAppend(UIMessage message, MessagesHistory history)
        {
            if (Read(message) is not { } items) return false;
            if (!consumed.Add(message)) return true;
            foreach (var raw in items.EnumerateArray())
            {
                var turn = raw.Deserialize<MessageParam>(MessagesJson.Default);
                if (turn?.Content.Blocks is not { Count: > 0 } blocks) throw InvalidAsyncHistory();
                if (turn.Role == "assistant")
                {
                    round++;
                    foreach (var block in blocks)
                    {
                        if (block is { Type: "tool_use", Id: { } id, Name: { } name, Input: { } input, Caller: null or { Type: "direct" } })
                            Register(message, id, name, input, asyncCall: true);
                        else if (block.Type is not ("text" or "thinking" or "redacted_thinking")) throw InvalidAsyncHistory();
                        history.Add("assistant", block);
                    }
                }
                else if (turn.Role == "user")
                {
                    var results = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var block in blocks)
                    {
                        if (block is not { Type: "tool_result", ToolUseId: { } id } || !results.Add(id)
                            || block.Status is not (null or "running" or "completed" or "failed") || block.Status is not null && block.IsError is not null)
                            throw InvalidAsyncHistory();
                        if (!Answer(id, block.Status == "running", messages: true))
                        {
                            block.Content = new MessagesContent("The user declined to run this tool.");
                            block.IsError = true;
                            block.Status = null;
                        }
                        history.Add("user", block);
                    }
                }
                else throw InvalidAsyncHistory();
            }
            return true;
        }

        private JsonElement? Read(UIMessage message)
        {
            if (message.Metadata?.GetValueOrDefault(AsyncReplayKey) is not JsonElement snapshot) return null;
            if (message.Role != Role.assistant || snapshot.ValueKind != JsonValueKind.Object) throw InvalidAsyncHistory();
            if (StringField(snapshot, "model") != call.Model || StringField(snapshot, "dialect") != dialect) return null;
            if (!snapshot.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is 0 or > 256)
                throw InvalidAsyncHistory();
            return items;
        }

        private void Register(UIMessage message, string id, string name, JsonElement input, bool asyncCall)
        {
            var invocation = message.Parts.OfType<ToolInvocationPart>().FirstOrDefault(part => part.ToolCallId == id);
            if (id.Length is 0 or > 256 || GatewayHostedTools.IsReserved(name) || invocation is null || invocation.ProviderExecuted == true
                || invocation.Approval is not { Approved: { } approved } || ToolName(invocation) != name
                || !JsonElement.DeepEquals(input, ToolInput(invocation.Input)) || !calls.TryAdd(id, (approved, asyncCall, round)))
                throw InvalidAsyncHistory();
            if (name is "memory" or "local_memory_view") memoryReads.Add(id, invocation);
        }

        private bool Answer(string id, bool live, bool messages)
        {
            if (!calls.TryGetValue(id, out var call) || finished.Contains(id) || live && (!call.Approved || !call.Async || round != call.Round)
                || messages && running.Contains(id) && round <= call.Round)
                throw InvalidAsyncHistory();
            if (live) { if (!running.Add(id)) throw InvalidAsyncHistory(); }
            else finished.Add(id);
            return call.Approved;
        }
    }

    private static ContractException InvalidAsyncHistory() => new("Invalid async API Chat history or missing client tool approval.", 422);
}
