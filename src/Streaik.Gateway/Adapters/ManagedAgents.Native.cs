using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Streaik.Gateway;

internal static partial class ManagedAgents
{
    private static async Task WriteNativeAsync(Turn turn, Protocol protocol, bool stream)
    {
        var wire = new NativeWriter(turn, protocol, stream);
        await wire.StartAsync();
        if (turn.Session is { } session) await wire.ProviderToolAsync(session);

        var calls = new Dictionary<string, ProviderTool>(StringComparer.Ordinal);
        await foreach (var item in turn.ReadAsync())
        {
            foreach (var text in AgentText(item)) await wire.TextAsync(text, item);
            if (AgentTool(item) is { } tool && calls.TryAdd(tool.Id, tool)) await wire.ProviderToolAsync(tool);
            if (AgentToolResultId(item) is { } id && calls.TryGetValue(id, out var called))
                await wire.ProviderToolAsync(called with { Output = item, Event = item }, resultOnly: true);
        }
        foreach (var tool in turn.PendingCustomTools) await wire.CustomToolAsync(tool);
        await wire.FinishAsync();
    }

    private sealed class NativeWriter(Turn turn, Protocol protocol, bool stream)
    {
        private readonly List<object> output = [];
        private readonly List<object> chatTools = [];
        private readonly List<object> providerTools = [];
        private readonly StringBuilder chatText = new();
        private int sequence;
        private int clientToolCount;
        private GatewayCall Call => turn.Call;
        private HttpResponse Http => Call.Context.Response;
        private string ResponseId => (protocol switch { Protocol.Chat => "chatcmpl_", Protocol.Responses => "resp_", _ => "msg_" }) + turn.Id;
        private long Created => turn.Created.ToUnixTimeSeconds();
        private long TotalInput => turn.InputTokens + turn.CacheRead + turn.CacheWrite;
        private object ChatUsage => new { prompt_tokens = TotalInput, completion_tokens = turn.OutputTokens,
            total_tokens = TotalInput + turn.OutputTokens, prompt_tokens_details = new { cached_tokens = turn.CacheRead } };
        private object ResponsesUsage => new { input_tokens = TotalInput, output_tokens = turn.OutputTokens,
            total_tokens = TotalInput + turn.OutputTokens, input_tokens_details = new { cached_tokens = turn.CacheRead },
            output_tokens_details = new { reasoning_tokens = 0 } };
        private object MessagesUsage(bool start = false) => new { input_tokens = start ? 0 : turn.InputTokens, output_tokens = start ? 0 : turn.OutputTokens,
            cache_read_input_tokens = start ? 0 : turn.CacheRead, cache_creation_input_tokens = start ? 0 : turn.CacheWrite };
        private string ChatStop => clientToolCount > 0 ? "tool_calls" : turn.Stop switch { "budget_reached" => "length", "refusal" => "content_filter", _ => "stop" };
        private string MessagesStop => clientToolCount > 0 ? "tool_use" : turn.Stop switch
            { "budget_reached" or "requires_action" => "pause_turn", "refusal" => "refusal", _ => "end_turn" };
        private string ResponseStatus => turn.Failed ? "failed" : turn.Stop is "budget_reached" or "refusal" || turn.NeedsAction && clientToolCount == 0
            ? "incomplete" : "completed";
        private object Error => new { type = "api_error", code = "anthropic_managed_agent_error", message = turn.Error };

        public async Task StartAsync()
        {
            if (!stream) return;
            Http.ContentType = "text/event-stream";
            Http.Headers.CacheControl = "no-cache";
            switch (protocol)
            {
                case Protocol.Chat: await ChatAsync(new { role = "assistant" }); break;
                case Protocol.Messages: await FrameAsync("message_start", new { message = Message(start: true) }); break;
                case Protocol.Responses: await FrameAsync("response.created", new { response = Response(start: true) }); break;
            }
        }

