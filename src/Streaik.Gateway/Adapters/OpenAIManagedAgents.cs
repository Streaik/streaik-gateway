using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.OpenAI;
using Streaik.Vercel.Models;
using Streaik.Vercel.Security;

namespace Streaik.Gateway;

// These payloads are OpenAI Agents resources/events, not a shared chat model.
internal static partial class OpenAIManagedAgents
{
    private const string SessionTool = "create_openai_agent_session";
    private const string ActivityType = "streaik_openai_agent_tool";
    internal const string OptionsKey = "streaik_openai_managed_agents";
    private const string ActivitiesKey = "streaik_openai_agent_tools";
    private sealed record SessionReference(string Id, string Model, string? Organization, string? Project);

    public static bool Matches(GatewayCall call) => call.ProviderId == OpenAIProvider.Id
        && (call.NativeModel == "agent" || call.NativeModel.StartsWith(OpenAIProvider.ManagedAgentPrefix, StringComparison.Ordinal));

    public static bool Matches(GatewayCall call, JsonElement options) => Matches(call)
        || call.ProviderId == OpenAIProvider.Id && (Present(Get(options, "agent")) || Present(Get(options, "session_reference")));

    public static bool MatchesVercel(GatewayCall call, ChatRequest request)
    {
        var options = request.ProviderMetadata?.GetValueOrDefault(OpenAIProvider.Id) ?? default;
        return Matches(call, Get(options, "managed_agents")) || call.ProviderId == OpenAIProvider.Id && Present(Get(options, "agent"));
    }

    private static SessionReference Scope(GatewayCall call) => new("", call.NativeModel,
        call.Headers.GetValueOrDefault(OpenAIProvider.OrganizationHeader), call.Headers.GetValueOrDefault(OpenAIProvider.ProjectHeader));

    private static SessionReference ReadReference(GatewayCall call, string token)
    {
        var reference = new GatewayReferences(call, "openai-managed-agent-session").Read<SessionReference>(token, historical: true);
        if (reference with { Id = "" } != Scope(call) || !Identifier(reference.Id))
            throw new ContractException("The OpenAI session reference does not match this model or credential scope.", 404);
        return reference;
    }

    private static async Task<bool> SubmitAsync(GatewayCall call, string token, Guid submissionId, string? text)
    {
        var reference = ReadReference(call, token);
        var provider = call.Context.RequestServices.GetRequiredService<OpenAIProvider>();
        var session = await provider.GetManagedAgentSessionAsync(reference.Id, call.Headers, call.Ct);
        if (Str(session, "id") != reference.Id) throw new JsonException("Invalid OpenAI session resource.");
        var status = Str(session, "status");
        if (status != "in_progress" && !(text is null && status == "requires_action")) return false;
        var input = text is null ? Json(new { type = "agent.session.input.cancel" })
            : Json(new { type = "agent.session.input.message", input = new[] { new { role = "user", content = new[] { new { type = "input_text", text } } } } });
        await provider.SubmitManagedAgentEventsAsync(reference.Id, Json(new { events = new[] { input } }), submissionId.ToString("N"), call.Headers, call.Ct);
        return true;
    }

    public static async Task RunVercelAsync(GatewayCall call, ChatRequest request)
    {
        var wire = Json(request);
        if (await ManagedAgentSteering.TrySubmitAsync(call, Options(Protocol.Vercel, wire), SubmitAsync)) return;
        var services = call.Context.RequestServices;
        var signer = services.GetService<ToolApprovalSigner>();
        var unavailable = signer is null && services.GetService<IServiceProviderIsService>()?.IsService(typeof(ToolApprovalSigner)) == true;
        if (unavailable) throw new ContractException("Tool approval signing is unavailable for this request.");
        try { signer?.ValidateIncoming(request.Messages); }
        catch (ToolApprovalSignatureException error) { throw new ContractException(error.Message); }

        var turn = await PrepareAsync(call, Protocol.Vercel, wire);
        await using var events = turn.Events.GetAsyncEnumerator(call.Ct);
        if (!await events.MoveNextAsync()) throw new JsonException("OpenAI did not return session events.");
        turn.ValidateFirst(events.Current);
        var parts = VercelAdapter.RequestClientToolApprovals(VercelParts(turn, events), unavailable, call.Ct);
        await call.WriteVercelStreamAsync(signer is null ? parts : signer.SignOutgoing(parts, call.Ct));
    }

