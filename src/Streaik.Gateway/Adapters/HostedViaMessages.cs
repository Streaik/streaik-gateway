using System.Text;
using System.Text.Json;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.Anthropic;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Tools;

namespace Streaik.Gateway;

internal static partial class ProtocolAdapters
{
    // Internal only: a lossy Responses projection cannot be used to replay a Messages turn.
    internal sealed class NativeAssistantTurn(List<MessageContentBlock> blocks, string? stopReason = null, MessagesContainer? container = null) : ResponseInputItem
    {
        internal List<MessageContentBlock> Blocks { get; } = blocks;
        internal string? StopReason { get; } = stopReason;
        internal MessagesContainer? Container { get; } = container;
    }

    internal static List<MessageParam> HostedMessagesPrefix(IEnumerable<ResponseInputItem> items, List<ResponseToolDefinition>? tools)
    {
        if (!items.Any()) return [];
        var history = new MessagesHistory();
        AddHostedMessageHistory(history, items, AnthropicToolSearch.DeferredFunctions(tools));
        return history.Build("", null, null, null, true).Messages;
    }

    internal static void TrackCodeParent(HashSet<string> parents, MessageContentBlock block)
    {
        if (block is { Type: "server_tool_use", Name: AnthropicProvider.CodeExecutionName, Id: { Length: > 0 } id }) parents.Add(id);
        if (block.Type == "code_execution_tool_result" && block.ToolUseId is { } completed) parents.Remove(completed);
    }

    internal static bool PermitsAnthropicFunction(JsonElement tool, MessageContentBlock block)
    {
        if (block.Name == "memory" && WireName(tool) == "memory"
            && tool.TryGetProperty("type", out var memory) && memory.ValueKind == JsonValueKind.String && memory.ValueEquals(VercelAdapter.NativeMemoryType))
            return block.Caller is null or { Type: "direct" };
        if (WireName(tool) != block.Name || !tool.TryGetProperty("input_schema", out var schema) || schema.ValueKind != JsonValueKind.Object
            || tool.TryGetProperty("type", out var type) && (type.ValueKind != JsonValueKind.String || !type.ValueEquals("custom"))) return false;
        if (AnthropicProvider.IsProgrammaticCaller(block.Caller?.Type)) return AnthropicProvider.HasProgrammaticCallers(tool);
        return block.Caller is (null or { Type: "direct" }) && (!tool.TryGetProperty("allowed_callers", out var callers)
            || callers.ValueKind == JsonValueKind.Array && callers.EnumerateArray().Any(caller => caller.ValueKind == JsonValueKind.String && caller.ValueEquals("direct")));
    }

    private static JsonElement? AnthropicContainerIdField(JsonElement? container) =>
        container is { ValueKind: JsonValueKind.Object } options ? (options.TryGetProperty("id", out var id) ? id : null) : container;

    internal static string? AnthropicContainerId(JsonElement? container) =>
        AnthropicContainerIdField(container) is { ValueKind: JsonValueKind.String } id ? id.GetString() : null;

    internal static bool MatchesAnthropicContainer(JsonElement? container, string id)
    {
        var requested = AnthropicContainerIdField(container);
        return requested is null or { ValueKind: JsonValueKind.Null }
            || requested is { ValueKind: JsonValueKind.String } value && value.ValueEquals(id);
    }

    internal static JsonElement BindAnthropicContainer(JsonElement? container, string id)
    {
        if (container is not { ValueKind: JsonValueKind.Object } options) return JsonSerializer.SerializeToElement(id);
        if (AnthropicContainerId(options) == id) return options;
        // Bind the live ID on the outgoing request without changing the saved skills or other native options.
        var properties = options.Deserialize<Dictionary<string, JsonElement>>()!;
        properties["id"] = JsonSerializer.SerializeToElement(id);
        return JsonSerializer.SerializeToElement(properties);
    }

