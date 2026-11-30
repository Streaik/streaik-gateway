using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Streaik.Gateway;

internal static partial class OpenAIManagedAgents
{
    private static async Task WriteNativeAsync(Turn turn, IAsyncEnumerator<JsonElement> events, Protocol protocol, bool stream)
    {
        var writer = new AgentNativeWriter(turn, protocol, stream);
        await writer.StartAsync();
        var text = new AgentTextParts();
        var activities = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var evt in turn.ReadAsync(events))
        {
            if (Activity(turn, evt) is { } activity && activities.Add(activity.Id)) await writer.ActivityAsync(activity);
            foreach (var part in text.Read(evt)) await writer.TextAsync(part);
        }
        await writer.EndTextAsync();
        foreach (var action in turn.Actions)
            if (PendingCall(action) is { } tool) await writer.CallAsync(tool);
        await writer.FinishAsync();
    }

    private sealed class AgentNativeWriter(Turn turn, Protocol protocol, bool stream)
    {
        private static readonly object[] Empty = [];
        private readonly List<object?> output = [];
        private readonly List<object> activities = [];
        private readonly List<object> tools = [];
        private readonly Dictionary<string, TextBuffer> text = new(StringComparer.Ordinal);
        private readonly StringBuilder chatText = new(), chatReasoning = new();
        private int sequence;
        private HttpResponse Http => turn.Call.Context.Response;
        private string Model => turn.Call.Model;
        private string Id => (protocol switch { Protocol.Responses => "resp_", Protocol.Chat => "chatcmpl_", _ => "msg_" }) + turn.Id;
        private long Input => Number(turn.Usage, "input_tokens");
        private long Output => Number(turn.Usage, "output_tokens");
        private long Cached => Number(Get(turn.Usage, "input_tokens_details"), "cached_tokens");
        private long Reasoning => Number(Get(turn.Usage, "output_tokens_details"), "reasoning_tokens");
        private string ResponseStatus => turn.Status switch
        {
            "failed" when turn.ErrorCode != "max_output_tokens" => "failed",
            "incomplete" or "cancelled" or "failed" => "incomplete",
            "requires_action" when tools.Count == 0 => "incomplete", _ => "completed"
        };
        private string ChatStop => tools.Count != 0 ? "tool_calls" : ResponseStatus == "incomplete" ? "length" : "stop";
        private string MessageStop => tools.Count != 0 ? "tool_use" : turn.Status == "requires_action" ? "pause_turn"
            : ResponseStatus == "incomplete" && turn.ErrorCode == "max_output_tokens" ? "max_tokens" : "end_turn";
        private object? ResponseError => ResponseStatus == "failed" ? new { code = "openai_agent_error", message = ErrorMessage } : null;
        private object? IncompleteDetails => ResponseStatus == "incomplete"
            ? new { reason = turn.ErrorCode ?? (turn.Status == "requires_action" ? "requires_action" : turn.Status) } : null;
        private object? ResponsesUsage => Present(turn.Usage) ? turn.Usage : null;
        private object? ChatUsage => Present(turn.Usage) ? new { prompt_tokens = Input, completion_tokens = Output, total_tokens = Input + Output,
            prompt_tokens_details = new { cached_tokens = Cached }, completion_tokens_details = new { reasoning_tokens = Reasoning } } : null;
        private object MessageUsage => new { input_tokens = Math.Max(0, Input - Cached), output_tokens = Output, cache_read_input_tokens = Cached, cache_creation_input_tokens = 0 };

        public async Task StartAsync()
        {
            if (!stream) return;
            Http.ContentType = "text/event-stream";
            Http.Headers.CacheControl = "no-cache";
            if (protocol == Protocol.Responses)
            {
                await FrameAsync("response.created", new { response = Response(start: true) });
                await FrameAsync("response.in_progress", new { response = Response(start: true) });
            }
            else if (protocol == Protocol.Chat) await ChunkAsync(new { role = "assistant" });
            else await FrameAsync("message_start", new { message = Message(start: true) });
        }

        public async Task TextAsync(TextUpdate update)
        {
            if (!text.TryGetValue(update.Id, out var buffer))
            {
                text[update.Id] = buffer = new(update.Id, update.Reasoning, output.Count);
                if (protocol != Protocol.Chat)
                {
                    output.Add(null);
                    if (protocol == Protocol.Responses)
                    {
                        await FrameAsync("response.output_item.added", new { output_index = buffer.Index, item = ResponseTextItem(buffer, start: true) });
                        await ResponsePartAsync(buffer, "added", "", null);
                    }
                    else await FrameAsync("content_block_start", new { index = buffer.Index, content_block = MessageTextBlock(buffer, start: true) });
                }
            }
            if (update.Delta is { Length: > 0 } delta)
            {
                buffer.Text.Append(delta);
                if (protocol == Protocol.Chat)
                {
                    (buffer.Reasoning ? chatReasoning : chatText).Append(delta);
                    await ChunkAsync(buffer.Reasoning ? new { reasoning_content = delta } : new { content = delta });
                }
                else if (protocol == Protocol.Responses)
                    await ResponseTextAsync(buffer, "delta", delta);
                else await FrameAsync("content_block_delta", new { index = buffer.Index, delta = buffer.Reasoning
                    ? (object)new { type = "thinking_delta", thinking = delta } : new { type = "text_delta", text = delta } });
            }
            if (update.End) await CompleteTextAsync(buffer, update.Event, incomplete: false);
        }

        public async Task EndTextAsync()
        {
            foreach (var buffer in text.Values.Where(t => !t.Done)) await CompleteTextAsync(buffer, null, incomplete: true);
        }

        private async Task CompleteTextAsync(TextBuffer buffer, JsonElement? evt, bool incomplete)
        {
            buffer.Done = true;
            if (protocol == Protocol.Chat) return;
            if (protocol == Protocol.Messages)
            {
                output[buffer.Index] = MessageTextBlock(buffer, start: false, evt);
                await FrameAsync("content_block_stop", new { index = buffer.Index });
                return;
            }
            var value = buffer.Text.ToString();
            var complete = ResponseTextItem(buffer, start: false, evt, incomplete);
            output[buffer.Index] = complete;
            await ResponseTextAsync(buffer, "done", value);
            await ResponsePartAsync(buffer, "done", value, evt);
            await FrameAsync("response.output_item.done", new { output_index = buffer.Index, item = complete });
        }

        private static object ResponseTextItem(TextBuffer buffer, bool start, JsonElement? evt = null, bool incomplete = false)
        {
            var status = start ? "in_progress" : incomplete ? "incomplete" : "completed";
            if (buffer.Reasoning) return new { type = "reasoning", id = buffer.Id, status,
                summary = start ? Empty : [Part(buffer, buffer.Text.ToString(), evt)] };
            return new { type = "message", id = buffer.Id, status, role = "assistant", content = start ? Empty : [Part(buffer, buffer.Text.ToString(), evt)] };
        }

        private static object Part(TextBuffer buffer, string value, JsonElement? evt) => buffer.Reasoning
            ? new { type = "summary_text", text = value, provider_metadata = EventMetadata(evt) }
            : new { type = "output_text", text = value, annotations = Empty, logprobs = Empty, provider_metadata = EventMetadata(evt) };

        private static object MessageTextBlock(TextBuffer buffer, bool start, JsonElement? evt = null) => buffer.Reasoning
            ? new { type = "thinking", thinking = start ? "" : buffer.Text.ToString(), signature = "", provider_metadata = EventMetadata(evt) }
            : new { type = "text", text = start ? "" : buffer.Text.ToString(), provider_metadata = EventMetadata(evt) };

        private Task ResponsePartAsync(TextBuffer b, string suffix, string value, JsonElement? evt) => b.Reasoning
            ? FrameAsync($"response.reasoning_summary_part.{suffix}", new { item_id = b.Id, output_index = b.Index, summary_index = 0, part = Part(b, value, evt) })
            : FrameAsync($"response.content_part.{suffix}", new { item_id = b.Id, output_index = b.Index, content_index = 0, part = Part(b, value, evt) });

        private Task ResponseTextAsync(TextBuffer b, string suffix, string value)
        {
            var payload = new Dictionary<string, object> { ["item_id"] = b.Id, ["output_index"] = b.Index,
                [b.Reasoning ? "summary_index" : "content_index"] = 0, [suffix == "delta" ? "delta" : "text"] = value };
            if (!b.Reasoning) payload["logprobs"] = Empty;
            return FrameAsync($"response.{(b.Reasoning ? "reasoning_summary_text" : "output_text")}.{suffix}", payload);
        }

        public async Task ActivityAsync(AgentActivity activity)
        {
            var item = new { id = activity.Id, type = ActivityType, call_id = activity.Id, name = activity.Name,
                input = activity.Input, output = activity.Output, provider_executed = true };
            if (protocol == Protocol.Chat)
            {
                activities.Add(item);
                await ChunkAsync(new Dictionary<string, object> { [ActivitiesKey] = new[] { item } });
            }
            else
            {
                var index = output.Count;
                output.Add(item);
                if (protocol == Protocol.Responses)
                {
                    await FrameAsync("response.output_item.added", new { output_index = index, item });
                    await FrameAsync("response.output_item.done", new { output_index = index, item });
                }
                else
                {
                    await FrameAsync("content_block_start", new { index, content_block = item });
                    await FrameAsync("content_block_stop", new { index });
                }
            }
        }

        public async Task CallAsync(AgentCall tool)
        {
            var arguments = Text(tool.Input) ?? tool.Input.GetRawText();
            var provider_metadata = new { openai = new { required_action = tool.Action } };
            var function = new { name = tool.Name, arguments };
            var index = tools.Count;
            tools.Add(new { id = tool.Id, type = "function", function, provider_metadata });
            if (protocol == Protocol.Chat)
                await ChunkAsync(new { tool_calls = new[] { new { index, id = tool.Id, type = "function", function, provider_metadata } } });
            else if (protocol == Protocol.Messages)
            {
                index = output.Count;
                var block = new { type = "tool_use", id = tool.Id, name = tool.Name, input = tool.Input, provider_metadata };
                output.Add(block);
                await FrameAsync("content_block_start", new { index, content_block = new { block.type, block.id, block.name, input = new { }, provider_metadata } });
                await FrameAsync("content_block_delta", new { index, delta = new { type = "input_json_delta", partial_json = arguments } });
                await FrameAsync("content_block_stop", new { index });
            }
            else
            {
                var output_index = output.Count;
                var id = $"fc_{turn.Id}_{output_index}";
                var item = new { type = "function_call", id, call_id = tool.Id, name = tool.Name, arguments, status = "completed", provider_metadata };
                output.Add(item);
                await FrameAsync("response.output_item.added", new { output_index, item = new { item.type, id, item.call_id, item.name, arguments = "", status = "in_progress", provider_metadata } });
                await FrameAsync("response.function_call_arguments.delta", new { output_index, item_id = id, delta = arguments });
                await FrameAsync("response.function_call_arguments.done", new { output_index, item_id = id, name = tool.Name, arguments });
                await FrameAsync("response.output_item.done", new { output_index, item });
            }
        }

        public async Task FinishAsync()
        {
            if (protocol == Protocol.Responses)
            {
                var response = Response(start: false);
                if (stream) await FrameAsync("response." + ResponseStatus, new { response });
                else await Http.WriteAsJsonAsync(response, turn.Call.Ct);
            }
            else if (ResponseStatus == "failed")
            {
                var error = new { type = "api_error", message = ErrorMessage };
                if (!stream) await GatewayCall.ErrorAsync(turn.Call.Context, protocol, 502, ErrorMessage);
                else if (protocol == Protocol.Messages) await FrameAsync("error", new { error, provider_metadata = Metadata(turn) });
                else
                {
                    await DataAsync(new { error, provider_metadata = Metadata(turn) });
                    await Http.WriteAsync("data: [DONE]\n\n", turn.Call.Ct);
                }
            }
            else if (protocol == Protocol.Messages)
            {
                if (stream)
                {
                    await FrameAsync("message_delta", new { delta = new { stop_reason = MessageStop, stop_sequence = (string?)null }, usage = MessageUsage, provider_metadata = Metadata(turn) });
                    await FrameAsync("message_stop", new { });
                }
                else await Http.WriteAsJsonAsync(Message(start: false), turn.Call.Ct);
            }
            else if (stream)
            {
                await ChunkAsync(new { }, ChatStop, ChatUsage, Metadata(turn));
                await Http.WriteAsync("data: [DONE]\n\n", turn.Call.Ct);
            }
            else
            {
                var message = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = chatText.Length == 0 ? null : chatText.ToString() };
                if (chatReasoning.Length > 0) message["reasoning_content"] = chatReasoning.ToString();
                if (tools.Count > 0) message["tool_calls"] = tools;
                if (activities.Count > 0) message[ActivitiesKey] = activities;
                await Http.WriteAsJsonAsync(new { id = Id, model = Model, @object = "chat.completion", created = turn.Created,
                    choices = new[] { new { index = 0, message, finish_reason = ChatStop } }, usage = ChatUsage, provider_metadata = Metadata(turn) }, turn.Call.Ct);
            }
        }

        private object Response(bool start) => new { id = Id, @object = "response", created_at = turn.Created, model = Model,
            status = start ? "in_progress" : ResponseStatus, output = start ? Empty : output.ToArray(), error = start ? null : ResponseError,
            incomplete_details = start ? null : IncompleteDetails, usage = start ? null : ResponsesUsage, provider_metadata = start ? null : Metadata(turn) };

        private object Message(bool start) => new { id = Id, type = "message", role = "assistant", model = Model,
            content = start ? Empty : output.ToArray(), stop_reason = start ? null : MessageStop, stop_sequence = (string?)null,
            usage = MessageUsage, provider_metadata = start ? null : Metadata(turn) };

        private Task ChunkAsync(object delta, string? finish_reason = null, object? usage = null, object? provider_metadata = null) => stream
            ? DataAsync(new { id = Id, model = Model, @object = "chat.completion.chunk", created = turn.Created,
                choices = new[] { new { index = 0, delta, finish_reason } }, usage, provider_metadata }) : Task.CompletedTask;

        private Task FrameAsync(string type, object payload)
        {
            if (!stream) return Task.CompletedTask;
            var frame = Json(payload).EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
            frame["type"] = type;
            if (protocol == Protocol.Responses) frame["sequence_number"] = sequence++;
            return DataAsync(frame, type);
        }

        private async Task DataAsync(object payload, string? name = null)
        {
            var header = name is null ? "" : $"event: {name}\n";
            await Http.WriteAsync($"{header}data: {JsonSerializer.Serialize(payload, JsonSerializerOptions.Web)}\n\n", turn.Call.Ct);
            await Http.Body.FlushAsync(turn.Call.Ct);
        }

        private static object? EventMetadata(JsonElement? evt) => evt is { } value ? new { openai = new { @event = value } } : null;
        private sealed class TextBuffer(string id, bool reasoning, int index)
        {
            public string Id { get; } = id;
            public bool Reasoning { get; } = reasoning;
            public int Index { get; } = index;
            public StringBuilder Text { get; } = new();
            public bool Done { get; set; }
        }
    }
}
