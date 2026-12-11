using System.Text.Json;
using Streaik.Providers;
using Streaik.Providers.OpenAI;

namespace Streaik.Gateway;

internal static partial class OpenAIManagedAgents
{
    private const string InputTool = EchoProvider.InputRequiredTool;
    private const string InputCallPrefix = "call_openai_agent_input_";
    private sealed record Result(string Id, JsonElement Output, bool Error);

    private static JsonElement[] History(Protocol protocol, JsonElement request)
    {
        if (protocol != Protocol.Responses) return Items(request, "messages").ToArray();
        var input = Get(request, "input");
        return Text(input) is { } text ? [Json(new { role = "user", content = text })] : Items(input).ToArray();
    }

    private static (List<JsonElement> Messages, List<Result> Results) Frontier(Protocol protocol, JsonElement[] history)
    {
        List<JsonElement> messages = [];
        List<Result> results = [];
        if (history.Length == 0) return (messages, results);
        var last = history[^1];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void AddResult(string? id, JsonElement output, bool error)
        {
            if (!(Identifier(id) || id?.StartsWith(InputCallPrefix, StringComparison.Ordinal) == true && Identifier(id[InputCallPrefix.Length..])) || !ids.Add(id!))
                throw new ContractException("Invalid or duplicate OpenAI agent tool result ID.");
            results.Add(new(id!, output, error));
        }
        bool IsResult(JsonElement item) => protocol == Protocol.Responses && Str(item, "type") == "function_call_output"
            || protocol == Protocol.Chat && Str(item, "role") == "tool";

        if (IsResult(last))
        {
            foreach (var item in history.Reverse().TakeWhile(IsResult).Reverse())
                AddResult(Str(item, protocol == Protocol.Responses ? "call_id" : "tool_call_id"),
                    Get(item, protocol == Protocol.Responses ? "output" : "content"), True(item, "is_error"));
        }
        else if (protocol == Protocol.Vercel && Assistant(last))
        {
            foreach (var part in Items(last, "parts"))
            {
                var kind = Str(part, "type");
                if (kind?.StartsWith("tool-", StringComparison.Ordinal) != true && kind != "dynamic-tool") continue;
                if (True(part, "providerExecuted") || True(part, "preliminary")) continue;
                var state = Str(part, "state");
                if (state == "output-available") AddResult(Str(part, "toolCallId"), Get(part, "output"), false);
                else if (state is "output-error" or "output-denied" || state == "approval-responded" && Get(Get(part, "approval"), "approved").ValueKind == JsonValueKind.False)
                    AddResult(Str(part, "toolCallId"), Get(part, "errorText"), true);
            }
        }
        else if (Str(last, "role") == "user")
        {
            var content = Get(last, protocol == Protocol.Vercel ? "parts" : "content");
            var blocks = new List<JsonElement>();
            if (Text(content) is { Length: > 0 } text) blocks.Add(Json(new { type = "input_text", text }));
            foreach (var part in Items(content))
            {
                if (protocol == Protocol.Messages && Str(part, "type") == "tool_result")
                    AddResult(Str(part, "tool_use_id"), Get(part, "content"), True(part, "is_error"));
                else if (InputBlock(protocol, part) is { } block) blocks.Add(block);
            }
            if (blocks.Count != 0) messages.Add(Json(new { type = "message", role = "user", content = blocks }));
        }
        return (messages, results);
    }

    private static JsonElement? InputBlock(Protocol protocol, JsonElement part)
    {
        var kind = Str(part, "type");
        if (kind is "text" or "input_text" && Str(part, "text") is { } text) return Json(new { type = "input_text", text });
        if (protocol == Protocol.Vercel && (kind == "step-start" || kind?.StartsWith("data-", StringComparison.Ordinal) == true)) return null;
        var source = Get(part, "source");
        var url = (protocol, kind) switch
        {
            (Protocol.Responses, "input_image") => Str(part, "image_url"),
            (Protocol.Chat, "image_url") => Str(Get(part, "image_url"), "url"),
            (Protocol.Vercel, "file") when Str(part, "mediaType")?.StartsWith("image/", StringComparison.Ordinal) == true => Str(part, "url"),
            (Protocol.Messages, "image") when Str(source, "type") == "url" => Str(source, "url"),
            (Protocol.Messages, "image") when Str(source, "type") == "base64" && Str(source, "media_type") is { } mime && Str(source, "data") is { } b64
                => $"data:{mime};base64,{b64}",
            _ => null
        };
        if (url?.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) == true
            || Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return Json(new { type = "input_image", image_url = url });
        throw new ContractException("OpenAI Agents input supports text and image URLs or data URLs.", 422);
    }