    internal static HashSet<string> ResumingCodeParents(IReadOnlyList<MessageParam>? messages, string? containerId)
    {
        HashSet<string> parents = new(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(containerId) || messages is not { Count: >= 2 }
            || messages[^2] is not { Role: "assistant", Content.Blocks: { } pause }
            || messages[^1] is not { Role: "user", Content.Blocks: { Count: > 0 } results }
            || results.Any(block => block.Type != "tool_result")) return parents;
        var pending = pause.Where(block => block.Type == "tool_use").ToArray();
        if (pending.Any(block => string.IsNullOrEmpty(block.Id)) || pending.Length != results.Count || pending.Select(block => block.Id).ToHashSet().Count != results.Count
            || !pending.Select(block => block.Id).ToHashSet().SetEquals(results.Select(block => block.ToolUseId))) return parents;
        foreach (var block in messages.Where(message => message.Role == "assistant").SelectMany(message => message.Content.Blocks ?? []))
            TrackCodeParent(parents, block);
        parents.IntersectWith(pending.Where(block => AnthropicProvider.IsProgrammaticCaller(block.Caller?.Type)).Select(block => block.Caller!.ToolId!));
        return parents;
    }

    private static void AddHostedMessageHistory(MessagesHistory history, IEnumerable<ResponseInputItem> items, HashSet<string>? deferred)
    {
        var searches = new HashSet<string>(StringComparer.Ordinal);
        var outputs = new List<ResponseFunctionCallOutputItem>();
        void Flush()
        {
            foreach (var result in outputs)
            {
                var references = deferred is not null && result.CallId is { } id && searches.Contains(id) ? AnthropicToolSearch.References(result.Output, deferred) : null;
                history.Result(result.CallId!, references ?? new MessagesContent(result.Output),
                    result.Status == "running" ? null : result.Status == "failed", result.Status == "running" ? "running" : null);
            }
            outputs.Clear();
        }
        foreach (var item in items)
            switch (item)
            {
                case NativeAssistantTurn turn:
                    Flush();
                    foreach (var block in turn.Blocks)
                    {
                        history.Add("assistant", block);
                        if (deferred is not null && block is { Type: "tool_use", Name: HostedToolTurn.ToolSearch, Id: { } id }) searches.Add(id);
                    }
                    break;
                case ResponseFunctionCallOutputItem { StructuredOutput: null } result:
                    outputs.Add(result);
                    break;
                default: throw new InvalidOperationException("Unexpected hosted Messages continuation item.");
            }
        Flush();
    }

    private static void ApplyHostedMessagesContainer(MessagesRequest native, ResponseRequest round, JsonElement? original)
    {
        // Reuse the provider's container only during this active request and only for programmatic results.
        var previous = round.Input?.Items?.OfType<NativeAssistantTurn>().LastOrDefault();
        native.Container = previous?.Container?.Id is { Length: > 0 } id
            && previous.Blocks.Any(block => block.Type == "tool_use" && AnthropicProvider.IsProgrammaticCaller(block.Caller?.Type))
            ? BindAnthropicContainer(original, id) : original;
    }

    private static MessagesRequest HostedChatHistory(MessagesRequest native, IReadOnlyList<MessageParam> initial,
        MessagesContent? system, ResponseRequest round, bool anthropic = false)
    {
        var history = new MessagesHistory();
        foreach (var message in initial)
        {
            history.Text(message.Role, message.Content.Text);
            foreach (var block in message.Content.Blocks ?? []) history.Add(message.Role, block);
        }
        history.Text("system", system?.Text);
        foreach (var block in system?.Blocks ?? []) history.Add("system", block);
        history.Text("system", round.Instructions);
        AddHostedMessageHistory(history, round.Input?.Items ?? [], anthropic ? AnthropicToolSearch.DeferredFunctions(round.Tools) : null);
        return history.Build(native.Model, native.MaxTokens, native.Temperature, native.TopP, stream: true);
    }

    internal static MessagesRequest PrepareHostedCompletionsRound(MessagesRequest initial, ResponseRequest round,
        MessageToolChoice? choice)
    {
        var request = HostedChatHistory(initial, initial.Messages, initial.System, round);
        if (choice?.Type != "none")
        {
            request.Tools = [.. initial.Tools ?? [], .. (round.Tools ?? []).Select(tool => MessageFunction(tool))];
            if (request.Tools.Count > 0) request.ToolChoice = new()
            {
                Type = choice?.Type ?? "auto", Name = choice?.Name, DisableParallelToolUse = true
            };
        }
        return request;
    }

