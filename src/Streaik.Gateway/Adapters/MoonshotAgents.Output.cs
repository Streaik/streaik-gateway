using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Providers;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class MoonshotAgents
{
    private static async IAsyncEnumerable<UIMessagePart> VercelTurnAsync(GatewayCall call, JsonElement request,
        Func<UIMessagePart, Task> write, [EnumeratorCancellation] CancellationToken ct)
    {
        var progress = new RetryProgress(write);
        Prepared prepared;
        try { prepared = await PrepareAsync(call, Protocol.Vercel, request, ct, progress.ReportAsync); }
        catch when (progress.Started && !call.Ct.IsCancellationRequested)
        {
            await write(progress.Finish(failed: true));
            throw;
        }
        await using var turn = new Turn(prepared, call, true, ct, progress.ReportAsync);
        try
        {
            await turn.OpenAsync();
            await turn.SubmitAsync();
        }
        catch when (progress.Started && !call.Ct.IsCancellationRequested)
        {
            await write(progress.Finish(failed: true));
            throw;
        }
        await foreach (var part in VercelParts(turn, progress)) yield return part;
    }

    private sealed class RetryProgress(Func<UIMessagePart, Task> write)
    {
        private readonly string id = $"kimi_retry_{Guid.NewGuid():N}";
        private int attempts;
        public bool Started => attempts > 0;

        public async Task ReportAsync(MoonshotProvider.AgentRetry retry)
        {
            if (attempts++ == 0)
                await write(new ToolCallPart { ToolCallId = id, ToolName = "kimi_rate_limit_retry", Title = "Retry Kimi request",
                    Input = new { }, ProviderExecuted = true, Dynamic = true,
                    ToolMetadata = new() { [HostedToolActivity.UiMetadataKey] = Json(true) } });
            await write(new ToolOutputAvailablePart { ToolCallId = id, ProviderExecuted = true, Dynamic = true, Preliminary = true,
                Output = Result($"Kimi is rate-limited; retrying in {Math.Ceiling(retry.Delay.TotalSeconds)}s.", new
                    { status = "retrying", operation = retry.Operation, attempt = retry.Attempt, retryAfterSeconds = retry.Delay.TotalSeconds }) });
        }

        public ToolOutputAvailablePart Finish(bool failed) => new() { ToolCallId = id, ProviderExecuted = true, Dynamic = true,
            Output = Result(failed ? "The Kimi request did not complete." : "Kimi retry wait ended.",
                new { status = failed ? "failed" : "finished", attempts }, failed) };

        private static object Result(string text, object structuredContent, bool isError = false)
            => new { content = new[] { new { type = "text", text } }, structuredContent, isError };
    }

    private static async IAsyncEnumerable<UIMessagePart> VercelParts(Turn turn, RetryProgress progress)
    {
        yield return new StartStepUIPart();
        yield return new MessageMetadataUIPart { MessageMetadata = new() { ["model"] = Json(turn.Call.Model) } };
        yield return VercelTool(turn.Session);
        yield return VercelResult(turn.Session);
        var open = new Dictionary<string, string>();
        var tools = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        await foreach (var part in turn.ReadAsync())
        {
            if (part.Tool is { } tool)
            {
                if (tools.Add(tool.Id)) yield return VercelTool(tool);
                if (tool.Output is not null) yield return VercelResult(tool);
                if (tool.Action is { } proof)
                {
                    if (!tool.Client) yield return new ToolApprovalRequestPart { ToolCallId = tool.Id, ApprovalId = ActionPrefix + proof };
                    yield return new DataUIPart { Type = "data-kimi-action", Data = Json(new { tool_call_id = tool.Id, action_reference = proof,
                        kind = tool.Client ? "custom_tool_result" : "tool_confirmation" }) };
                }
                continue;
            }
            if (part.Kind is not { } kind) continue;
            var reasoning = kind == "thinking";
            if (!open.TryGetValue(kind, out var id))
            {
                if (string.IsNullOrEmpty(part.Text)) continue;
                open[kind] = id = $"{turn.Id}_{index++}";
                yield return reasoning ? new ReasoningStartUIPart { Id = id } : new TextStartUIMessageStreamPart { Id = id };
            }
            if (!string.IsNullOrEmpty(part.Text)) yield return reasoning ? new ReasoningDeltaUIPart { Id = id, Delta = part.Text }
                : new TextDeltaUIMessageStreamPart { Id = id, Delta = part.Text };
            if (part.End)
            {
                open.Remove(kind);
                yield return reasoning ? new ReasoningEndUIPart { Id = id } : new TextEndUIMessageStreamPart { Id = id };
            }
        }
        foreach (var (kind, id) in open) yield return kind == "thinking" ? new ReasoningEndUIPart { Id = id } : new TextEndUIMessageStreamPart { Id = id };
        var metadata = new Dictionary<string, object> { ["model"] = turn.Call.Model, ["providerMetadata"] = turn.Metadata };
        if (turn.TurnUsage is { } usage) metadata["usage"] = Json(new { promptTokens = usage.Input, completionTokens = usage.Output, totalTokens = usage.Total });
        if (progress.Started) yield return progress.Finish(turn.Failure is not null);
        if (turn.Failure is { } error) yield return new ErrorUIPart { ErrorText = error };
        yield return new FinishUIPart { FinishReason = turn.Failure is not null ? "error" : turn.Stop == "requires_action" ? "tool-calls" : "stop",
            MessageMetadata = FinishMessageMetadata.FromDictionary(metadata) };
    }

    private static ToolCallPart VercelTool(Tool tool) => new()
    {
        ToolCallId = tool.Id, ToolName = tool.Name, Input = tool.Input, Dynamic = true, ProviderExecuted = !tool.Client,
        ToolMetadata = tool.Id.StartsWith("kimi_download_", StringComparison.Ordinal) ? new() { [HostedToolActivity.UiMetadataKey] = Json(true) } : null,
        ProviderMetadata = tool.Event.ValueKind == JsonValueKind.Object || tool.Action is not null
            ? new() { ["moonshot"] = new() { ["event"] = tool.Event, ["action_reference"] = tool.Action ?? "" } } : null
    };

    private static ToolOutputAvailablePart VercelResult(Tool tool) => new()
    {
        ToolCallId = tool.Id, Output = tool.Output!.Value, ProviderExecuted = true, Dynamic = true,
        ProviderMetadata = tool.Event.ValueKind == JsonValueKind.Object ? new() { ["moonshot"] = new() { ["event"] = tool.Event } } : null
    };

    private static async Task WriteNativeAsync(Turn turn, Protocol protocol, bool stream, bool includeUsage)
    {
        var writer = new NativeWriter(turn, protocol, stream, includeUsage);
        await writer.StartAsync();
        await writer.ToolAsync(turn.Session);
        await foreach (var part in turn.ReadAsync())
        {
            if (part.Tool is { } tool) await writer.ToolAsync(tool);
            else await writer.TextAsync(part);
        }
        await writer.FinishAsync();
    }

    private sealed class NativeWriter(Turn turn, Protocol protocol, bool stream, bool includeUsage)
    {
        private readonly List<object> output = [];
        private readonly List<object> providerTools = [];
        private readonly List<object> clientTools = [];
        private readonly HashSet<string> presented = new(StringComparer.Ordinal);
        private readonly StringBuilder text = new(), reasoning = new();
        private readonly Dictionary<string, NativeBlock> blocks = new(StringComparer.Ordinal);
        private int index, sequence;
        private HttpResponse Http => turn.Call.Context.Response;
        private string Id => (protocol switch { Protocol.Chat => "chatcmpl_", Protocol.Messages => "msg_", _ => "resp_" }) + turn.Id;
        private string? Status => turn.Failure is not null ? "failed" : turn.Stop == "requires_action" && clientTools.Count == 0 ? "incomplete" : "completed";
        private string Stop => protocol == Protocol.Chat ? clientTools.Count > 0 ? "tool_calls" : "stop"
            : clientTools.Count > 0 ? "tool_use" : turn.Stop == "requires_action" ? "pause_turn" : "end_turn";
        private object Error => new { type = "api_error", code = "kimi_agent_error", message = turn.Failure };
        private sealed record NativeBlock(int Index, string Id, StringBuilder Text);

        public async Task StartAsync()
        {
            if (!stream) return;
            Http.ContentType = "text/event-stream";
            Http.Headers.CacheControl = "no-cache";
            if (protocol == Protocol.Chat) await ChatAsync(new { role = "assistant" });
            else if (protocol == Protocol.Messages) await FrameAsync("message_start", new { message = Envelope(start: true) });
            else await FrameAsync("response.created", new { response = Envelope(start: true) });
        }

        public async Task TextAsync(Part part)
        {
            if (part.Kind is not { } kind) return;
            var thought = kind == "thinking";
            if (protocol == Protocol.Chat)
            {
                if (string.IsNullOrEmpty(part.Text)) return;
                (thought ? reasoning : text).Append(part.Text);
                if (stream) await ChatAsync(new Dictionary<string, string> { [thought ? "reasoning_content" : "content"] = part.Text });
                return;
            }
            if (!blocks.TryGetValue(kind, out var block))
            {
                if (string.IsNullOrEmpty(part.Text)) return;
                var n = index++;
                blocks[kind] = block = new(n, $"{(thought ? "rs" : "msg")}_{turn.Id}_{n}", new());
                output.Add(TextItem(block, thought, ""));
                if (stream && protocol == Protocol.Messages)
                    await FrameAsync("content_block_start", new { index = n, content_block = output[n] });
                else if (stream)
                {
                    object item = thought ? new { id = block.Id, type = "reasoning", summary = Array.Empty<object>() }
                        : new { id = block.Id, type = "message", role = "assistant", status = "in_progress", content = Array.Empty<object>() };
                    await FrameAsync("response.output_item.added", new { output_index = n, item });
                    if (thought) await FrameAsync("response.reasoning_summary_part.added", new { item_id = block.Id, output_index = n,
                        summary_index = 0, part = new { type = "summary_text", text = "" } });
                    else await FrameAsync("response.content_part.added", new { item_id = block.Id, output_index = n, content_index = 0, part = OutputText("") });
                }
            }
            if (!string.IsNullOrEmpty(part.Text))
            {
                block.Text.Append(part.Text);
                if (stream && protocol == Protocol.Messages)
                {
                    object delta = thought ? new { type = "thinking_delta", thinking = part.Text } : new { type = "text_delta", text = part.Text };
                    await FrameAsync("content_block_delta", new { index = block.Index, delta });
                }
                else if (stream && thought) await FrameAsync("response.reasoning_summary_text.delta", new { item_id = block.Id, output_index = block.Index, summary_index = 0, delta = part.Text });
                else if (stream) await FrameAsync("response.output_text.delta", new { item_id = block.Id, output_index = block.Index, content_index = 0, delta = part.Text });
            }
            if (part.End) await CloseBlockAsync(kind, block);
        }

        private async Task CloseBlockAsync(string kind, NativeBlock block)
        {
            blocks.Remove(kind);
            var value = block.Text.ToString();
            var thought = kind == "thinking";
            var item = output[block.Index] = TextItem(block, thought, value);
            if (!stream) return;
            if (protocol == Protocol.Messages) await FrameAsync("content_block_stop", new { index = block.Index });
            else
            {
                if (thought)
                {
                    await FrameAsync("response.reasoning_summary_text.done", new { item_id = block.Id, output_index = block.Index, summary_index = 0, text = value });
                    await FrameAsync("response.reasoning_summary_part.done", new { item_id = block.Id, output_index = block.Index, summary_index = 0, part = new { type = "summary_text", text = value } });
                }
                else
                {
                    await FrameAsync("response.output_text.done", new { item_id = block.Id, output_index = block.Index, content_index = 0, text = value });
                    await FrameAsync("response.content_part.done", new { item_id = block.Id, output_index = block.Index, content_index = 0, part = OutputText(value) });
                }
                await FrameAsync("response.output_item.done", new { output_index = block.Index, item });
            }
        }

        private static object OutputText(string value) => new { type = "output_text", text = value, annotations = Array.Empty<object>() };

        private object TextItem(NativeBlock block, bool thought, string value) => (protocol, thought) switch
        {
            (Protocol.Messages, true) => new { type = "thinking", thinking = value },
            (Protocol.Messages, false) => new { type = "text", text = value },
            (_, true) => new { type = "reasoning", id = block.Id, summary = new[] { new { type = "summary_text", text = value } } },
            _ => new { type = "message", id = block.Id, role = "assistant", status = "completed", content = new[] { OutputText(value) } }
        };

        public async Task ToolAsync(Tool tool)
        {
            var raw = tool.Event.ValueKind == JsonValueKind.Object ? (JsonElement?)tool.Event : null;
            var meta = new { moonshot = new { @event = raw, action_reference = tool.Action } };
            if (tool.Client)
            {
                var args = tool.Input.GetRawText();
                var n = clientTools.Count;
                if (protocol == Protocol.Chat)
                {
                    var function = new { name = tool.Name, arguments = args };
                    clientTools.Add(new { type = "function", id = tool.Id, function, provider_metadata = meta });
                    if (stream) await ChatAsync(new { tool_calls = new[] { new { index = n, type = "function", id = tool.Id, function, provider_metadata = meta } } });
                }
                else
                {
                    clientTools.Add(tool.Id);
                    if (protocol == Protocol.Messages) await ItemAsync(new { type = "tool_use", id = tool.Id, name = tool.Name, input = tool.Input, provider_metadata = meta });
                    else await ItemAsync(new { type = "function_call", id = $"fc_{turn.Id}_{n}", call_id = tool.Id, name = tool.Name, arguments = args,
                        status = "completed", provider_metadata = meta });
                }
                return;
            }
            var item = new { type = ToolItem, id = protocol == Protocol.Responses ? $"kt_{turn.Id}_{index}" : tool.Id,
                tool_use_id = tool.Id, name = tool.Name, input = tool.Input, output = tool.Output,
                provider_executed = true, provider_metadata = meta };
            if (protocol == Protocol.Chat)
            {
                providerTools.Add(item);
                if (stream) await ChatAsync(new Dictionary<string, object> { [ChatTools] = new[] { item } });
            }
            else
            {
                if (protocol == Protocol.Messages && presented.Add(tool.Id))
                    await ItemAsync(new { type = "server_tool_use", id = tool.Id, name = tool.Name, input = tool.Input, provider_metadata = meta });
                if (protocol == Protocol.Responses || tool.Output is not null || tool.Action is not null) await ItemAsync(item);
            }
        }

        private async Task ItemAsync(object item)
        {
            var n = index++;
            output.Add(item);
            if (!stream) return;
            if (protocol == Protocol.Messages)
            {
                await FrameAsync("content_block_start", new { index = n, content_block = item });
                await FrameAsync("content_block_stop", new { index = n });
            }
            else
            {
                await FrameAsync("response.output_item.added", new { output_index = n, item });
                await FrameAsync("response.output_item.done", new { output_index = n, item });
            }
        }

        private object? UsageObject() => turn.TurnUsage is not { } u ? null : protocol switch
        {
            Protocol.Chat => new { prompt_tokens = u.Input, completion_tokens = u.Output, total_tokens = u.Total,
                prompt_tokens_details = new { cached_tokens = u.Cached }, completion_tokens_details = new { reasoning_tokens = u.Reasoning } },
            Protocol.Messages => new { input_tokens = u.Input - u.Cached, output_tokens = u.Output, cache_read_input_tokens = u.Cached },
            _ => new { input_tokens = u.Input, output_tokens = u.Output, total_tokens = u.Total,
                input_tokens_details = new { cached_tokens = u.Cached }, output_tokens_details = new { reasoning_tokens = u.Reasoning } }
        };

        public async Task FinishAsync()
        {
            foreach (var (kind, block) in blocks.ToArray()) await CloseBlockAsync(kind, block);
            if (!stream)
            {
                if (protocol != Protocol.Responses && turn.Failure is not null) Http.StatusCode = 502;
                await Http.WriteAsJsonAsync(Envelope(), Web, turn.Call.Ct);
            }
            else if (protocol == Protocol.Responses) await FrameAsync($"response.{Status}", new { response = Envelope() });
            else if (protocol == Protocol.Messages)
            {
                if (turn.Failure is not null) await FrameAsync("error", new { error = Error, metadata = turn.Metadata });
                else
                {
                    await FrameAsync("message_delta", new { delta = new { stop_reason = Stop, stop_sequence = (string?)null }, usage = UsageObject() });
                    await FrameAsync("message_stop", new { metadata = turn.Metadata });
                }
            }
            else
            {
                if (turn.Failure is not null) await GatewayCall.WriteFrameAsync(Http, Json(new { error = Error, metadata = turn.Metadata }).GetRawText(), null, turn.Call.Ct);
                else
                {
                    await ChatAsync(new { }, Stop, turn.Metadata);
                    if (includeUsage && UsageObject() is { } usage) await ChatAsync(null, usage: usage);
                }
                await GatewayCall.WriteFrameAsync(Http, "[DONE]", null, turn.Call.Ct);
            }
            turn.Call.ObserveUsage(UsageObject());
        }

        private object Envelope(bool start = false)
        {
            var usage = start ? null : UsageObject();
            var metadata = start ? null : turn.Metadata;
            var error = !start && turn.Failure is not null ? Error : null;
            var model = turn.Call.Model;
            if (protocol != Protocol.Responses && error is not null) return new { type = "error", error, metadata };
            if (protocol == Protocol.Messages) return new { id = Id, type = "message", role = "assistant", model,
                content = start ? [] : output, stop_reason = start ? null : Stop, stop_sequence = (string?)null, usage, metadata };
            if (protocol == Protocol.Responses) return new { id = Id, @object = "response", created_at = turn.Created, model,
                status = start ? "in_progress" : Status, output = start ? [] : output, usage, metadata, error,
                incomplete_details = !start && Status == "incomplete" ? new { reason = "requires_action" } : null };
            var message = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = text.ToString(), [ChatTools] = providerTools };
            if (reasoning.Length > 0) message["reasoning_content"] = reasoning.ToString();
            if (clientTools.Count > 0) message["tool_calls"] = clientTools;
            return new { id = Id, @object = "chat.completion", created = turn.Created, model,
                choices = new[] { new { index = 0, message, finish_reason = Stop } }, usage, metadata };
        }

        private Task ChatAsync(object? delta, string? reason = null, object? metadata = null, object? usage = null)
            => GatewayCall.WriteFrameAsync(Http, Json(new { id = Id, @object = "chat.completion.chunk", created = turn.Created, model = turn.Call.Model,
                choices = delta is null ? [] : new[] { new { index = 0, delta, finish_reason = reason } }, metadata, usage }).GetRawText(), null, turn.Call.Ct);

        private Task FrameAsync(string type, object body)
        {
            var entry = new Dictionary<string, object?> { ["type"] = type };
            if (protocol == Protocol.Responses) entry["sequence_number"] = sequence++;
            foreach (var prop in Json(body).EnumerateObject()) entry[prop.Name] = prop.Value;
            return GatewayCall.WriteFrameAsync(Http, Json(entry).GetRawText(), type, turn.Call.Ct);
        }
    }
}