        public async Task TextAsync(string text, JsonElement item)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (protocol == Protocol.Chat)
            {
                chatText.Append(text);
                if (stream) await ChatAsync(new { content = text }, metadata: new { anthropic = new { @event = item } });
            }
            else if (protocol == Protocol.Messages)
            {
                var index = output.Count;
                output.Add(new { type = "text", text, provider_metadata = new { anthropic = new { @event = item } } });
                if (!stream) return;
                await FrameAsync("content_block_start", new { index, content_block = new { type = "text", text = "" } });
                await FrameAsync("content_block_delta", new { index, delta = new { type = "text_delta", text } });
                await FrameAsync("content_block_stop", new { index, provider_metadata = new { anthropic = new { @event = item } } });
            }
            else
            {
                var index = output.Count;
                var id = $"msg_{turn.Id}_{index}";
                var part = new { type = "output_text", text, annotations = Array.Empty<object>(), provider_metadata = new { anthropic = new { @event = item } } };
                var finished = new { id, type = "message", role = "assistant", status = "completed", content = new[] { part } };
                output.Add(finished);
                if (!stream) return;
                var empty = new { type = "output_text", text = "", annotations = Array.Empty<object>() };
                await FrameAsync("response.output_item.added", new { output_index = index, item = new { id, type = "message", role = "assistant", status = "in_progress", content = Array.Empty<object>() } });
                await FrameAsync("response.content_part.added", new { item_id = id, output_index = index, content_index = 0, part = empty });
                await FrameAsync("response.output_text.delta", new { item_id = id, output_index = index, content_index = 0, delta = text });
                await FrameAsync("response.output_text.done", new { item_id = id, output_index = index, content_index = 0, text });
                await FrameAsync("response.content_part.done", new { item_id = id, output_index = index, content_index = 0, part });
                await FrameAsync("response.output_item.done", new { output_index = index, item = finished });
            }
        }

        public async Task CustomToolAsync(JsonElement tool)
        {
            var id = Str(tool, "id")!;
            var name = Str(tool, "name")!;
            var input = ToolInput(tool);
            var metadata = new { anthropic = new { @event = tool } };
            var toolIndex = clientToolCount++;
            if (protocol == Protocol.Chat)
            {
                var function = new { name, arguments = input.GetRawText() };
                chatTools.Add(new { type = "function", id, function, provider_metadata = metadata });
                if (stream) await ChatAsync(new { tool_calls = new[] { new { index = toolIndex, id, type = "function", function, provider_metadata = metadata } } });
            }
            else if (protocol == Protocol.Messages)
            {
                var index = output.Count;
                output.Add(new { type = "tool_use", id, name, input, provider_metadata = metadata });
                if (!stream) return;
                await FrameAsync("content_block_start", new { index, content_block = new { type = "tool_use", id, name, input = new { }, provider_metadata = metadata } });
                await FrameAsync("content_block_delta", new { index, delta = new { type = "input_json_delta", partial_json = input.GetRawText() } });
                await FrameAsync("content_block_stop", new { index });
            }
            else
            {
                var index = output.Count;
                var itemId = $"fc_{turn.Id}_{index}";
                var arguments = input.GetRawText();
                var completed = new { type = "function_call", id = itemId, call_id = id, name, arguments, status = "completed", provider_metadata = metadata };
                output.Add(completed);
                if (!stream) return;
                await FrameAsync("response.output_item.added", new { output_index = index,
                    item = new { type = "function_call", id = itemId, call_id = id, name, arguments = "", status = "in_progress" } });
                await FrameAsync("response.function_call_arguments.delta", new { item_id = itemId, output_index = index, delta = arguments });
                await FrameAsync("response.function_call_arguments.done", new { item_id = itemId, output_index = index, arguments, name });
                await FrameAsync("response.output_item.done", new { output_index = index, item = completed });
            }
        }

        public async Task ProviderToolAsync(ProviderTool tool, bool resultOnly = false)
        {
            var activity = new { type = ToolItem, id = protocol == Protocol.Responses ? $"ma_{turn.Id}_{output.Count}" : tool.Id,
                tool_use_id = tool.Id, call_id = tool.Id, name = tool.Name, input = tool.Input, output = tool.Output,
                provider_executed = true, provider_metadata = tool.Event is { } e ? new { anthropic = new { @event = e } } : null };
            if (protocol == Protocol.Chat)
            {
                providerTools.Add(activity);
                if (stream) await ChatAsync(new Dictionary<string, object> { [ProviderToolsKey] = new[] { activity } });
            }
            else if (protocol == Protocol.Messages)
            {
                if (!resultOnly)
                    await MessageBlockAsync(new { type = "server_tool_use", tool.Id, tool.Name, input = tool.Input, activity.provider_metadata });
                if (tool.Output is not null) await MessageBlockAsync(activity);
            }
            else
            {
                var index = output.Count;
                output.Add(activity);
                if (!stream) return;
                await FrameAsync("response.output_item.added", new { output_index = index, item = activity });
                await FrameAsync("response.output_item.done", new { output_index = index, item = activity });
            }
        }

