using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Anthropic;
using Streaik.Vercel.Models;
using Streaik.Vercel.Security;

namespace Streaik.Gateway;

// Only used for the Anthropic agent slug. The shared payloads below are Anthropic
// session resources/events, not a cross-provider request or response model.
internal static partial class ManagedAgents
{
    private const string SessionTool = "create_managed_agent_session";
    private const string ToolItem = "streaik_anthropic_tool";
    private const string OptionsKey = "streaik_anthropic_managed_agents";
    private const string ProviderToolsKey = "streaik_anthropic_tools";
    private const string ClientToolAction = "streaik_anthropic_tool_confirmation";
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;
    private sealed record SessionReference(string Id, string Model, string? Workspace);

    public static bool Matches(GatewayCall call) => call.ProviderId == AnthropicProvider.Id
        && (call.NativeModel == "agent" || call.NativeModel.StartsWith(AnthropicProvider.ManagedAgentPrefix, StringComparison.Ordinal));

    private static SessionReference ReadReference(GatewayCall call, string token)
    {
        var reference = new GatewayReferences(call, "anthropic-managed-agent-session").Read<SessionReference>(token, historical: true);
        if (reference.Model != call.NativeModel || reference.Workspace != call.Headers.GetValueOrDefault(AnthropicProvider.ManagedAgentsWorkspaceHeader)
            || !AnthropicProvider.IsManagedAgentId(reference.Id, "sesn_"))
            throw new ContractException("The Anthropic session reference does not match this model or workspace.", 404);
        return reference;
    }

    private static async Task<bool> SubmitAsync(GatewayCall call, string token, Guid _, string? text)
    {
        var reference = ReadReference(call, token);
        var provider = call.Context.RequestServices.GetRequiredService<AnthropicProvider>();
        var session = await provider.GetManagedAgentSessionAsync(reference.Id, call.Headers, call.Ct);
        if (Str(session, "id") != reference.Id) throw new JsonException("Invalid Anthropic session resource.");
        if (Str(session, "status") != "running") return false;
        var input = text is null ? Json(new { type = "user.interrupt" }) : Json(new { type = "user.message", content = TextBlock(text) });
        await provider.SubmitManagedAgentEventsAsync(reference.Id, [input], call.Headers, call.Ct);
        return true;
    }

    public static async Task RunVercelAsync(GatewayCall call, ChatRequest request)
    {
        var wire = Json(request);
        if (await ManagedAgentSteering.TrySubmitAsync(call, Options(Protocol.Vercel, wire), SubmitAsync)) return;
        var services = call.Context.RequestServices;
        var signer = services.GetService<ToolApprovalSigner>();
        var unavailable = signer is null && services.GetService<IServiceProviderIsService>()?.IsService(typeof(ToolApprovalSigner)) == true;
        if (unavailable && (request.Tools?.Count > 0 || request.Messages.SelectMany(m => m.Parts).OfType<ToolInvocationPart>().Any(t => t.Approval is not null)))
            throw new ContractException("Tool approval signing is unavailable for this request.");
        try { signer?.ValidateIncoming(request.Messages); }
        catch (ToolApprovalSignatureException e) { throw new ContractException(e.Message); }

        var turn = await PrepareAsync(call, Protocol.Vercel, wire);
        var parts = VercelParts(turn);
        parts = VercelAdapter.RequestClientToolApprovals(parts, unavailable, call.Ct);
        await call.WriteVercelStreamAsync(signer is null ? parts : signer.SignOutgoing(parts, call.Ct));
    }

    public static async Task RunAsync(GatewayCall call, Protocol protocol, JsonElement request, bool stream)
    {
        if (await ManagedAgentSteering.TrySubmitAsync(call, Options(protocol, request), SubmitAsync)) return;
        var turn = await PrepareAsync(call, protocol, request);
        await WriteNativeAsync(turn, protocol, stream);
    }

    private static JsonElement Options(Protocol protocol, JsonElement request) => protocol == Protocol.Vercel
        ? Get(Get(Get(request, "providerMetadata"), "anthropic"), "managed_agents") : Get(request, OptionsKey);