    private static async Task<JsonElement> CreateBodyAsync(OpenAIProvider provider, GatewayCall call, Protocol protocol, JsonElement request,
        JsonElement options, JsonElement[] history, string? agentId, JsonElement configured, List<JsonElement> messages)
    {
        var body = new Dictionary<string, object?> { ["stream"] = true, ["input"] = messages };
        if (agentId is not null) body["agent_id"] = agentId;
        var environment = ConfiguredField(protocol, request, options, "environment");
        if (Present(environment) && Str(environment, "type") is not ("none" or "openai_hosted"))
            throw new ContractException("OpenAI agents require environment.type none or openai_hosted; Streaik does not run an executor.", 422);
        body["environment"] = Present(environment) ? environment : Json(new { type = "none" });
        foreach (var name in new[] { "metadata", "spend_control", "prompt_cache_options" })
            if (Present(Get(options, name))) body[name] = Get(options, name);
        if (!body.ContainsKey("metadata") && protocol == Protocol.Responses && Present(Get(request, "metadata")))
            body["metadata"] = Get(request, "metadata");

        var instructions = (protocol == Protocol.Messages ? [Get(request, "system")] : history
            .Where(m => Str(m, "role") is "system" or "developer").Select(m => Get(m, protocol == Protocol.Vercel ? "parts" : "content")))
            .SelectMany(v => Text(v) is { } text ? [text] : Items(v).Select(p => Str(p, "text")))
            .Prepend(Str(request, "instructions")).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        var tools = ClientFunctions(protocol, request);
        var overrides = new Dictionary<string, object?>();
        var reasoning = Get(request, "reasoning");
        if (reasoning.ValueKind == JsonValueKind.Object) overrides["reasoning"] = reasoning;
        else if (Str(request, "reasoning_effort") is { } effort) overrides["reasoning"] = new { effort };
        if (Str(request, "service_tier") is { } tier) overrides["service_tier"] = tier;
        var textOptions = Get(request, "text");
        if (textOptions.ValueKind == JsonValueKind.Object)
        {
            var text = new Dictionary<string, object?>();
            if (Str(textOptions, "verbosity") is { } verbosity) text["verbosity"] = verbosity;
            if (Get(textOptions, "format") is { ValueKind: JsonValueKind.Object } format)
                text["format"] = Str(format, "type") switch
                {
                    "text" => new { type = "text" },
                    "json_schema" when Get(format, "schema").ValueKind == JsonValueKind.Object => new { type = "json_schema", schema = Get(format, "schema") },
                    _ => throw new ContractException("Unsupported OpenAI Agent response format.", 422)
                };
            if (text.Count != 0) overrides["text"] = text;
        }
        if (configured.ValueKind == JsonValueKind.Object)
            foreach (var field in configured.EnumerateObject()) overrides[field.Name] = field.Value;
        if (agentId is null)
        {
            var model = Get(configured, "model");
            if (Present(model) && model.ValueKind != JsonValueKind.String)
                throw new ContractException("OpenAI agent.model must be a string.");
            if (string.IsNullOrWhiteSpace(Text(model)))
            {
                if (call.NativeModel == "agent") throw new ContractException("An inline OpenAI agent requires a model.");
                overrides["model"] = call.NativeModel;
            }
        }
        var mergeInstructions = instructions.Length > 0 && !overrides.ContainsKey("instructions");
        var configuredTools = Get(configured, "tools");
        if (Present(configuredTools) && configuredTools.ValueKind != JsonValueKind.Array)
            throw new ContractException("OpenAI agent.tools must be an array or null.");
        JsonElement saved = default;
        if (agentId is not null && (mergeInstructions || tools.Count > 0 && configuredTools.ValueKind == JsonValueKind.Undefined))
        {
            saved = await provider.GetManagedAgentAsync(agentId, call.Headers, call.Ct);
            if (Str(saved, "id") != agentId) throw new JsonException("Invalid OpenAI agent definition.");
        }
        if (mergeInstructions) overrides["instructions"] = string.Join("\n\n",
                instructions.Prepend(Str(saved, "instructions")).Where(i => !string.IsNullOrWhiteSpace(i)));
        if (tools.Count > 0)
        {
            var merged = Items(configuredTools.ValueKind == JsonValueKind.Undefined ? Get(saved, "tools") : configuredTools).ToList();
            foreach (var tool in tools)
            {
                var name = Str(tool, "name");
                var index = merged.FindIndex(t => Str(t, "type") == "function" && Str(t, "name") == name);
                if (index < 0) merged.Add(tool);
                else if (!JsonElement.DeepEquals(Get(merged[index], "parameters"), Get(tool, "parameters")))
                    throw new ContractException($"Client function '{name}' conflicts with a configured OpenAI agent function.", 422);
            }
            overrides["tools"] = merged;
        }
        if (overrides.Count > 0) body["agent"] = overrides;
        return Json(body);
    }

