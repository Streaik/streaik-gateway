using System.Text.Json;
using Streaik.Providers.Anthropic;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class ManagedAgents
{
    private sealed record ProviderTool(string Id, string Name, JsonElement Input, JsonElement? Output, JsonElement? Event);

    private sealed class Turn(GatewayCall call, AnthropicProvider provider, string id, List<JsonElement> events, ProviderTool? session,
        decimal? baselineCents)
    {
        public GatewayCall Call => call;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;
        public ProviderTool? Session => session;
        public IEnumerable<JsonElement> PendingCustomTools => customTools.Where(t => PendingIds.Contains(Str(t, "id")!));
        public JsonElement? Terminal { get; private set; }
        public GatewayPrice? Cost { get; private set; }
        public long InputTokens { get; private set; }
        public long OutputTokens { get; private set; }
        public long CacheRead { get; private set; }
        public long CacheWrite { get; private set; }
        public string? Stop => Str(Get(Terminal ?? default, "stop_reason"), "type");
        public bool NeedsAction => Stop == "requires_action";
        public bool Failed => Str(Terminal ?? default, "type") is "session.error" or "session.status_terminated" or "session.deleted" || Stop == "retries_exhausted";
        public string Error => GatewayCall.SafeProviderMessage(call.Context, Str(Get(Terminal ?? default, "error"), "message"))
            ?? "The Anthropic agent did not complete this turn.";
        public HashSet<string> PendingIds { get; } = new(StringComparer.Ordinal);
        private readonly List<JsonElement> customTools = [];
        private JsonElement? sessionUsage;

        public Dictionary<string, JsonElement> Metadata => GatewayPricing.Attach(new Dictionary<string, JsonElement>
        {
            ["anthropic"] = Json(new Dictionary<string, object?>
            {
                ["session_id"] = id, ["terminal_event"] = Str(Terminal ?? default, "type") == "session.error"
                    ? new { type = "session.error", error = new { message = Error, type = Str(Get(Terminal!.Value, "error"), "type"),
                        retry_status = Get(Get(Terminal.Value, "error"), "retry_status") is { ValueKind: JsonValueKind.Object } value ? (JsonElement?)value : null } }
                    : Terminal is { } terminal ? WithoutListCost(terminal) : (JsonElement?)null,
                ["session_usage"] = sessionUsage is { } usage ? WithoutListCost(usage) : (JsonElement?)null
            })
        }, Cost)!;

        public async IAsyncEnumerable<JsonElement> ReadAsync()
        {
            await foreach (var item in provider.RunManagedAgentTurnAsync(id, events, call.Headers, call.Ct))
            {
                switch (Str(item, "type"))
                {
                    case "span.model_request_end":
                        var usage = Get(item, "model_usage");
                        InputTokens += Number(usage, "input_tokens"); OutputTokens += Number(usage, "output_tokens");
                        CacheRead += Number(usage, "cache_read_input_tokens"); CacheWrite += Number(usage, "cache_creation_input_tokens");
                        break;
                    case "session.usage": sessionUsage = item; break;
                    case "agent.custom_tool_use" when AnthropicId(Str(item, "id")) && AnthropicId(Str(item, "name")):
                        customTools.Add(item);
                        break;
                    case "session.status_idle":
                        Terminal = item;
                        foreach (var action in Items(Get(item, "stop_reason"), "event_ids"))
                            if (Text(action) is { } actionId) PendingIds.Add(actionId);
                        break;
                    case "session.status_terminated": case "session.deleted": Terminal = item; break;
                    case "session.error" when Str(Get(Get(item, "error"), "retry_status"), "type") is "terminal" or "exhausted":
                        Terminal = item; break;
                }
                yield return item;
            }

            // Anthropic's all-in list cost is cumulative, so only bill the change from the request's baseline.
            if (baselineCents is { } baseline &&
                (await ReadListCostCentsAsync(call, provider, id) ?? ListCostCents(sessionUsage ?? default)) is { } finalCents)
                Cost = new GatewayPrice(Math.Max(0m, finalCents - baseline) / 100m);
        }
    }

    private static long Number(JsonElement value, string field) => Get(value, field) is { ValueKind: JsonValueKind.Number } n
        && n.TryGetInt64(out var count) && count >= 0 ? count : 0;

    private static IEnumerable<string> AgentText(JsonElement item) => Str(item, "type") == "agent.message"
        ? Items(item, "content").Where(p => Str(p, "type") == "text").Select(p => Str(p, "text")).OfType<string>() : [];

    private static ProviderTool? AgentTool(JsonElement item) => Str(item, "type") is "agent.tool_use" or "agent.mcp_tool_use"
        && Str(item, "id") is { } id && Str(item, "name") is { } name ? new ProviderTool(id, name, ToolInput(item), null, item) : null;

    private static string? AgentToolResultId(JsonElement item) => Str(item, "type") switch
    {
        "agent.tool_result" => Str(item, "tool_use_id"),
        "agent.mcp_tool_result" => Str(item, "mcp_tool_use_id"),
        _ => null
    };

    private static JsonElement ToolInput(JsonElement item) => Get(item, "input") is { ValueKind: JsonValueKind.Object } input ? input : Json(new { });

    private static Dictionary<string, Dictionary<string, object>?> EventMetadata(JsonElement item) => new()
        { ["anthropic"] = new() { ["event"] = item } };

    private static async IAsyncEnumerable<UIMessagePart> VercelParts(Turn turn)
    {
        yield return new StartStepUIPart();
        if (turn.Session is { } session)
        {
            yield return new ToolCallPart { ToolCallId = session.Id, ToolName = SessionTool, Title = "Create Anthropic managed-agent session",
                Input = session.Input, ProviderExecuted = true, Dynamic = true,
                ProviderMetadata = new() { ["anthropic"] = new() { ["session_reference"] = Str(session.Output!.Value, "session_reference")! } } };
            yield return new ToolOutputAvailablePart { ToolCallId = session.Id, Output = session.Output!.Value, ProviderExecuted = true, Dynamic = true };
        }
        var index = 0;
        var startedTools = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var item in turn.ReadAsync())
        {
            foreach (var text in AgentText(item))
            {
                var textId = $"{turn.Id}_{index++}";
                yield return new TextStartUIMessageStreamPart { Id = textId };
                yield return new TextDeltaUIMessageStreamPart { Id = textId, Delta = text };
                yield return new TextEndUIMessageStreamPart { Id = textId, ProviderMetadata = new() { ["anthropic"] = new { @event = item } } };
            }
            if (AgentTool(item) is { } tool && startedTools.Add(tool.Id)) yield return VercelTool(tool);
            if (AgentToolResultId(item) is { } id && startedTools.Contains(id))
                yield return new ToolOutputAvailablePart { ToolCallId = id, Output = item, ProviderExecuted = true, Dynamic = true, ProviderMetadata = EventMetadata(item) };
        }
        foreach (var tool in turn.PendingCustomTools)
            yield return new ToolCallPart { ToolCallId = Str(tool, "id")!, ToolName = Str(tool, "name")!, Input = ToolInput(tool),
                ProviderExecuted = false, Dynamic = true, ProviderMetadata = EventMetadata(tool) };

        // Provider approvals are explicit via providerMetadata.anthropic.managed_agents,
        // not client tool execution or a gateway-side automatic confirmation.
        var reason = turn.Failed ? "error" : turn.NeedsAction ? "tool-calls" : turn.Stop switch
        { "refusal" => "content-filter", "budget_reached" => "length", _ => "stop" };
        yield return new FinishUIPart { FinishReason = reason, MessageMetadata = FinishMessageMetadata.FromDictionary(new()
        {
            ["model"] = turn.Call.Model, ["timestamp"] = turn.Created, ["providerMetadata"] = turn.Metadata,
            ["usage"] = Json(new { promptTokens = turn.InputTokens + turn.CacheRead + turn.CacheWrite, completionTokens = turn.OutputTokens })
        }) };
        if (turn.Failed) yield return new ErrorUIPart { ErrorText = turn.Error };
    }

    private static ToolCallPart VercelTool(ProviderTool tool) => new() { ToolCallId = tool.Id, ToolName = tool.Name, Input = tool.Input,
        ProviderExecuted = true, Dynamic = true, ProviderMetadata = tool.Event is { } evt ? EventMetadata(evt) : null };
}