    public static async Task RunAsync(GatewayCall call, Protocol protocol, JsonElement request, bool stream)
    {
        if (await ManagedAgentSteering.TrySubmitAsync(call, Options(protocol, request), SubmitAsync)) return;
        var turn = await PrepareAsync(call, protocol, request);
        await using var events = turn.Events.GetAsyncEnumerator(call.Ct);
        if (!await events.MoveNextAsync()) throw new JsonException("OpenAI did not return session events.");
        turn.ValidateFirst(events.Current);
        await WriteNativeAsync(turn, events, protocol, stream);
    }

    private static JsonElement Options(Protocol protocol, JsonElement request) => protocol == Protocol.Vercel
        ? Get(VercelOptions(request), "managed_agents") : Get(request, OptionsKey);

    private static JsonElement VercelOptions(JsonElement request) => Get(Get(request, "providerMetadata"), OpenAIProvider.Id);

    private static JsonElement ConfiguredField(Protocol protocol, JsonElement request, JsonElement options, string name)
    {
        var field = Get(options, name);
        return field.ValueKind == JsonValueKind.Undefined && protocol == Protocol.Vercel ? Get(VercelOptions(request), name) : field;
    }

    private static async Task<Turn> PrepareAsync(GatewayCall call, Protocol protocol, JsonElement request)
    {
        var agent = call.NativeModel.StartsWith(OpenAIProvider.ManagedAgentPrefix, StringComparison.Ordinal)
            ? call.NativeModel[OpenAIProvider.ManagedAgentPrefix.Length..] : null;
        if (agent is not null && !Identifier(agent))
            throw new ContractException("Use an OpenAI agent model ID of the form openai/agent/{agent_id}.");
        var provider = call.Context.RequestServices.GetRequiredService<OpenAIProvider>();
        var references = new GatewayReferences(call, "openai-managed-agent-session");
        var scope = Scope(call);
        var options = Options(protocol, request);
        if (Present(options) && options.ValueKind != JsonValueKind.Object) throw new ContractException("OpenAI managed-agent options must be an object.");
        var configured = ConfiguredField(protocol, request, options, "agent");
        if (Present(configured) && configured.ValueKind != JsonValueKind.Object)
            throw new ContractException("OpenAI agent configuration must be an object.");
        var history = History(protocol, request);
        var explicitToken = Get(options, "session_reference");
        var fromHistory = FindSession(protocol, history);
        if (Present(explicitToken) && Text(explicitToken) is not { Length: > 0 }) throw new ContractException("Invalid OpenAI session reference.");
        if (Text(explicitToken) is { } direct && fromHistory is not null && direct != fromHistory)
            throw new ContractException("Conflicting OpenAI session references.");
        var token = Text(explicitToken) ?? fromHistory;
        if (Present(Get(options, "session_id"))) throw new ContractException("Resume using a protected OpenAI session_reference, not a raw session ID.");
        var reference = token is null ? null : ReadReference(call, token);

        var (messages, results) = Frontier(protocol, history);
        if (messages.Count == 0 && results.Count == 0)
            throw new ContractException("Send a new message or resolve a pending OpenAI agent action.");
        if (reference is null)
        {
            if (results.Count != 0) throw new ContractException("An OpenAI session reference is required to return a tool result.");
            if (agent is null && configured.ValueKind != JsonValueKind.Object)
                throw new ContractException("Provide an inline OpenAI agent configuration or use openai/agent/{agent_id}.");
            var body = await CreateBodyAsync(provider, call, protocol, request, options, history, agent, configured, messages);
            return new Turn(call, agent, null, id => references.Protect(scope with { Id = id }, historical: true),
                provider.CreateManagedAgentSessionAsync(body, call.Headers, call.Ct), null, []);
        }

        var session = await provider.GetManagedAgentSessionAsync(reference.Id, call.Headers, call.Ct);
        if (Str(session, "id") != reference.Id) throw new JsonException("Invalid OpenAI session resource.");
        var state = Str(session, "status");
        if (state is not ("idle" or "requires_action"))
            throw new ContractException("The OpenAI agent session is not ready for input.", 409);
        if (results.Count != 0 && state != "requires_action" || results.Count == 0 && state == "requires_action")
            throw new ContractException("Resolve the current OpenAI agent actions before starting another turn.", 409);
        if (messages.Count != 0 && results.Count != 0)
            throw new ContractException("Send agent action results separately from new user messages.");
        var actions = Items(session, "required_actions").ToArray();
        // UI messages can span several tool rounds. Do not resend a result
        // from an earlier round just because it is in the same message.
        if (protocol == Protocol.Vercel && results.Count > 0)
        {
            var pending = actions.Select(ActionCallId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            results.RemoveAll(result => !pending.Contains(result.Id));
            if (results.Count == 0) throw new ContractException("The OpenAI agent action is no longer pending.", 409);
        }
        var events = BuildResultEvents(results, actions);
        if (messages.Count > 0) events.Add(Json(new { type = "agent.session.input.message", input = messages }));
        var turnId = results.Count == 0 ? null : Str(actions.First(a => ActionCallId(a) == results[0].Id), "turn_id");
        var key = Str(options, "idempotency_key") ?? Guid.NewGuid().ToString("N");
        if (!Identifier(key)) throw new ContractException("Invalid OpenAI agent idempotency_key.");
        return new Turn(call, agent, reference.Id, null,
            provider.ContinueManagedAgentSessionAsync(reference.Id, Json(new { events }), key, call.Headers, call.Ct),
            turnId, results.Select(r => r.Id).ToHashSet(StringComparer.Ordinal));
    }

    private static string? FindSession(Protocol protocol, JsonElement[] history)
    {
        var items = protocol switch
        {
            Protocol.Vercel => history.Where(Assistant).SelectMany(m => Items(m, "parts")).Where(i =>
                (Str(i, "type") == "dynamic-tool" && Str(i, "toolName") == SessionTool || Str(i, "type") == "tool-" + SessionTool)
                && True(i, "providerExecuted") && Str(i, "state") == "output-available"),
            Protocol.Responses => history.Where(IsSessionActivity),
            Protocol.Messages => history.Where(Assistant).SelectMany(m => Items(m, "content")).Where(IsSessionActivity),
            _ => history.Where(Assistant).SelectMany(m => Items(m, ActivitiesKey)).Where(IsSessionActivity)
        };
        return items.LastOrDefault() is { ValueKind: JsonValueKind.Object } item
            ? Str(Get(item, "output"), "session_reference") is { Length: > 0 } token ? token
                : throw new ContractException("OpenAI session activity is missing its continuation reference.")
            : null;
    }

    private static bool IsSessionActivity(JsonElement value) => Str(value, "type") == ActivityType
        && Str(value, "name") == SessionTool && True(value, "provider_executed");

    private sealed class Turn(GatewayCall call, string? agent, string? sessionId, Func<string, string>? protect,
        IAsyncEnumerable<JsonElement> events, string? resumeTurn, HashSet<string> submitted)
    {
        public GatewayCall Call { get; } = call;
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public long Created { get; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        public IAsyncEnumerable<JsonElement> Events { get; } = events;
        public string? SessionId { get; private set; } = sessionId;
        public string? TurnId { get; private set; } = resumeTurn;
        public JsonElement Usage { get; private set; }
        public string? Status { get; private set; }
        public string? ErrorCode { get; private set; }
        public JsonElement[] Actions { get; private set; } = [];

        public void ValidateFirst(JsonElement first)
        {
            if (protect is not null && Str(first, "type") != "error"
                && (Str(first, "type") != "agent.session.created" || !Identifier(Str(Get(first, "session"), "id"))))
                throw new JsonException("OpenAI did not return a managed session ID.");
        }

        public object SessionInput => agent is null ? new { model = Call.NativeModel } : new { agent_id = agent };
        public object? SessionOutput(JsonElement item)
        {
            if (protect is null || Str(item, "type") != "agent.session.created" || SessionId is null) return null;
            // The raw metadata map is safe to copy; the session's environment and tools
            // can include runtime configuration and must not be copied into history.
            var session = Get(item, "session");
            var environment = Get(session, "environment");
            return new { session_id = SessionId, agent_id = agent ?? Str(Get(session, "agent"), "id"), environment_id = Str(environment, "id"),
                session_reference = protect(SessionId), metadata = Get(session, "metadata") is { ValueKind: JsonValueKind.Object } metadata ? metadata : (JsonElement?)null };
        }

        public async IAsyncEnumerable<JsonElement> ReadAsync(IAsyncEnumerator<JsonElement> iterator)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                var item = iterator.Current;
                if (Str(item, "event_id") is { } eid && !seen.Add(eid)) continue;
                var kind = Str(item, "type");
                var session = Get(item, "session");
                var id = Str(item, "session_id") ?? Str(session, "id");
                if (SessionId is not null && id != SessionId) continue;
                var turn = Get(item, "turn");
                var eventTurn = Str(item, "turn_id") ?? Str(turn, "id");
                switch (kind)
                {
                    case "agent.session.created" when SessionId is null && Identifier(id):
                        SessionId = id;
                        yield return item;
                        break;
                    case "agent.session.turn.created" or "agent.session.turn.in_progress":
                        if (Str(turn, "subagent_id") is null && Identifier(eventTurn) && (TurnId is null || TurnId == eventTurn))
                            TurnId = eventTurn;
                        break;
                    case "agent.session.requires_action":
                        var actions = Items(session, "required_actions").ToArray();
                        if (TurnId is null || !actions.Any(a => Str(a, "turn_id") == TurnId || Str(a, "type") == "environment_connection")
                            || actions.Any(a => ActionCallId(a) is { } actionId && submitted.Contains(actionId))) break;
                        Actions = actions;
                        Status = "requires_action";
                        yield break;
                    case "agent.session.turn.completed" or "agent.session.turn.failed" or "agent.session.turn.cancelled"
                        when TurnId is not null && eventTurn == TurnId && Str(turn, "subagent_id") is null:
                        Usage = Get(item, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage : Get(turn, "usage");
                        Status = kind["agent.session.turn.".Length..];
                        ErrorCode = Str(Get(turn, "error"), "code");
                        yield break;
                    case "agent.session.budget_reached" or "agent.session.failed" or "agent.session.environment.failed" or "error":
                        Status = kind == "agent.session.budget_reached" ? "incomplete" : "failed";
                        ErrorCode = kind == "agent.session.budget_reached" ? "session_budget_exceeded" : Str(Get(item, "error"), "code");
                        yield break;
                    default:
                        if (eventTurn is not null && eventTurn == TurnId && kind?.StartsWith("agent.session.turn.", StringComparison.Ordinal) == true)
                            yield return item;
                        break;
                }
            } while (await iterator.MoveNextAsync());
            Status = "failed";
            ErrorCode = "stream_interrupted";
        }
    }

    private static bool Identifier(string? value) => OpenAIProvider.IsManagedAgentIdentifier(value);
    private static bool Assistant(JsonElement item) => Str(item, "role") == "assistant";
    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
    private static JsonElement Get(JsonElement root, string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) ? value : default;
    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string? Str(JsonElement root, string name) => Text(Get(root, name));
    private static IEnumerable<JsonElement> Items(JsonElement root, string name) => Items(Get(root, name));
    private static IEnumerable<JsonElement> Items(JsonElement array) => array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : [];
    private static bool True(JsonElement root, string name) => Get(root, name).ValueKind == JsonValueKind.True;
    private static bool Present(JsonElement value) => value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
}