    internal static void PrepareHostedChatRound(MessagesRequest native, IReadOnlyList<MessageParam> initial,
        MessagesContent? system, IEnumerable<JsonElement> tools, ResponseRequest round, JsonElement? originalContainer = null)
    {
        var request = HostedChatHistory(native, initial, system, round, anthropic: true);
        // Share the already-coalesced messages on the first round so staged file IDs stay in the continuation history.
        native.Messages = round.Input?.Items is { Count: > 0 } ? request.Messages : [.. initial];
        native.System = request.System;
        ApplyHostedMessagesContainer(native, round, originalContainer);
        if (native.ToolChoice?.Type != "none")
        {
            var functions = (round.Tools ?? []).Select(tool => MessageFunction(tool, anthropic: true))
                .Select(tool => JsonSerializer.SerializeToElement(tool, MessagesJson.Default));
            var all = tools.Concat(functions).ToArray();
            if (all.Length == 0)
            {
                native.AdditionalProperties?.Remove("tools");
                native.Tools = null;
                native.ToolChoice = null;
                return;
            }
            (native.AdditionalProperties ??= new(StringComparer.Ordinal))["tools"] = JsonSerializer.SerializeToElement(all);
            native.Tools = null;
            var programmatic = all.Any(AnthropicProvider.HasProgrammaticCallers);
            (native.ToolChoice ??= new MessageToolChoice { Type = "auto" }).DisableParallelToolUse = programmatic ? null : true;
            if (programmatic && native.ToolChoice.Type == "any" && round.Input?.Items is { Count: > 0 }
                && round.ToolChoice is "auto") native.ToolChoice.Type = "auto";
        }
    }

