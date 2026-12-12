using System.Text;
using System.Text.Json;
using System.Net;
using Streaik.Providers;

namespace Streaik.Gateway;

internal static partial class MoonshotAgents
{
    private sealed record TokenUsage(long Input, long Cached, long Output, long Reasoning, long Total)
    {
        public TokenUsage? Since(TokenUsage? before) => before is null || Input < before.Input || Cached < before.Cached || Output < before.Output
            || Reasoning < before.Reasoning || Total < before.Total ? null
            : new(Input - before.Input, Cached - before.Cached, Output - before.Output, Reasoning - before.Reasoning, Total - before.Total);
    }

    private static TokenUsage? Usage(JsonElement value)
    {
        var fields = new[] { "input_tokens", "cached_input_tokens", "output_tokens", "reasoning_output_tokens", "total_tokens" };
        var counts = new long[fields.Length];
        for (var i = 0; i < fields.Length; i++)
            if (Get(value, fields[i]) is not { ValueKind: JsonValueKind.Number } n || !n.TryGetInt64(out counts[i]) || counts[i] < 0) return null;
        return counts[1] <= counts[0] && counts[3] <= counts[2] ? new(counts[0], counts[1], counts[2], counts[3], counts[4]) : null;
    }

    private sealed record Part(string? Kind = null, string? Text = null, bool End = false, Tool? Tool = null);

