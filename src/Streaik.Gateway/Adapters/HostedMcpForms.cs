using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

// At the public conversation boundary. Never let synthetic forms or answers into a provider adapter.
internal static partial class HostedMcpForms
{
    internal const string Prefix = McpFormWire.Prefix;
    private const int MaxTicket = 512 * 1024;
    private const int MaxRounds = 12;
    private static readonly object ContextKey = new();

    internal sealed record Pause(Protocol Protocol, string Model, string Conversation, string Id, DateTimeOffset Expires,
        int Round, McpFormContinuation Operation, GatewayAsyncContinuation.Frame[] History);
    internal sealed record Request(Protocol Protocol, bool Stream, JsonElement History, string? ConversationId, string[] Calls,
        Dictionary<string, JsonElement> Answers, string? Ticket, bool HasFrontier)
    {
        internal string Conversation() => Hash(History, Protocol, ConversationId);
    }

    internal static Request? Get(HttpContext context) => context.Items.TryGetValue(ContextKey, out var value) ? (Request)value! : null;
    internal static bool IsReserved(string? name) => name == McpFormContinuation.InputToolName;
    private static string CallId(string id, int index) => $"{Prefix}{id}_{index}";

    internal static JsonElement ReadRequest(HttpContext context, JsonElement body, Protocol protocol)
    {
        try
        {
            var clean = McpFormWire.ReadRequest(body, protocol switch
            {
                Protocol.Chat => McpFormWire.Protocol.Chat, Protocol.Messages => McpFormWire.Protocol.Messages,
                Protocol.Responses => McpFormWire.Protocol.Responses, _ => McpFormWire.Protocol.Vercel
            }, out var form);
            if (form is not null) context.Items[ContextKey] = new Request(protocol, form.Stream, form.History, form.ConversationId, form.Calls, form.Answers, form.Ticket, form.HasFrontier);
            return clean;
        }
        catch (JsonException) { throw Invalid(); }
    }

    internal static void ValidateTools(GatewayCall call, IReadOnlyList<HostedToolDefinition> definitions)
    {
        var enabled = definitions.OfType<McpToolDefinition>().Where(tool => tool.SupportsFormElicitation && tool.Allows(ToolCaller.Direct)).ToArray();
        if (enabled.Length == 0)
        {
            if (Get(call.Context)?.HasFrontier == true) throw Invalid();
            return;
        }
        if (enabled.Any(tool => tool.AllowedCallers?.Contains(ToolCaller.Programmatic) == true) ||
            ResourceReadDefinition.ExecutableTools(definitions).Any(tool => tool is WaitToolDefinition or DeferredHostedToolDefinition { Async: true }))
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

    internal static McpFormWire.Call[] Issue(GatewayCall call, McpCallOutcome.InputRequired pending, GatewayAsyncContinuation.Frame[] history, int previousRound)
    {
        if (Get(call.Context) is not { } request || previousRound >= MaxRounds)
            throw new ContractException("The hosted MCP form round limit was reached or forms are unavailable on this route.", 422);
        var id = Guid.NewGuid().ToString("N");
        var pause = new Pause(request.Protocol, call.Model, request.Conversation(), id, DateTimeOffset.UtcNow.AddMinutes(15), previousRound + 1, pending.Continuation, history);
        var ticket = References(call, out _).Protect(pause);
        if (ticket.Length > MaxTicket) throw new ContractException("The hosted MCP continuation exceeds the request size limit.", 422);
        return pause.Operation.Keys.Select((key, index) => new McpFormWire.Call(CallId(id, index), pending.Forms[key],
            index == 0 ? new() { ["streaik"] = new Dictionary<string, object> { [McpFormWire.TicketKey] = ticket } } : null)).ToArray();
    }

    internal static UIMessagePart[] VercelParts(IEnumerable<McpFormWire.Call> calls) => calls.Select(call => (UIMessagePart)new ToolCallPart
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

internal sealed class HostedMcpFormPause(GatewayCall call, HostedMcpForms.Request request, McpFormWire.Call[] calls) : Exception
{
    internal GatewayCall Call { get; } = call;
    internal HostedMcpForms.Request Request { get; } = request;
    internal McpFormWire.Call[] Calls { get; } = calls;
}