        private async Task MessageBlockAsync(object block)
        {
            var index = output.Count;
            output.Add(block);
            if (stream)
            {
                await FrameAsync("content_block_start", new { index, content_block = block });
                await FrameAsync("content_block_stop", new { index });
            }
        }

        public async Task FinishAsync()
        {
            if (!stream)
            {
                object result = protocol switch { Protocol.Responses => Response(), Protocol.Messages => Message(), _ => ChatCompletion() };
                await Http.WriteAsJsonAsync(result, Web, Call.Ct);
            }
            else if (protocol == Protocol.Responses)
                await FrameAsync($"response.{ResponseStatus}", new { response = Response() });
            else if (protocol == Protocol.Messages)
            {
                if (turn.Failed) await FrameAsync("error", new { error = Error, metadata = turn.Metadata });
                else
                {
                    await FrameAsync("message_delta", new { delta = new { stop_reason = MessagesStop, stop_sequence = (string?)null }, usage = MessagesUsage() });
                    await FrameAsync("message_stop", new { metadata = turn.Metadata });
                }
            }
            else
            {
                if (turn.Failed) await GatewayCall.WriteFrameAsync(Http, JsonSerializer.Serialize(new { error = Error, metadata = turn.Metadata }, Web), null, Call.Ct);
                else await ChatAsync(new { }, ChatStop, turn.Metadata, ChatUsage);
                await GatewayCall.WriteFrameAsync(Http, "[DONE]", null, Call.Ct);
            }
            Call.ObserveUsage(protocol == Protocol.Messages ? MessagesUsage() : protocol == Protocol.Chat ? ChatUsage : ResponsesUsage, turn.Cost);
        }

        private object ChatCompletion()
        {
            var message = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = chatText.Length == 0 && chatTools.Count > 0 ? null : chatText.ToString() };
            if (chatTools.Count > 0) message["tool_calls"] = chatTools;
            if (providerTools.Count > 0) message[ProviderToolsKey] = providerTools;
            return new { id = ResponseId, @object = "chat.completion", created = Created, model = Call.Model,
                choices = new[] { new { index = 0, message, finish_reason = turn.Failed ? null : ChatStop } }, usage = ChatUsage,
                metadata = turn.Metadata, error = turn.Failed ? Error : null };
        }

        private Task ChatAsync(object delta, string? stop = null, object? metadata = null, object? usage = null)
        {
            var chunk = new Dictionary<string, object?>
            {
                ["id"] = ResponseId, ["object"] = "chat.completion.chunk", ["created"] = Created, ["model"] = Call.Model,
                ["choices"] = new[] { new { index = 0, delta, finish_reason = stop } }
            };
            if (metadata is not null) chunk["metadata"] = metadata;
            if (usage is not null) chunk["usage"] = usage;
            return GatewayCall.WriteFrameAsync(Http, JsonSerializer.Serialize(chunk, Web), null, Call.Ct);
        }

        private object Message(bool start = false) => new
        {
            id = ResponseId, type = "message", role = "assistant", model = Call.Model,
            content = start ? [] : output, stop_reason = start || turn.Failed ? null : MessagesStop, stop_sequence = (string?)null,
            usage = MessagesUsage(start), metadata = start ? null : turn.Metadata, error = !start && turn.Failed ? Error : null
        };

        private object Response(bool start = false) => new
        {
            id = ResponseId, @object = "response", created_at = Created, model = Call.Model, status = start ? "in_progress" : ResponseStatus,
            output = start ? [] : output, usage = start ? null : ResponsesUsage, metadata = start ? null : turn.Metadata,
            error = !start && turn.Failed ? Error : null, incomplete_details = !start && ResponseStatus == "incomplete"
                ? new { reason = turn.Stop == "refusal" ? "content_filter" : turn.Stop } : null
        };

        private Task FrameAsync(string type, object body)
        {
            var frame = new Dictionary<string, object?> { ["type"] = type };
            if (protocol == Protocol.Responses) frame["sequence_number"] = sequence++;
            foreach (var property in Json(body).EnumerateObject()) frame.Add(property.Name, property.Value);
            return GatewayCall.WriteFrameAsync(Http, JsonSerializer.Serialize(frame, Web), type, Call.Ct);
        }
    }
}