    private sealed class Turn(Prepared turn, GatewayCall call, bool stream, CancellationToken ct,
        Func<MoonshotProvider.AgentRetry, Task>? retry = null) : IAsyncDisposable
    {
        private IAsyncEnumerator<MoonshotProvider.AgentFrame>? frames;
        private string? cursor, inputId;
        private readonly Dictionary<string, StringBuilder> previews = new(StringComparer.Ordinal);
        private JsonElement usage;
        private TokenUsage? baseline = turn.Baseline;
        private string? diagnostic;
        private JsonElement executionError;
        private readonly Dictionary<string, Tool> pending = new(StringComparer.Ordinal);
        private readonly Dictionary<(string?, string), Tool> remote = new();
        private readonly HashSet<string> replied = new(StringComparer.Ordinal);
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        private readonly Downloads downloads = new(turn, ct, retry);
        private bool started, priorTurn = turn.PriorRunning;

        public GatewayCall Call => call;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public long Created { get; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        public string? Stop { get; private set; }
        public string? Failure { get; private set; }
        public TokenUsage? TurnUsage => Usage(usage)?.Since(baseline);
        public Tool Session => new("kimi_session_" + Id, SessionTool, Json(new { agent_id = turn.Session.Agent, environment_id = turn.Session.Environment }),
            default, Json(new { session_id = turn.Session.Id, agent_id = turn.Session.Agent, environment_id = turn.Session.Environment, session_reference = turn.Token }));
        public Dictionary<string, JsonElement> Metadata => new()
        {
            [MoonshotProvider.Id] = Json(new { session_reference = turn.Token, environment_id = turn.Session.Environment,
                stop_reason = Stop, session_usage = usage.ValueKind == JsonValueKind.Object ? (JsonElement?)usage : null,
                execution_error_type = Str(executionError, "error_type") })
        };

        public async Task OpenAsync()
        {
            for (var attempt = 1; ; attempt++)
            {
                frames = turn.Provider.StreamEventsAsync(turn.Session.Id, "now", stream, ct, retry).GetAsyncEnumerator(ct);
                if (!await frames.MoveNextAsync()) throw new JsonException("Kimi closed its stream before the control frame.");
                var first = frames.Current;
                if (first.Name == "error")
                {
                    var error = Get(first.Event, "error");
                    if (!MoonshotProvider.IsTemporaryRateLimit(error) || attempt > 2) throw new ContractException(ErrorText(error), 502);
                    await DisposeAsync();
                    await WaitForStreamAsync(attempt);
                    continue;
                }
                var tail = Str(first.Event, "cursor");
                if (first.Name != "control" || Str(first.Event, "reason") != "tail" || string.IsNullOrEmpty(tail)
                    || first.Cursor is not null && first.Cursor != tail)
                    throw new JsonException("Missing Kimi stream tail cursor.");
                cursor = tail;
                return;
            }
        }

        public async Task SubmitAsync()
        {
            var body = turn.Actions.Count == 0 ? Json(new { type = "next_turn", events = new[] { turn.Message } })
                : Json(new { events = turn.Actions.Select(reply => new { type = reply.Kind, data = reply.Data }) });
            var accepted = await turn.Provider.SendEventsAsync(turn.Session.Id, body, ct, retry);
            if (turn.Actions.Count == 0)
                inputId = Str(accepted, "event_id") is { Length: > 0 } id ? id : throw new ContractException(
                    "Kimi accepted input but did not return a queue event ID. Check the session before retrying.", 502);
        }

        public async IAsyncEnumerable<Part> ReadAsync()
        {
            var reconnects = 0;
            while (true)
            {
                var received = await ReceiveAsync();
                if (Failure is not null) yield break;
                var frame = received ? frames!.Current : null;
                var streamError = frame is { Name: "error" } ? Get(frame.Event, "error") : default;
                var limited = MoonshotProvider.IsTemporaryRateLimit(streamError);
                if (frame is null || limited)
                {
                    if (++reconnects > 2)
                    {
                        Failure = limited ? "Kimi kept rate-limiting the event stream. Check the session before retrying."
                            : "The Kimi event stream closed before the turn settled. Check the session before retrying.";
                        yield break;
                    }
                    await DisposeAsync();
                    if (limited) await WaitForStreamAsync(reconnects);
                    frames = turn.Provider.StreamEventsAsync(turn.Session.Id, cursor!, stream, ct, retry).GetAsyncEnumerator(ct);
                    continue;
                }
                var item = frame.Event;
                if (frame.Name == "control") continue;
                if (frame.Name == "error") { Failure = ErrorText(streamError); yield break; }
                if (string.IsNullOrEmpty(frame.Cursor) || Str(item, "id") is not { Length: > 0 } id || Str(item, "type") is not { } type
                    || frame.Name is { Length: > 0 } && frame.Name != type)
                    throw new JsonException("Invalid Kimi session event.");
                cursor = frame.Cursor;
                if (!seen.Add(id)) continue;
                if (seen.Count > 100_000) throw new JsonException("Kimi session turn exceeded the event limit.");
                var data = Get(item, "data");
                var thread = Str(item, "session_thread_id");
                if (type == "session.status" && Str(data, "status") == "terminated")
                { Failure = "The Kimi session was terminated before the turn completed."; yield break; }
                if (type == "user.message" && thread is null)
                {
                    // Once our input is consumed, the coordinator can echo steer messages at step
                    // boundaries. A normal next-turn input is consumed after the idle boundary.
                    if (started) continue;
                    started = inputId == id;
                    priorTurn = !started;
                    continue;
                }
                if (turn.Actions.Count > 0 && !started && turn.Actions.Any(reply => reply.Kind == type && reply.Id == Str(data, "event_id")))
                {
                    replied.Add(Str(data, "event_id")!);
                    started = true;
                    continue;
                }
                if (!started)
                {
                    if (type == "session.usage" && thread is null && Usage(Get(data, "usage")) is { } before) baseline = before;
                    if (type == "session.error" && !priorTurn && thread is null && Str(data, "error_type")?.StartsWith("repository_", StringComparison.Ordinal) == true)
                    { Failure = ErrorText(data); yield break; }
                    continue;
                }
                if (replied.Count < turn.Actions.Count && turn.Actions.Any(reply => reply.Kind == type && reply.Id == Str(data, "event_id")))
                    replied.Add(Str(data, "event_id")!);

                switch (type)
                {
                    case "agent.delta" when thread is null && Str(data, "kind") is "text" or "thinking" && Str(data, "delta") is { Length: > 0 } delta:
                        var kind = Str(data, "kind")!;
                        if (!previews.TryGetValue(kind, out var preview)) previews[kind] = preview = new();
                        preview.Append(delta);
                        yield return new(kind, delta);
                        break;
                    case "agent.message" or "agent.thinking" when thread is null:
                        var finalKind = type == "agent.message" ? "text" : "thinking";
                        var final = string.Concat(Items(Get(data, "content")).Where(p => Str(p, "type") == finalKind).Select(p => Str(p, finalKind)));
                        if (previews.Remove(finalKind, out var emitted))
                        {
                            if (final.StartsWith(emitted.ToString(), StringComparison.Ordinal)) final = final[emitted.Length..];
                            else if (final.Length > 0) { Failure = "Kimi's completed message did not match its streamed preview."; yield break; }
                        }
                        yield return new(finalKind, final, End: true);
                        break;
                    case "agent.tool_use" when Str(Get(data, "tool_use"), "id") is { Length: > 0 } toolId && Str(Get(data, "tool_use"), "name") is { Length: > 0 } name
                        && Get(Get(data, "tool_use"), "input") is { ValueKind: JsonValueKind.Object } toolInput:
                        var use = new Tool("kimi_" + id, name, toolInput, item);
                        remote[(thread, toolId)] = use;
                        if (Str(data, "evaluated_permission") == "always_ask") pending[id] = use;
                        else yield return new(Tool: use);
                        break;
                    case "agent.custom_tool_use" when Str(data, "name") is { Length: > 0 } name && Get(data, "input") is { ValueKind: JsonValueKind.Object } customInput:
                        pending[id] = new("kimi_" + id, name, customInput, item, Client: true);
                        break;
                    case "agent.tool_result" when Str(Get(data, "tool_result"), "tool_use_id") is { } resultId:
                        if (!remote.TryGetValue((thread, resultId), out var tool))
                            tool = new("kimi_" + id, "kimi_tool_result", Json(new { }), item);
                        var result = Get(data, "tool_result");
                        var structured = Get(result, "structured_content");
                        var rendered = structured.ValueKind == JsonValueKind.Array && structured.GetArrayLength() > 0 ? structured
                            : Get(result, "content") is { ValueKind: JsonValueKind.Array } modelContent ? modelContent : Json(Array.Empty<object>());
                        var failed = Get(result, "is_error").ValueKind == JsonValueKind.True;
                        yield return new(Tool: tool with { Event = item, Output = Json(new { content = rendered, is_error = failed }) });
                        if (!failed && structured.ValueKind == JsonValueKind.Array)
                            foreach (var descriptor in structured.EnumerateArray())
                                if (await downloads.TryReadAsync(descriptor) is { } download)
                                    yield return new(Tool: download);
                        break;
                    case "session.error" when thread is null:
                        executionError = data;
                        diagnostic = ErrorText(data); // e.g. an MCP connection failure may not stop a turn.
                        break;
                    case "session.usage" when thread is null: usage = Get(data, "usage"); break;
                    case "session.status" when thread is null && Str(data, "status") == "idle" && (turn.Actions.Count == 0 || replied.Count == turn.Actions.Count):
                        var stop = Get(data, "stop_reason");
                        Stop = Str(stop, "type");
                        if (Stop == "requires_action")
                        {
                            foreach (var eventId in Items(Get(stop, "event_ids")).Select(Text).OfType<string>().Distinct(StringComparer.Ordinal))
                            {
                                if (!pending.TryGetValue(eventId, out var action)) continue;
                                var proof = turn.ActionReferences.Protect(new ActionReference(turn.Session.Id, eventId, action.Client ? "user.custom_tool_result" : "user.tool_confirmation"));
                                yield return new(Tool: action with { Action = proof, Id = action.Client ? ActionPrefix + proof : action.Id });
                            }
                        }
                        else if (Stop != "end_turn")
                            Failure = Str(executionError, "error_type") switch
                            {
                                "rate_limited" => "Kimi rate-limited the agent during execution. Wait before continuing; the gateway did not replay the turn.",
                                "quota_exceeded" => "Kimi’s model quota is exhausted. Check the provider account before continuing.",
                                _ => diagnostic ?? (Stop == "canceled" ? "The Kimi agent turn was canceled." : "The Kimi agent did not complete this turn.")
                            };
                        yield break;
                }
            }
        }

        private async Task WaitForStreamAsync(int attempt)
        {
            var delay = TimeSpan.FromSeconds(1 << (attempt - 1));
            if (retry is not null) await retry(new("stream_events", attempt, delay));
            await Task.Delay(delay, ct);
        }

        private async Task<bool> ReceiveAsync()
        {
            try { return await frames!.MoveNextAsync(); }
            catch (UpstreamHttpException e) when (e.StatusCode == HttpStatusCode.TooManyRequests)
            { Failure = GatewayCall.SafeProviderMessage(call.Context, e.Diagnostic) ?? "Kimi rate-limited the event stream. Check the session before retrying."; return false; }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or HttpRequestException { StatusCode: null }) { return false; }
        }

        private string ErrorText(JsonElement data) => GatewayCall.SafeProviderMessage(call.Context, Str(data, "message")) ?? "Kimi reported a session error.";

        public async ValueTask DisposeAsync()
        {
            if (frames is not null) { var active = frames; frames = null; await active.DisposeAsync(); }
        }
    }
}