    private static List<JsonElement> ClientFunctions(Protocol protocol, JsonElement request)
    {
        var tools = new List<JsonElement>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items(request, "tools"))
        {
            var type = Str(item, "type");
            if (protocol is Protocol.Chat or Protocol.Responses && type != "function" || protocol == Protocol.Messages && type is not (null or "custom"))
                throw new ContractException("Tools passed with an OpenAI agent request must be client functions; configure provider tools on the saved agent.", 422);
            var tool = protocol == Protocol.Chat ? Get(item, "function") : item;
            var name = Str(tool, "name");
            var parameters = Get(tool, protocol switch { Protocol.Vercel => "inputSchema", Protocol.Messages => "input_schema", _ => "parameters" });
            if (!Present(parameters)) parameters = Json(new { type = "object", properties = new { } });
            if (!Identifier(name) || name is SessionTool or InputTool || GatewayHostedTools.IsReserved(name) || !names.Add(name!) || parameters.ValueKind != JsonValueKind.Object)
                throw new ContractException("OpenAI agent client functions require unique, non-reserved names and JSON Schema parameters.", 422);
            tools.Add(Json(new { type = "function", name, description = Str(tool, "description") ?? "", parameters }));
        }
        return tools;
    }

    private static string? ActionCallId(JsonElement action) => Str(action, "type") switch
    {
        "function_call" when Identifier(Str(action, "call_id")) => Str(action, "call_id"),
        "mcp_approval_request" or "computer_use_approval_request" when Identifier(Str(action, "request_id")) => InputCallPrefix + Str(action, "request_id"),
        _ => null
    };

    private static List<JsonElement> BuildResultEvents(List<Result> results, JsonElement[] actions)
    {
        var events = new List<JsonElement>();
        foreach (var result in results)
        {
            var action = actions.FirstOrDefault(a => ActionCallId(a) == result.Id);
            if (!Present(action) || !Identifier(Str(action, "turn_id")))
                throw new ContractException("The OpenAI agent action is no longer pending.", 409);
            if (Str(action, "type") == "function_call")
            {
                var call_id = result.Id;
                var turn_id = Str(action, "turn_id");
                const string type = "agent.session.input.tool_result";
                events.Add(result.Error ? Json(new { type, call_id, turn_id, success = false, error = Text(result.Output) ?? "Tool execution failed." })
                    : Json(new { type, call_id, turn_id, success = true, output = FunctionOutput(result.Output) }));
                continue;
            }
            var request = Get(action, "request");
            var kind = Str(request, "type");
            var answer = result.Output;
            if (Text(answer) is { } encoded)
            {
                try { using var doc = JsonDocument.Parse(encoded); answer = doc.RootElement.Clone(); }
                catch (JsonException) { throw new ContractException("An OpenAI elicitation answer must be a JSON object."); }
            }
            if (Get(answer, "structuredContent") is { ValueKind: JsonValueKind.Object } structured) answer = structured;
            var actionValue = Str(answer, "action");
            var content = Get(answer, "content");
            object response;
            if (kind == "browser_authentication")
            {
                // This gateway does not collect sign-in fields. Never turn them into
                // a normal function result or send them to any provider endpoint.
                if (!(result.Error || actionValue is "cancel" or "decline") || Present(content))
                    throw new ContractException("Sensitive OpenAI agent input is not accepted through chat history; cancel this request instead.", 422);
                response = new { type = kind, action = "cancel" };
            }
            else if (kind is "mcp_tool_call" or "browser_origin_access")
            {
                var decision = result.Error ? "deny" : actionValue switch
                {
                    "cancel" => "cancel", "decline" => "deny", "accept" => Str(content, "decision"), _ => null
                };
                if (decision is not ("approve" or "deny" or "cancel")) throw new ContractException("Invalid OpenAI elicitation decision.");
                response = new { type = kind, decision };
            }
            else throw new ContractException("This OpenAI agent action cannot be answered by the gateway.", 422);
            events.Add(Json(new
            {
                type = Str(action, "type") == "mcp_approval_request" ? "agent.session.input.mcp_approval_request_result" : "agent.session.input.computer_use_approval_request_result",
                request_id = Str(action, "request_id"), response
            }));
        }
        return events;
    }

    private static object FunctionOutput(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            var blocks = Items(value).Select(part => Str(part, "type") switch
            {
                "text" or "input_text" => InputBlock(Protocol.Responses, part),
                "input_image" => InputBlock(Protocol.Responses, part),
                "image" => InputBlock(Protocol.Messages, part),
                _ => null
            }).ToArray();
            if (blocks.Length > 0 && blocks.All(b => b.HasValue)) return blocks;
        }
        return Text(value) ?? (Present(value) ? value.GetRawText() : "");
    }
}