    private static async Task<Turn> PrepareAsync(GatewayCall call, Protocol protocol, JsonElement request)
    {
        var segments = call.NativeModel.Split('/');
        if (segments.Length != 3 || !AnthropicProvider.IsManagedAgentId(segments[1], "agent_") || !AnthropicProvider.IsManagedAgentId(segments[2], "env_"))
            throw new ContractException("Use an Anthropic agent model ID of the form anthropic/agent/{agent_id}/{environment_id}.");
        var workspace = call.Headers.GetValueOrDefault(AnthropicProvider.ManagedAgentsWorkspaceHeader);
        if (workspace is not null && !AnthropicProvider.IsManagedAgentId(workspace, "wrkspc_"))
            throw new ContractException("Invalid Anthropic workspace ID.");

        var provider = call.Context.RequestServices.GetRequiredService<AnthropicProvider>();
        var references = new GatewayReferences(call, "anthropic-managed-agent-session");
        var agent = segments[1];
        var environment = segments[2];
        var options = Options(protocol, request);
        var history = History(protocol, request);
        var token = Get(options, "session_reference");
        if (Present(token) && Text(token) is not { Length: > 0 }) throw new ContractException("Invalid Anthropic session reference.");
        var replay = FindSession(protocol, history);
        var handle = Text(token) ?? replay;
        if (handle is null && Present(Get(options, "session_id"))) throw new ContractException("Resume an Anthropic session using its protected session_reference, not the session ID.");
        if (Text(token) is { } explicitHandle && replay is not null && explicitHandle != replay)
            throw new ContractException("Conflicting Anthropic session references.");
        var events = InputEvents(protocol, history, options);
        if (events.Count == 0) throw new ContractException("Send a new message or resolve a pending Anthropic tool action.");

        if (handle is not null)
        {
            var reference = ReadReference(call, handle);
            var baselineCents = await ReadListCostCentsAsync(call, provider, reference.Id);
            return new Turn(call, provider, reference.Id, events, null, baselineCents);
        }
        if (events.Any(e => Str(e, "type") != "user.message"))
            throw new ContractException("An existing Anthropic session reference is required to return a tool result or confirmation.");

        var customTools = CustomTools(protocol, request);
        var instructions = Instructions(protocol, request, history);
        var config = new Dictionary<string, object?> { ["agent"] = agent, ["environment_id"] = environment };
        if (customTools.Count != 0 || instructions is not null)
        {
            var saved = await provider.GetManagedAgentAsync(agent, call.Headers, call.Ct);
            if (Str(saved, "id") != agent || Get(saved, "version") is not { ValueKind: JsonValueKind.Number } version || !version.TryGetInt32(out var pin) || pin < 1)
                throw new JsonException("Invalid Anthropic agent definition.");
            var overrides = new Dictionary<string, object?> { ["type"] = "agent_with_overrides", ["id"] = agent, ["version"] = pin };
            if (instructions is not null)
                overrides["system"] = Str(saved, "system") is { Length: > 0 } system ? $"{system}\n\n{instructions}" : instructions;
            if (customTools.Count != 0)
            {
                var tools = Items(saved, "tools").ToList();
                foreach (var tool in customTools)
                {
                    var existing = tools.FindIndex(t => Str(t, "type") == "custom" && Str(t, "name") == Str(tool, "name"));
                    if (existing < 0) tools.Add(tool);
                    else if (!JsonElement.DeepEquals(Get(tool, "input_schema"), Get(tools[existing], "input_schema")))
                        throw new ContractException($"Client tool '{Str(tool, "name")}' conflicts with a tool configured on the Anthropic agent.");
                }
                overrides["tools"] = tools;
            }
            config["agent"] = overrides;
        }
        foreach (var key in new[] { "title", "metadata", "budget" })
            if (Get(options, key) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value) config[key] = value;

        var session = await provider.CreateManagedAgentSessionAsync(Json(config), call.Headers, call.Ct);
        var id = Str(session, "id");
        if (!AnthropicProvider.IsManagedAgentId(id, "sesn_")) throw new JsonException("Anthropic did not return a session ID.");
        var referenceValue = references.Protect(new SessionReference(id!, call.NativeModel, workspace), historical: true);
        var activity = new ProviderTool("managed_" + id, SessionTool, Json(new { agent, environment_id = environment }),
            Json(new { session_id = id, agent_id = agent, environment_id = environment, session_reference = referenceValue, session = WithoutListCost(session) }), null);
        return new Turn(call, provider, id!, events, activity, baselineCents: 0m);
    }

    private static string? FindSession(Protocol protocol, JsonElement[] history)
    {
        IEnumerable<JsonElement> activities = protocol switch
        {
            Protocol.Responses => history.Where(i => Str(i, "type") == ToolItem),
            Protocol.Vercel => history.Where(Assistant).SelectMany(m => Items(m, "parts")).Where(i =>
                (Str(i, "type") == "dynamic-tool" && Str(i, "toolName") == SessionTool || Str(i, "type") == "tool-" + SessionTool)
                && Get(i, "providerExecuted").ValueKind == JsonValueKind.True && Str(i, "state") == "output-available"),
            Protocol.Messages => history.Where(Assistant).SelectMany(m => Items(m, "content")).Where(i => Str(i, "type") == ToolItem),
            _ => history.Where(Assistant).SelectMany(m => Items(m, ProviderToolsKey))
        };
        foreach (var item in activities.Reverse())
        {
            if (protocol != Protocol.Vercel && (Str(item, "name") != SessionTool || Get(item, "provider_executed").ValueKind != JsonValueKind.True)) continue;
            var fromOutput = Str(Get(item, "output"), "session_reference");
            var fromMetadata = protocol == Protocol.Vercel ? Str(Get(Get(item, "callProviderMetadata"), "anthropic"), "session_reference") : null;
            if (fromOutput is not null && fromMetadata is not null && fromOutput != fromMetadata)
                throw new ContractException("Conflicting Anthropic session references in tool output and metadata.");
            return (fromOutput ?? fromMetadata) is { Length: > 0 } reference ? reference
                : throw new ContractException("The Anthropic session tool result is missing its continuation reference.");
        }
        return null;
    }

    private static bool Assistant(JsonElement item) => Str(item, "role") == "assistant";
    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value, Web);
    private static JsonElement Get(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) ? value : default;
    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string? Str(JsonElement root, string name) => Text(Get(root, name));
    private static IEnumerable<JsonElement> Items(JsonElement root, string name) => Items(Get(root, name));
    private static IEnumerable<JsonElement> Items(JsonElement array) => array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : [];
    private static bool Present(JsonElement value) => value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
}