    internal static Func<ResponseRequest, Task<GatewayHostedTools.Round>> HostedMessagesReader(GatewayCall call,
        IMessagesProvider provider, ResponseRequest initial, McpToolDefinition[] mcp)
    {
        StreaikGateway.ValidateAnthropicMessageInputs(call, initial.MaxOutputTokens);
        var listings = MessagesMcp.CanReplayListings(call.Headers, mcp.Length != 0);
        // Validate connector options before the gateway opens any hosted sessions.
        if (mcp.Length != 0)
            MessagesMcp.Add(mcp, new MessagesRequest { Model = call.NativeModel, MaxTokens = initial.MaxOutputTokens!.Value, Messages = [] }, call.Headers);
        IReadOnlyList<ResponseInputItem> previousMcp = [];
        return async round =>
        {
            var request = ToMessages(round, mcp, listings, anthropic: true);
            var headers = AnthropicToolSearch.Headers(mcp.Length == 0 ? call.Headers : MessagesMcp.Add(mcp, request, call.Headers), round.Tools);
            if (mcp.Length != 0 && round.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } choice && choice.ValueEquals("none"))
                request.ToolChoice = new() { Type = "none" };
            var result = await ReadHostedMessagesRoundAsync(call, provider, request, headers, nativeMcp: mcp.Length != 0, earlierMcp: previousMcp);
            // Intermediate rounds are not streamed to the client. Keep their provider MCP activity in the final response.
            previousMcp = result.Result.OutputItems.Where(item => item is ResponseMcpListToolsItem
                or ResponseMcpCallItem { Status: "completed" or "failed" }).ToArray();
            return result;
        };
    }

    internal static async Task<GatewayHostedTools.Round> ReadHostedMessagesRoundAsync(GatewayCall call, IMessagesProvider provider,
        MessagesRequest request, IReadOnlyDictionary<string, string> headers, bool nativeMcp,
        Action<IReadOnlyList<MessageStreamPart>>? captureChat = null, IReadOnlyList<ResponseInputItem>? earlierMcp = null)
    {
        if (request.Stream != true)
        {
            var message = await provider.CreateMessageAsync(request, headers, call.Ct);
            return new(MessagesRoundResult(call, message, nativeMcp, hosted: true, earlierMcp: earlierMcp), [],
                NativeAssistantTurn: new NativeAssistantTurn(message.Content.ToList(), message.StopReason, message.Container),
                MessagesPaused: request.Resumption?.Type == "enabled" && message.StopReason is "max_tokens" or "pause_turn" or "server_timeout");
        }

        return await ReadHostedMessageUpdatesAsync(call, provider.StreamMessageAsync(request, headers, call.Ct), nativeMcp, captureChat, earlierMcp,
            resumable: request.Resumption?.Type == "enabled");
    }

    internal static async Task<GatewayHostedTools.Round> ReadHostedMessageUpdatesAsync(GatewayCall call, IAsyncEnumerable<MessageStreamPart> source,
        bool nativeMcp = false, Action<IReadOnlyList<MessageStreamPart>>? captureChat = null, IReadOnlyList<ResponseInputItem>? earlierMcp = null,
        bool requireToolStop = false, bool resumable = false)
    {
        var events = new List<MessageStreamPart>();
        var blocks = new SortedDictionary<int, (MessageContentBlock Block, StringBuilder Arguments)>();
        var id = "";
        string? stop = null;
        MessagesContainer? container = null;
        async IAsyncEnumerable<MessageStreamPart> Read()
        {
            var count = 0;
            await foreach (var part in source.WithCancellation(call.Ct))
            {
                if (++count > 16384) throw new ContractException("The hosted response exceeded the stream event limit.", 502);
                if (captureChat is not null) events.Add(part);
                var index = part.Index ?? -1;
                switch (part)
                {
                    case { Type: "message_start", Message: { Id: { Length: > 0 } messageId } message }:
                        id = messageId; container = message.Container; break;
                    case { Type: "content_block_start", ContentBlock: { } block }:
                        // Response translation also assembles deltas; keep that projection separate from replay history.
                        blocks.Add(index, (JsonSerializer.SerializeToElement(block, MessagesJson.Default)
                            .Deserialize<MessageContentBlock>(MessagesJson.Default)!, new StringBuilder()));
                        break;
                    case { Type: "content_block_delta", Delta: { } delta } when blocks.TryGetValue(index, out var current):
                        if (delta.Text is { } text) current.Block.Text += text;
                        if (delta.Thinking is { } thought) current.Block.Thinking += thought;
                        if (delta.Signature is { } signature) current.Block.Signature += signature;
                        if (delta.PartialJson is { } args) current.Arguments.Append(args);
                        if (delta.Citation is { } citation) (current.Block.Citations ??= []).Add(citation);
                        break;
                    case { Type: "content_block_stop" } when blocks.TryGetValue(index, out var current):
                        if (part.Incomplete == true) blocks.Remove(index);
                        else if (current.Arguments.Length != 0) current.Block.Input = MessagesHistory.ParseArguments(current.Arguments.ToString());
                        break;
                    case { Type: "message_delta" }:
                        stop = part.Delta?.StopReason ?? stop; container = part.Delta?.Container ?? container; break;
                    case { Type: "message_stop" }:
                        if (id.Length == 0) throw new IOException("Missing upstream message ID.");
                        if (part.AdditionalProperties?.GetValueOrDefault(GoogleGeminiProvider.InteractionReplayKey) is { ValueKind: JsonValueKind.Object } snapshot)
                            blocks.Add(int.MaxValue, (new() { Type = GoogleGeminiProvider.InteractionReplayKey, Data = snapshot.GetRawText() }, new()));
                        yield return part;
                        yield break;
                    case { Type: "error" }: throw new UpstreamStreamException(part.Error?.Message);
                }
                yield return part;
            }
            throw new IOException("Messages ended without message_stop.");
        }

        List<ResponseStreamPart> responseEvents = [];
        ResponseResult? result = null;
        if (captureChat is not null)
        {
            await foreach (var _ in Read()) { }
            captureChat(events);
            var calls = blocks.Where(entry => (!resumable || stop == "tool_use") && entry.Value.Block.Type == "tool_use")
                .Select(entry => OutputItem(id, entry.Key, entry.Value.Block)).ToList();
            result = ResponseResultFrom(id, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), calls, null, stop);
            if (requireToolStop && calls.Count != 0 && stop != "tool_use") result.Status = "incomplete";
        }
        else
        {
            await foreach (var part in ResponseUpdates(Read(), nativeMcp: nativeMcp, hosted: true, earlierMcp: earlierMcp,
                anthropic: call.ProviderId == "anthropic"))
            {
                responseEvents.Add(part);
                if (part is ResponseCompleted completed) result = completed.Response;
                else if (part is ResponseIncompleteEvent incomplete) result = incomplete.Response;
            }
        }
        return new(result ?? throw new IOException("Missing hosted Messages result."), responseEvents,
            NativeAssistantTurn: new NativeAssistantTurn(blocks.Values.Where(value => !resumable || stop == "tool_use" || value.Block.Type != "tool_use")
                .Select(value => value.Block).ToList(), stop, container),
            MessagesPaused: resumable && stop is "max_tokens" or "pause_turn" or "server_timeout");
    }
}
