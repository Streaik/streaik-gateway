using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

// At the public conversation boundary. Never let synthetic forms or answers into a provider adapter.
internal static partial class HostedMcpForms
{
    internal const string Prefix = "call_streaik_form_";
    private const string TicketKey = "form_continuation";
    private const int MaxTicket = 512 * 1024;
    private const int MaxRounds = 12;
    private static readonly object ContextKey = new();

    internal sealed record Call(string Id, JsonElement Input, Dictionary<string, Dictionary<string, object>?>? Metadata);
    internal sealed record Pause(Protocol Protocol, string Model, string Conversation, string Id, DateTimeOffset Expires,
        int Round, McpFormContinuation Operation, GatewayAsyncContinuation.Frame[] History);
    internal sealed record Request(Protocol Protocol, bool Stream, JsonElement History, string? ConversationId, string[] Calls,
        Dictionary<string, JsonElement> Answers, string? Ticket, bool HasFrontier)
    {
        internal string Conversation() => Hash(History, Protocol, ConversationId);
    }

    internal static Request? Get(HttpContext context) => context.Items.TryGetValue(ContextKey, out var value) ? (Request)value! : null;
    private static bool IsId(string? id) => id?.StartsWith(Prefix, StringComparison.Ordinal) == true;
    internal static bool IsReserved(string? name) => name == McpFormContinuation.InputToolName;
    private static string CallId(string id, int index) => $"{Prefix}{id}_{index}";

