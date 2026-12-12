using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway;

internal static partial class MoonshotAgents
{
    private const string SessionTool = "kimi_agent_session";
    private const string ToolItem = "streaik_moonshot_tool";
    private const string ChatTools = "streaik_moonshot_tools";
    private const string ActionPrefix = "kimi_action_";
    private const string SessionPurpose = "kimi-hosted-agent-session";
    private const string RetryPurpose = "kimi-hosted-agent-retry";
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;

    private sealed record SessionReference(string Id, string Agent, string Environment);
    private sealed record RetryCheckpoint(SessionReference Session, string RequestHash, string SubmissionKey);
    private sealed record ActionReference(string Session, string Id, string Kind);
    private sealed record ActionReply(string Id, string Kind, JsonElement Data);
    private sealed record Tool(string Id, string Name, JsonElement Input, JsonElement Event, JsonElement? Output = null,
        string? Action = null, bool Client = false);

    internal static bool Matches(GatewayCall call) => call.ProviderId == MoonshotProvider.Id
        && call.NativeModel.StartsWith(MoonshotProvider.AgentPrefix, StringComparison.Ordinal);

    internal static async Task RunAsync(GatewayCall call, Protocol protocol, JsonElement request, bool stream)
    {
        try { if (await ManagedAgentSteering.TrySubmitAsync(call, Options(protocol, request), SubmitControlAsync)) return; }
        catch (UpstreamHttpException error) when (error.Retry is { ShouldRetry: true })
        { throw new GatewayRetryException(error, new(false, "active_turn_control"), diagnostic: "Kimi did not accept the active-turn control request. Check the session state."); }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(call.Ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            var headers = call.Context.Request.Headers[GatewayRetryHeaders.Checkpoint];
            if (headers.Count > 1) throw new ContractException("Invalid Kimi retry token.");
            var retryHeader = headers.Count == 1 ? headers[0] : null;
            GatewayReferences? retryReferences = retryHeader is null ? null : new(call, RetryPurpose);
            var requestHash = retryReferences is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{protocol}\n{call.Model}\n{request.GetRawText()}")));
            var checkpoint = retryHeader is null or "1" ? null : retryReferences!.Read<RetryCheckpoint>(retryHeader);
            if (checkpoint is not null && checkpoint.RequestHash != requestHash)
                throw new ContractException("The Kimi retry token does not match this request.", 409);

            Prepared prepared;
            try { prepared = await PrepareAsync(call, protocol, request, checkpoint, deadline.Token); }
            catch (UpstreamHttpException error) when (retryHeader is not null && error.Retry is { ShouldRetry: true } retry)
            { throw new GatewayRetryException(error, retry, retryHeader); }
            await using var frames = new Turn(prepared, call, stream, deadline.Token);
            try
            {
                await frames.OpenAsync(); // Consume the tail cursor before sending any input.
                await frames.SubmitAsync();
            }
            catch (UpstreamHttpException error) when (error.Retry is { ShouldRetry: true } retry)
            {
                if (prepared.SubmissionKey is not { } key)
                {
                    if (retryHeader is null) throw;
                    throw new GatewayRetryException(error, retry, retryHeader);
                }
                // The session already exists. A plain repeat would allocate another session.
                if (retryReferences is null)
                    throw new GatewayRetryException(error, new(false, "retry_requires_checkpoint"));
                var token = checkpoint is not null ? retryHeader : retryReferences.Protect(new RetryCheckpoint(prepared.Session, requestHash!, key));
                throw new GatewayRetryException(error, retry, token);
            }

            if (protocol == Protocol.Vercel) await call.WriteVercelStreamAsync(VercelParts(frames));
            else await WriteNativeAsync(frames, protocol, stream, Get(Get(request, "stream_options"), "include_usage").ValueKind == JsonValueKind.True);
        }
        catch (OperationCanceledException) when (!call.Ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new ContractException("Timed out waiting for the Kimi agent turn. Check the session before retrying.", 504); }
    }

    private sealed record Prepared(MoonshotProvider Provider, SessionReference Session, string Token, GatewayReferences ActionReferences,
        JsonElement Message, IReadOnlyList<ActionReply> Actions, TokenUsage? Baseline, bool PriorRunning = false, string? SubmissionKey = null);

