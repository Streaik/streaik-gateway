using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class OpenAIManagedAgents
{
    private sealed record AgentCall(string Id, string Name, JsonElement Input, JsonElement Action);
    private sealed record AgentActivity(string Id, string Name, object Input, object Output);
    private sealed record TextUpdate(string Id, bool Reasoning, string? Delta, bool End, JsonElement Event);

    private static AgentCall? PendingCall(JsonElement action)
    {
        if (ActionCallId(action) is not { } id) return null;
        if (Str(action, "type") == "function_call")
        {
            var name = Str(action, "name");
            if (!Identifier(name) || name is SessionTool or InputTool) return null;
            var arguments = Get(action, "arguments");
            return new(id, name!, Present(arguments) ? arguments : Json(new { }), action);
        }
        var request = Get(action, "request");
        var kind = Str(request, "type");
        if (kind == "browser_authentication")
        {
            // Only expose that input was requested; never render credential controls.
            var cancel = Json(new { mode = "form", message = "OpenAI requested sensitive input. Streaik does not collect it in chat. Cancel to continue without it.",
                requestedSchema = new { type = "object", properties = new { }, required = Array.Empty<string>() } });
            return new(id, InputTool, cancel, Json(new { type = Str(action, "type"), request_id = Str(action, "request_id"),
                turn_id = Str(action, "turn_id"), request = new { type = kind }, sensitive = true }));
        }
        if (kind is not ("mcp_tool_call" or "browser_origin_access")) return null;
        var message = kind == "browser_origin_access" ? $"Allow OpenAI to access {Str(request, "origin")}?"
            : Str(request, "message") ?? "Approve the OpenAI agent's MCP tool call?";
        return new(id, InputTool, Json(new { mode = "form", message,
            requestedSchema = new { type = "object", properties = new { decision = new { type = "string", title = "Decision", @enum = new[] { "approve", "deny" } } }, required = new[] { "decision" } } }), action);
    }

    private static AgentActivity? Activity(Turn turn, JsonElement evt)
    {
        if (turn.SessionOutput(evt) is { } session) return new("managed_" + turn.SessionId, SessionTool, turn.SessionInput, session);
        // These are finished provider activities, never client-executable functions.
        if (Str(evt, "type") == "agent.session.turn.item.done" && Get(evt, "item") is var item
            && Str(item, "type") is "mcp_call" or "web_search_call" && Identifier(Str(item, "id")))
        {
            var name = Str(item, "name") ?? Str(item, "type")!;
            return new(Str(item, "id")!, name, Present(Get(item, "arguments")) ? Get(item, "arguments") : Json(new { }), item);
        }
        return null;
    }

    private sealed class AgentTextParts
    {
        private readonly Dictionary<string, StringBuilder> parts = new(StringComparer.Ordinal);
        private readonly HashSet<string> done = new(StringComparer.Ordinal);

        public IEnumerable<TextUpdate> Read(JsonElement evt)
        {
            var type = Str(evt, "type");
            var id = Str(evt, "item_id");
            var reasoning = type?.Contains("reasoning_summary", StringComparison.Ordinal) == true;
            if (Identifier(id))
            {
                var key = Key(id!, reasoning, Number(evt, reasoning ? "summary_index" : "content_index"));
                var value = type switch
                {
                    "agent.session.turn.output_text.delta" or "agent.session.turn.reasoning_summary_text.delta" => Str(evt, "delta"),
                    "agent.session.turn.output_text.done" or "agent.session.turn.reasoning_summary_text.done" => Str(evt, "text"),
                    "agent.session.turn.content_part.done" or "agent.session.turn.reasoning_summary_part.done" => Str(Get(evt, "part"), "text"),
                    _ => null
                };
                if (value is not null && Append(key, reasoning, value, !type!.EndsWith(".delta", StringComparison.Ordinal), evt) is { } update)
                    yield return update;
            }
            if (type != "agent.session.turn.item.done") yield break;
            var item = Get(evt, "item");
            id = Str(item, "id");
            reasoning = Str(item, "type") == "reasoning";
            if (!Identifier(id) || !(reasoning || Assistant(item) && Str(item, "type") == "message")) yield break;
            var index = 0;
            foreach (var part in Items(item, reasoning ? "summary" : "content"))
            {
                var key = Key(id!, reasoning, index++);
                if (Str(part, "text") is { } text && Append(key, reasoning, text, true, evt) is { } update) yield return update;
            }
        }

        private static string Key(string id, bool reasoning, long index) => $"{(reasoning ? "rs" : "msg")}_{id}_{index}";
        private TextUpdate? Append(string id, bool reasoning, string value, bool end, JsonElement evt)
        {
            if (done.Contains(id)) return null;
            if (!parts.TryGetValue(id, out var text)) parts[id] = text = new();
            var delta = end ? value.StartsWith(text.ToString(), StringComparison.Ordinal) ? value[text.Length..] : "" : value;
            text.Append(delta);
            if (end) done.Add(id);
            return new(id, reasoning, delta, end, evt);
        }
    }

    private static async IAsyncEnumerable<UIMessagePart> VercelParts(Turn turn, IAsyncEnumerator<JsonElement> events)
    {
        yield return new StartStepUIPart();
        var text = new AgentTextParts();
        var open = new Dictionary<string, bool>(StringComparer.Ordinal);
        var activities = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var evt in turn.ReadAsync(events))
        {
            if (Activity(turn, evt) is { } activity && activities.Add(activity.Id))
            {
                yield return new ToolCallPart { ToolCallId = activity.Id, ToolName = activity.Name, Input = activity.Input,
                    ProviderExecuted = true, Dynamic = true };
                yield return new ToolOutputAvailablePart { ToolCallId = activity.Id, Output = activity.Output, ProviderExecuted = true, Dynamic = true };
            }
            foreach (var part in text.Read(evt))
            {
                if (open.TryAdd(part.Id, part.Reasoning))
                    yield return part.Reasoning ? new ReasoningStartUIPart { Id = part.Id } : new TextStartUIMessageStreamPart { Id = part.Id };
                if (!string.IsNullOrEmpty(part.Delta))
                    yield return part.Reasoning ? new ReasoningDeltaUIPart { Id = part.Id, Delta = part.Delta } : new TextDeltaUIMessageStreamPart { Id = part.Id, Delta = part.Delta };
                if (part.End)
                {
                    yield return part.Reasoning ? new ReasoningEndUIPart { Id = part.Id } : new TextEndUIMessageStreamPart { Id = part.Id,
                        ProviderMetadata = new() { ["openai"] = new { @event = part.Event } } };
                    open.Remove(part.Id);
                }
            }
        }
        foreach (var (id, reasoning) in open)
            yield return reasoning ? new ReasoningEndUIPart { Id = id } : new TextEndUIMessageStreamPart { Id = id };
        foreach (var action in turn.Actions)
            if (PendingCall(action) is { } tool) yield return new ToolCallPart { ToolCallId = tool.Id, ToolName = tool.Name, Input = tool.Input,
                ProviderExecuted = false, Dynamic = true, ProviderMetadata = new() { ["openai"] = new() { ["required_action"] = tool.Action } } };
        if (turn.Status == "failed") yield return new ErrorUIPart { ErrorText = ErrorMessage };
        yield return new FinishUIPart { FinishReason = turn.Status switch { "requires_action" => "tool-calls", "failed" => "error", "incomplete" => "length", "cancelled" => "other", _ => "stop" },
            MessageMetadata = FinishMessageMetadata.FromDictionary(new()
            {
                ["model"] = turn.Call.Model, ["timestamp"] = DateTimeOffset.FromUnixTimeSeconds(turn.Created), ["providerMetadata"] = Metadata(turn),
                ["usage"] = Json(new { promptTokens = Number(turn.Usage, "input_tokens"), completionTokens = Number(turn.Usage, "output_tokens") })
            }) };
    }

    private const string ErrorMessage = "The OpenAI managed-agent turn did not complete.";
    private static object Metadata(Turn turn) => new { openai = new { session_id = turn.SessionId, turn_id = turn.TurnId, status = turn.Status,
        error_code = Identifier(turn.ErrorCode) ? turn.ErrorCode : null, usage = Present(turn.Usage) ? turn.Usage : (JsonElement?)null } };
    private static long Number(JsonElement item, string name) => Get(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var n) ? n : 0;
}