    internal static JsonElement ReadRequest(HttpContext context, JsonElement body, Protocol protocol)
    {
        if (body.ValueKind != JsonValueKind.Object) return body;
        var field = protocol == Protocol.Responses ? "input" : "messages";
        var conversationId = protocol == Protocol.Vercel && body.TryGetProperty("id", out var conversation) && conversation.ValueKind == JsonValueKind.String
            ? conversation.GetString() : null;
        var stream = protocol == Protocol.Vercel || body.TryGetProperty("stream", out var option) && option.ValueKind == JsonValueKind.True;
        body.TryGetProperty(field, out var history);
        if (history.ValueKind != JsonValueKind.Array || !history.GetRawText().Contains(Prefix, StringComparison.Ordinal))
        {
            context.Items[ContextKey] = new Request(protocol, stream, history, conversationId, [], new(StringComparer.Ordinal), null, false);
            return body;
        }

        var document = JsonNode.Parse(body.GetRawText())!.AsObject();
        var entries = document[field]!.AsArray();
        var calls = new List<string>();
        var answers = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        string? ticket = null;
        var frontier = false;
        void Ordinary() { frontier = false; calls.Clear(); answers.Clear(); ticket = null; }
        void CallPart(string id, JsonObject part, string nameKey, string metadataKey)
        {
            // Clients can replay complete prior form rounds. A new batch is the frontier.
            if (calls.Count != 0 && calls.All(answers.ContainsKey) && RoundId(calls[0]) != RoundId(id)) Ordinary();
            if (!IsReserved(Text(part[nameKey])) || calls.Contains(id, StringComparer.Ordinal)) throw Invalid();
            frontier = true;
            calls.Add(id);
            if (part[metadataKey] is JsonObject metadata && metadata["streaik"] is JsonObject streaik && Text(streaik[TicketKey]) is { } token)
            {
                if (ticket is not null && ticket != token) throw Invalid();
                ticket = token;
            }
        }
        void Answer(string id, JsonNode? value, bool parseText)
        {
            frontier = true;
            if (parseText && Text(value) is { } json)
            {
                if (json.Length > 64 * 1024) throw Invalid();
                value = JsonNode.Parse(json);
            }
            if (value is null || !answers.TryAdd(id, JsonSerializer.SerializeToElement(value))) throw Invalid();
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not JsonObject item) { Ordinary(); continue; }
            var role = Text(item["role"]);
            if (protocol == Protocol.Responses)
            {
                var id = Text(item["call_id"]);
                if (IsId(id) && Text(item["type"]) is "function_call" or "function_call_output")
                {
                    if (Text(item["type"]) == "function_call") CallPart(id!, item, "name", "provider_metadata");
                    else Answer(id!, item["output"], parseText: true);
                    entries.RemoveAt(i--);
                }
                else Ordinary();
                continue;
            }
            if (protocol == Protocol.Chat)
            {
                var id = Text(item["tool_call_id"]);
                if (role == "tool" && IsId(id))
                {
                    Answer(id!, item["content"], parseText: true);
                    entries.RemoveAt(i--);
                    continue;
                }
                if (role != "assistant" || item["tool_calls"] is not JsonArray chatCalls) { Ordinary(); continue; }
                if (item["content"] is JsonArray { Count: > 0 } || !string.IsNullOrEmpty(Text(item["content"]))) Ordinary();
                var removed = false;
                for (var j = 0; j < chatCalls.Count; j++)
                {
                    if (chatCalls[j] is not JsonObject tool || Text(tool["id"]) is not { } toolId || !IsId(toolId)) { Ordinary(); continue; }
                    if (tool["function"] is not JsonObject function) throw Invalid();
                    var synthetic = new JsonObject { ["name"] = function["name"]?.DeepClone(), ["provider_metadata"] = tool["provider_metadata"]?.DeepClone() };
                    CallPart(toolId, synthetic, "name", "provider_metadata");
                    chatCalls.RemoveAt(j--);
                    removed = true;
                }
                if (removed && chatCalls.Count == 0 && (item["content"] is null or JsonArray { Count: 0 } || Text(item["content"]) == "")) entries.RemoveAt(i--);
                continue;
            }

            var blocksKey = protocol == Protocol.Vercel ? "parts" : "content";
            if (item[blocksKey] is not JsonArray blocks || blocks.Count == 0) { Ordinary(); continue; }
            var stripped = false;
            for (var j = 0; j < blocks.Count; j++)
            {
                if (blocks[j] is not JsonObject block) { Ordinary(); continue; }
                var kind = Text(block["type"]);
                if (protocol == Protocol.Vercel)
                {
                    var id = Text(block["toolCallId"]);
                    if (role == "assistant" && IsId(id))
                    {
                        if (kind == "dynamic-tool") CallPart(id!, block, "toolName", "callProviderMetadata");
                        else if (kind == $"tool-{McpFormContinuation.InputToolName}")
                            CallPart(id!, new JsonObject { ["toolName"] = McpFormContinuation.InputToolName, ["callProviderMetadata"] = block["callProviderMetadata"]?.DeepClone() }, "toolName", "callProviderMetadata");
                        else throw Invalid();
                        if (Text(block["state"]) == "output-available") Answer(id!, block["output"], parseText: false);
                    }
                    else { if (kind != "step-start") Ordinary(); continue; }
                }
                else if (kind == "tool_use" && role == "assistant" && Text(block["id"]) is { } use && IsId(use))
                    CallPart(use, block, "name", "provider_metadata");
                else if (kind == "tool_result" && role == "user" && Text(block["tool_use_id"]) is { } result && IsId(result))
                {
                    if (block["content"] is JsonArray { Count: 1 } content && content[0] is JsonObject text && Text(text["type"]) == "text")
                        Answer(result, text["text"], parseText: true);
                    else Answer(result, block["content"], parseText: true);
                }
                else { Ordinary(); continue; }
                blocks.RemoveAt(j--);
                stripped = true;
            }
            if (stripped && (blocks.Count == 0 || protocol == Protocol.Vercel && blocks.All(block => block is JsonObject part && Text(part["type"]) == "step-start")))
                entries.RemoveAt(i--);
        }
        context.Items[ContextKey] = new Request(protocol, stream, JsonSerializer.SerializeToElement(entries), conversationId, [.. calls], answers, ticket, frontier);
        return JsonSerializer.SerializeToElement(document);
    }

    internal static void ValidateTools(GatewayCall call, IReadOnlyList<HostedToolDefinition> definitions)
    {
        var enabled = definitions.OfType<McpToolDefinition>().Where(tool => tool.SupportsFormElicitation && tool.Allows(ToolCaller.Direct)).ToArray();
        if (enabled.Length == 0)
        {
            if (Get(call.Context)?.HasFrontier == true) throw Invalid();
            return;
        }
        if (enabled.Any(tool => tool.AllowedCallers?.Contains(ToolCaller.Programmatic) == true) || definitions.Any(tool => tool is WaitToolDefinition or DeferredHostedToolDefinition { Async: true }))
            throw new ContractException("Hosted MCP form elicitation requires direct, interactive tools.", 422);
        _ = References(call, out _);
    }

    internal static void RejectReselection(HttpContext context)
    {
        if (Get(context)?.HasFrontier == true)
            throw new ContractException("Continue the hosted MCP form with the selected model, without another model selection.", 422);
    }

    internal static async Task<(Pause Pause, McpCallOutcome Outcome)?> ResumeAsync(GatewayCall call, HostedToolTurn turn)
    {
        if (Get(call.Context) is not { HasFrontier: true, Ticket: { } ticket } request)
        {
            if (Get(call.Context)?.HasFrontier == true) throw Invalid();
            return null;
        }
        var references = References(call, out var replay);
        Pause pause;
        try { pause = references.Read<Pause>(ticket, maxLength: MaxTicket); }
        catch (ContractException) { throw Invalid(); }
        var ids = pause.Operation.Keys.Select((_, index) => CallId(pause.Id, index)).ToArray();
        if (pause.Protocol != request.Protocol || pause.Model != call.Model || pause.Conversation != request.Conversation() ||
            pause.Expires <= DateTimeOffset.UtcNow || !request.Calls.ToHashSet(StringComparer.Ordinal).SetEquals(ids) ||
            !request.Answers.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(ids)) throw Invalid();
        var answers = pause.Operation.Keys.Select((key, index) => (key, request.Answers[ids[index]])).ToDictionary(pair => pair.key, pair => pair.Item2, StringComparer.Ordinal);
        if (!pause.Operation.Accepts(answers) || !await replay.TryConsumeAsync(pause.Id, pause.Expires, call.Ct)) throw Invalid();
        return (pause, await turn.ResumeFormAsync(pause.Operation, answers, call.Ct));
    }

    internal static Call[] Issue(GatewayCall call, McpCallOutcome.InputRequired pending, GatewayAsyncContinuation.Frame[] history, int previousRound)
    {
        if (Get(call.Context) is not { } request || previousRound >= MaxRounds)
            throw new ContractException("The hosted MCP form round limit was reached or forms are unavailable on this route.", 422);
        var id = Guid.NewGuid().ToString("N");
        var pause = new Pause(request.Protocol, call.Model, request.Conversation(), id, DateTimeOffset.UtcNow.AddMinutes(15), previousRound + 1, pending.Continuation, history);
        var ticket = References(call, out _).Protect(pause);
        if (ticket.Length > MaxTicket) throw new ContractException("The hosted MCP continuation exceeds the request size limit.", 422);
        return pause.Operation.Keys.Select((key, index) => new Call(CallId(id, index), pending.Forms[key],
            index == 0 ? new() { ["streaik"] = new Dictionary<string, object> { [TicketKey] = ticket } } : null)).ToArray();
    }

    internal static UIMessagePart[] VercelParts(IEnumerable<Call> calls) => calls.Select(call => (UIMessagePart)new ToolCallPart
    {
        ToolCallId = call.Id, ToolName = McpFormContinuation.InputToolName, Input = call.Input,
        ProviderExecuted = false, Dynamic = true, ProviderMetadata = call.Metadata
    }).ToArray();

    private static GatewayReferences References(GatewayCall call, out IMcpFormReplayStore replay)
    {
        replay = call.Context.RequestServices.GetService<IMcpFormReplayStore>()
            ?? throw new ContractException("Hosted MCP form elicitation is not enabled on this host.", 422);
        return new GatewayReferences(call, "hosted-mcp-form-v1:" + (replay as LocalMcpFormReplayStore)?.InstanceScope);
    }

    private static string? Text(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
    private static string RoundId(string id) => id[..id.LastIndexOf('_')];

    private static string Hash(JsonElement history, Protocol protocol, string? conversationId)
    {
        if (protocol == Protocol.Responses && history.ValueKind == JsonValueKind.String)
            history = JsonSerializer.SerializeToElement(new[] { new { role = "user", content = history.GetString() } });
        object? items;
        if (history.ValueKind != JsonValueKind.Array) items = Canonical(history);
        else
        {
            if (protocol == Protocol.Responses)
                items = history.EnumerateArray().Where(item => item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String || !(kind.ValueEquals("mcp_approval_request") || kind.ValueEquals("mcp_approval_response")))
                    .Select(Canonical).ToArray();
            else if (protocol == Protocol.Vercel)
                items = history.EnumerateArray().Select(item =>
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
                        return Canonical(item);
                    var retained = parts.EnumerateArray().Where(part =>
                    {
                        if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return true;
                        if (type.ValueEquals("step-start")) return false;
                        if (!type.ValueEquals("dynamic-tool") && !type.GetString()!.StartsWith("tool-", StringComparison.Ordinal)) return true;
                        return !HostedMcpChatApproval.IsApproval(part.Deserialize<ToolInvocationPart>(JsonSerializerOptions.Web)!);
                    }).ToArray();
                    if (retained.Length == 0) return null;
                    var copy = CanonicalObject(item);
                    copy["parts"] = retained.Select(Canonical).ToArray();
                    copy.Remove("metadata"); // Usage and client presentation metadata are not conversation input.
                    return copy;
                }).OfType<object>().ToArray();
            else items = Canonical(history);
        }
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { conversationId, items })));
    }
    private static object? Canonical(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => CanonicalObject(value),
        JsonValueKind.Array => value.EnumerateArray().Select(Canonical).ToArray(),
        JsonValueKind.Undefined => null,
        _ => value
    };

    private static SortedDictionary<string, object?> CanonicalObject(JsonElement value)
    {
        var properties = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!properties.TryAdd(field.Name, Canonical(field.Value))) throw new JsonException("Duplicate conversation property.");
        return properties;
    }
    internal static ContractException Invalid() => new("Invalid, incomplete, expired, or already used hosted MCP form continuation.", 403);
}

internal sealed class HostedMcpFormPause(GatewayCall call, HostedMcpForms.Request request, HostedMcpForms.Call[] calls) : Exception
{
    internal GatewayCall Call { get; } = call;
    internal HostedMcpForms.Request Request { get; } = request;
    internal HostedMcpForms.Call[] Calls { get; } = calls;
}