    private static async Task<bool> SubmitControlAsync(GatewayCall call, string token, Guid submissionId, string? text)
    {
        var session = new GatewayReferences(call, SessionPurpose).Read<SessionReference>(token, historical: true);
        if (session.Agent != call.NativeModel[MoonshotProvider.AgentPrefix.Length..])
            throw new ContractException("The Kimi session reference does not match the requested agent.", 404);
        var provider = call.Context.RequestServices.GetRequiredService<MoonshotProvider>();
        // Never delay an active-turn control write past the state check. Unlike ordinary turn input,
        // a delayed steer could land in another turn, and a delayed interrupt could stop it.
        var existing = await provider.GetSessionAsync(session.Id, call.Ct);
        CheckSession(existing, session);
        if (Str(existing, "status") != "running" || Get(existing, "interrupted").ValueKind == JsonValueKind.True
            || Get(existing, "stopping").ValueKind == JsonValueKind.True) return false;
        var epoch = Str(existing, "control_epoch");
        if (text is null && string.IsNullOrEmpty(epoch)) return false;
        var body = text is null
            ? Json(new { events = new[] { new { type = "user.interrupt", data = new { expected_control_epoch = epoch } } } })
            : Json(new { type = "steer", events = new[] { TextMessage(text) } });
        var target = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session.Id)));
        var key = $"streaik-{(text is null ? "interrupt" : "steer")}-{target}-{submissionId:N}";
        await provider.SendEventsAsync(session.Id, body, call.Ct, submissionKey: key);
        return true; // Accepted into Kimi's queue, not necessarily consumed by the running turn yet.
    }

    private static JsonElement TextMessage(string text) => Json(new { type = "user.message", data = new { content = new[] { new { type = "text", text } } } });

    private static async Task<Prepared> PrepareAsync(GatewayCall call, Protocol protocol, JsonElement request, RetryCheckpoint? checkpoint, CancellationToken ct)
    {
        var agent = call.NativeModel[MoonshotProvider.AgentPrefix.Length..];
        if (string.IsNullOrWhiteSpace(agent)) throw new ContractException("Select a Kimi agent model from the model list.");
        var options = Options(protocol, request);
        if (Get(options, "session_id").ValueKind != JsonValueKind.Undefined)
            throw new ContractException("Use a protected session_reference, not a Kimi session ID.");
        var environment = OptionalString(options, "environment_id", 128);
        var explicitToken = OptionalString(options, "session_reference", 8192);
        var history = History(protocol, request);
        var (replayed, boundary) = FindReference(protocol, history);
        if (explicitToken is not null && replayed is not null && explicitToken != replayed)
            throw new ContractException("Conflicting Kimi session references.");
        var provider = call.Context.RequestServices.GetRequiredService<MoonshotProvider>();
        var references = new GatewayReferences(call, SessionPurpose);
        var actionReferences = new GatewayReferences(call, "kimi-hosted-agent-action");
        var token = explicitToken ?? replayed;
        var session = token is null ? null : references.Read<SessionReference>(token, historical: true);
        if (checkpoint is not null)
        {
            if (session is not null) throw new ContractException("The Kimi retry token conflicts with the session reference.", 409);
            session = checkpoint.Session;
            token = references.Protect(session, historical: true);
        }
        if (session is not null && (session.Agent != agent || environment is not null && session.Environment != environment))
            throw new ContractException("The Kimi session reference does not match the requested agent or environment.", 404);
        var actions = ReadActions(options, session, actionReferences);
        var replayActions = ReadProtocolActions(protocol, history, boundary, session, actionReferences);
        if (actions.Count > 0 && replayActions.Count > 0)
            throw new ContractException("Send Kimi replies in provider options or protocol history, not both.");
        if (actions.Count == 0) actions = replayActions;
        if (actions.Count == 0 && Items(Get(request, "tools")).Any())
            throw new ContractException("Configure client tools on the Kimi agent and reply through hosted_agents.actions.", 422);
        if (Get(request, "response_format").ValueKind is JsonValueKind.Object || Get(Get(request, "text"), "format").ValueKind == JsonValueKind.Object
            || Get(Get(request, "output_config"), "format").ValueKind == JsonValueKind.Object)
            throw new ContractException("Kimi Hosted Agents do not support gateway structured output.", 422);
        var message = actions.Count == 0 ? Input(protocol, history, boundary) : default;
        if (session is not null)
        {
            var existing = await provider.GetSessionAsync(session.Id, ct);
            CheckSession(existing, session);
            var status = Str(existing, "status");
            if (status != "idle" && (checkpoint is not null || actions.Count > 0 || status != "running"))
                throw new ContractException("The Kimi session cannot accept this turn in its current state.", 409);
            // Kimi can queue a normal follow-up even if the previous stream went away.
            // Do not surface other output while waiting for our own input to be consumed.
            return new(provider, session, token!, actionReferences, message, actions, Usage(Get(existing, "usage")), status == "running", checkpoint?.SubmissionKey);
        }

        environment = await ChooseEnvironmentAsync(provider, environment, ct);
        var body = new Dictionary<string, object> { ["agent_id"] = agent, ["environment_id"] = environment };
        foreach (var field in new[] { "agent_version", "title", "metadata" })
            if (Get(options, field) is { ValueKind: not JsonValueKind.Undefined } value) body[field] = value;
        var created = await provider.CreateSessionAsync(Json(body), ct);
        session = new(Str(created, "id") ?? "", agent, environment);
        CheckSession(created, session);
        return new(provider, session, references.Protect(session, historical: true), actionReferences, message, actions, new(0, 0, 0, 0, 0),
            SubmissionKey: Guid.NewGuid().ToString("N"));
    }

    private static async Task<string> ChooseEnvironmentAsync(MoonshotProvider provider, string? requested, CancellationToken ct)
    {
        if (requested is not null)
        {
            if (requested is "." or "..") throw new ContractException("Invalid Kimi environment_id.");
            var target = await provider.GetEnvironmentAsync(requested, ct);
            if (Str(target, "id") != requested || Str(Get(target, "config"), "type") != "cloud" || Str(target, "archived_at") is not null)
                throw new ContractException("The Kimi environment override must identify a visible, active cloud environment.", 422);
            // Kimi pins the newest ready version; a newer build may still be in progress.
            return requested;
        }
        var ready = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var candidate in provider.OfficialEnvironmentsAsync(ct))
        {
            if (Str(candidate, "scope") == "official" && Str(candidate, "archived_at") is null
                && Str(candidate, "build_status") == "ready" && Str(Get(candidate, "config"), "type") == "cloud"
                && Str(candidate, "id") is { Length: > 0 } id) ready.Add(id);
            if (ready.Count > 1) break;
        }
        return ready.Count == 1 ? ready.Single() : throw new ContractException(ready.Count == 0
            ? "No ready official Kimi cloud environment was found. Supply an environment_id in Moonshot hosted_agents options."
            : "More than one ready official Kimi cloud environment was found. Supply an environment_id in Moonshot hosted_agents options.", 422);
    }

    private static void CheckSession(JsonElement value, SessionReference reference)
    {
        if (reference.Id is "" or "." or ".." || Str(value, "id") != reference.Id
            || Str(value, "agent_id") != reference.Agent || Str(value, "environment_id") != reference.Environment)
            throw new JsonException("Kimi returned an unexpected session identity.");
    }

    private static JsonElement Options(Protocol protocol, JsonElement request)
    {
        var provider = protocol == Protocol.Vercel ? Get(Get(request, "providerMetadata"), MoonshotProvider.Id) : Get(request, MoonshotProvider.Id);
        if (provider.ValueKind == JsonValueKind.Undefined && protocol != Protocol.Vercel)
            provider = Get(Get(request, "provider_options"), MoonshotProvider.Id);
        var options = Get(provider, "hosted_agents");
        if (options.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw new ContractException("Moonshot hosted_agents options must be an object.");
        return options;
    }

    private static JsonElement[] History(Protocol protocol, JsonElement request)
    {
        var input = Get(request, protocol == Protocol.Responses ? "input" : "messages");
        return protocol == Protocol.Responses && Text(input) is { } text ? [Json(new { role = "user", content = text })] : [.. Items(input)];
    }

    private static (string? Token, int Index) FindReference(Protocol protocol, JsonElement[] history)
    {
        for (var i = history.Length - 1; i >= 0; i--)
        {
            var item = history[i];
            var candidates = protocol switch
            {
                Protocol.Responses => new[] { item },
                _ when Str(item, "role") != "assistant" => [],
                Protocol.Chat => Items(Get(item, ChatTools)),
                Protocol.Messages => Items(Get(item, "content")),
                _ => Items(Get(item, "parts"))
            };
            var results = candidates.Where(part => protocol == Protocol.Vercel
                ? Get(part, "providerExecuted").ValueKind == JsonValueKind.True && Str(part, "state") == "output-available"
                    && (Str(part, "type") == "tool-" + SessionTool || Str(part, "type") == "dynamic-tool" && Str(part, "toolName") == SessionTool)
                : Str(part, "type") == ToolItem && Str(part, "name") == SessionTool && Get(part, "provider_executed").ValueKind == JsonValueKind.True)
                .Select(part => Str(Get(part, "output"), "session_reference") ?? throw new ContractException("Missing Kimi session reference in tool output."))
                .Distinct(StringComparer.Ordinal).ToArray();
            if (results.Length > 1) throw new ContractException("Conflicting Kimi session references in tool output.");
            if (results.Length == 1) return (results[0], i);
        }
        return (null, -1);
    }

    private static JsonElement Input(Protocol protocol, JsonElement[] history, int boundary)
    {
        var message = history.Skip(boundary + 1).LastOrDefault(item => Str(item, "role") == "user");
        if (message.ValueKind == JsonValueKind.Undefined) throw new ContractException("Send a new user message or an explicit Kimi tool reply.");
        var content = Get(message, protocol == Protocol.Vercel ? "parts" : "content");
        var parts = new List<JsonElement>();
        if (Text(content) is { } text) parts.Add(TextBlock(text));
        else if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
            {
                if (Str(part, "type") is "text" or "input_text" && Str(part, "text") is { } value) parts.Add(TextBlock(value));
                else throw new ContractException("This Kimi agent route accepts text user messages. Send tool replies through hosted_agents.actions.", 422);
            }
        }
        if (parts.Count == 0) throw new ContractException("A Kimi Agent turn requires a user message with text.");
        return Json(new { type = "user.message", data = new { content = parts } });
    }

    private static List<ActionReply> ReadActions(JsonElement options, SessionReference? session, GatewayReferences references)
    {
        var value = Get(options, "actions");
        if (value.ValueKind == JsonValueKind.Undefined) return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 50 || session is null)
            throw new ContractException("Kimi tool replies require a session reference and a nonempty actions array.");
        var result = new List<ActionReply>();
        foreach (var item in value.EnumerateArray())
        {
            var token = OptionalString(item, "action_reference", 8192) ?? throw new ContractException("A Kimi action_reference is required.");
            var action = references.Read<ActionReference>(token);
            if (action.Session != session.Id || result.Any(reply => reply.Id == action.Id))
                throw new ContractException("Invalid or duplicate Kimi action for this session.");
            if (action.Kind == "user.tool_confirmation")
            {
                var decision = Str(item, "result");
                if (decision is not ("allow" or "deny")) throw new ContractException("An explicit allow or deny is required for this Kimi tool.");
                var payload = new Dictionary<string, object> { ["event_id"] = action.Id, ["result"] = decision };
                if (OptionalString(item, "deny_message", 10000) is { } reason)
                {
                    if (decision != "deny") throw new ContractException("Only a denial can include deny_message.");
                    payload["deny_message"] = reason;
                }
                result.Add(new(action.Id, action.Kind, Json(payload)));
            }
            else if (action.Kind == "user.custom_tool_result")
            {
                var content = Get(item, "content");
                var blocks = Text(content) is { } text ? new[] { TextBlock(text) } : Items(content).ToArray();
                if (content.ValueKind is not (JsonValueKind.String or JsonValueKind.Array) || blocks.Any(block => Str(block, "type") != "text" || Str(block, "text") is null))
                    throw new ContractException("A Kimi custom tool reply requires text content or an array of text blocks.");
                var error = Get(item, "is_error").ValueKind;
                if (error is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False)) throw new ContractException("is_error must be a boolean.");
                result.Add(new(action.Id, action.Kind, Json(new { event_id = action.Id, content = blocks.Select(b => TextBlock(Str(b, "text")!)), is_error = error == JsonValueKind.True })));
            }
            else throw new ContractException("Unknown Kimi tool reply.");
        }
        if (result.Select(reply => reply.Kind).Distinct().Count() != 1)
            throw new ContractException("Submit Kimi confirmations and custom tool results as separate requests.");
        return result;
    }

    private static List<ActionReply> ReadProtocolActions(Protocol protocol, JsonElement[] history, int boundary,
        SessionReference? session, GatewayReferences references)
    {
        var result = new List<ActionReply>();
        var latest = history.Skip(protocol == Protocol.Vercel && boundary >= 0 ? boundary : boundary + 1).ToArray();
        foreach (var message in latest)
        {
            if (protocol == Protocol.Responses && Str(message, "type") == "function_call_output")
                Custom(Str(message, "call_id"), Get(message, "output"));
            else if (protocol == Protocol.Chat && Str(message, "role") == "tool")
                Custom(Str(message, "tool_call_id"), Get(message, "content"));
            else if (protocol == Protocol.Messages && Str(message, "role") == "user")
            {
                foreach (var block in Items(Get(message, "content")).Where(block => Str(block, "type") == "tool_result"))
                    Custom(Str(block, "tool_use_id"), Get(block, "content"), Get(block, "is_error").ValueKind == JsonValueKind.True);
            }
            else if (protocol == Protocol.Vercel && Str(message, "role") == "assistant")
            {
                foreach (var part in Items(Get(message, "parts")))
                {
                    var state = Str(part, "state");
                    if (state is "output-available" or "output-error" && Get(part, "providerExecuted").ValueKind != JsonValueKind.True)
                        Custom(Str(part, "toolCallId"), Get(part, state == "output-error" ? "errorText" : "output"), state == "output-error");
                    if (state != "approval-responded") continue;
                    var approval = Get(part, "approval");
                    if (Str(approval, "id") is not { } approvalId || !approvalId.StartsWith(ActionPrefix, StringComparison.Ordinal)) continue;
                    var action = Verify(approvalId, "user.tool_confirmation");
                    if (Str(part, "toolCallId") != "kimi_" + action.Id) throw new ContractException("The Kimi approval does not match its tool call.");
                    var approved = Get(approval, "approved").ValueKind;
                    if (approved is not (JsonValueKind.True or JsonValueKind.False) || Get(approval, "isAutomatic").ValueKind == JsonValueKind.True)
                        throw new ContractException("An explicit allow or deny is required for this Kimi tool.");
                    var data = new Dictionary<string, object> { ["event_id"] = action.Id, ["result"] = approved == JsonValueKind.True ? "allow" : "deny" };
                    if (approved == JsonValueKind.False && OptionalString(approval, "reason", 10000) is { } reason) data["deny_message"] = reason;
                    result.Add(new(action.Id, action.Kind, Json(data)));
                }
            }
        }
        if (result.Select(reply => reply.Kind).Distinct().Count() > 1)
            throw new ContractException("Submit Kimi confirmations and custom tool results as separate requests.");
        return result;

        ActionReference Verify(string id, string kind)
        {
            var action = references.Read<ActionReference>(id[ActionPrefix.Length..]);
            if (session is null || action.Session != session.Id || action.Kind != kind || result.Count >= 50 || result.Any(reply => reply.Id == action.Id))
                throw new ContractException("Invalid or duplicate Kimi action for this session.");
            return action;
        }

        void Custom(string? id, JsonElement output, bool failed = false)
        {
            if (id?.StartsWith(ActionPrefix, StringComparison.Ordinal) != true) return;
            var action = Verify(id, "user.custom_tool_result");
            var parts = Text(output) is { } text ? new[] { TextBlock(text) }
                : output.ValueKind == JsonValueKind.Array && Items(output).All(p => Str(p, "type") is "text" or "input_text" && Str(p, "text") is not null)
                    ? Items(output).Select(p => TextBlock(Str(p, "text")!)).ToArray()
                    : output.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? [] : [TextBlock(output.GetRawText())];
            result.Add(new(action.Id, action.Kind, Json(new { event_id = action.Id, content = parts, is_error = failed })));
        }
    }

    private static JsonElement TextBlock(string text) => Json(new { type = "text", text });
    private static JsonElement Json<T>(T data) => JsonSerializer.SerializeToElement(data, Web);
    private static JsonElement Get(JsonElement data, string key) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement data) => data.ValueKind == JsonValueKind.String ? data.GetString() : null;
    private static string? Str(JsonElement data, string key) => Text(Get(data, key));
    private static IEnumerable<JsonElement> Items(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    private static string? OptionalString(JsonElement options, string key, int max)
    {
        var value = Get(options, key);
        if (value.ValueKind == JsonValueKind.Undefined) return null;
        var text = Text(value);
        return !string.IsNullOrWhiteSpace(text) && text.Length <= max ? text : throw new ContractException($"Invalid Kimi {key}.");
    }
}
