using System.Text.Json;

namespace Streaik.Gateway;

internal static partial class ManagedAgents
{
    private static JsonElement[] History(Protocol protocol, JsonElement request)
    {
        if (protocol != Protocol.Responses) return Items(request, "messages").ToArray();
        var input = Get(request, "input");
        return Text(input) is { } text ? [Json(new { role = "user", content = text })] : Items(input).ToArray();
    }

    private static List<JsonElement> InputEvents(Protocol protocol, JsonElement[] history, JsonElement options)
    {
        var events = new List<JsonElement>();
        var handled = new HashSet<string>(StringComparer.Ordinal);
        var confirmations = Get(options, "tool_confirmations");
        if (Present(confirmations) && confirmations.ValueKind != JsonValueKind.Array)
            throw new ContractException("Anthropic tool_confirmations must be an array.");
        foreach (var confirmation in Items(confirmations))
        {
            var id = ActionId(Str(confirmation, "tool_use_id"));
            var decision = Str(confirmation, "result");
            if (decision is not ("allow" or "deny") || !handled.Add(id)) throw new ContractException("Invalid Anthropic tool confirmation.");
            var reason = Str(confirmation, "deny_message");
            events.Add(decision == "deny" && reason is not null
                ? Json(new { type = "user.tool_confirmation", tool_use_id = id, result = decision, deny_message = reason })
                : Json(new { type = "user.tool_confirmation", tool_use_id = id, result = decision }));
        }

        void Tool(string? id, JsonElement output, bool error, bool nativeBlocks = false)
        {
            var actionId = ActionId(id);
            if (!handled.Add(actionId)) throw new ContractException("Duplicate Anthropic tool action.");
            var blocks = nativeBlocks && output.ValueKind == JsonValueKind.Array
                ? Items(output).Select(ToolContentBlock).ToArray()
                : TextBlock(Text(output) ?? (Present(output) ? output.GetRawText() : null));
            events.Add(Json(new { type = "user.custom_tool_result", custom_tool_use_id = actionId, content = blocks, is_error = error }));
        }

        void User(IEnumerable<JsonElement> content)
        {
            var blocks = content.ToArray();
            if (blocks.Length != 0) events.Add(Json(new { type = "user.message", content = blocks }));
        }

        if (history.Length == 0) return events;
        var last = history[^1];
        if (protocol == Protocol.Vercel)
        {
            if (Assistant(last))
            {
                // Several assistant messages may represent one UI tool round. Only
                // the final assistant message may carry new client results.
                foreach (var part in Items(last, "parts").Where(p => Get(p, "providerExecuted").ValueKind != JsonValueKind.True))
                {
                    var state = Str(part, "state");
                    if (state == "output-available" && Get(part, "preliminary").ValueKind != JsonValueKind.True)
                        Tool(Str(part, "toolCallId"), Get(part, "output"), false);
                    else if (state is "output-error" or "output-denied" || state == "approval-responded" && Get(Get(part, "approval"), "approved").ValueKind == JsonValueKind.False)
                        Tool(Str(part, "toolCallId"), Json(Str(part, "errorText") ?? "Tool execution was denied."), true);
                }
            }
            else if (Str(last, "role") == "user") User(UserContent(protocol, Get(last, "parts")));
        }
        else if (protocol == Protocol.Responses && Str(last, "type") == "function_call_output")
        {
            foreach (var result in Tail(history, r => Str(r, "type") == "function_call_output"))
                Tool(Str(result, "call_id"), Get(result, "output"), IsError(result));
        }
        else if (protocol == Protocol.Chat && Str(last, "role") == "tool")
        {
            foreach (var result in Tail(history, r => Str(r, "role") == "tool"))
                Tool(Str(result, "tool_call_id"), Get(result, "content"), IsError(result));
        }
        else if (Str(last, "role") == "user")
        {
            var content = Get(last, "content");
            if (protocol == Protocol.Messages)
            {
                foreach (var result in Items(content).Where(r => Str(r, "type") == "tool_result"))
                    Tool(Str(result, "tool_use_id"), Get(result, "content"), IsError(result), nativeBlocks: true);
                if (content.ValueKind == JsonValueKind.Array)
                {
                    User(Items(content).Where(r => Str(r, "type") != "tool_result").SelectMany(p => UserBlock(protocol, p)));
                    return events;
                }
            }
            User(UserContent(protocol, content));
        }
        return events;
    }

    private static IEnumerable<JsonElement> Tail(JsonElement[] history, Func<JsonElement, bool> predicate) => history.Reverse().TakeWhile(predicate).Reverse();
    private static bool IsError(JsonElement item) => Get(item, "is_error").ValueKind == JsonValueKind.True;
    private static string ActionId(string? id) => AnthropicId(id) ? id! : throw new ContractException("Invalid Anthropic tool event ID.");
    private static bool AnthropicId(string? id) => id is { Length: > 0 and <= 128 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static IEnumerable<JsonElement> UserContent(Protocol protocol, JsonElement content) => Text(content) is { } text
        ? TextBlock(text) : Items(content).SelectMany(part => UserBlock(protocol, part));

    private static JsonElement[] TextBlock(string? text) => !string.IsNullOrEmpty(text) ? [Json(new { type = "text", text })] : [];

    private static JsonElement ToolContentBlock(JsonElement part) => Str(part, "type") is "text" or "image" or "document" or "search_result"
        ? part : throw new ContractException("This content block is not supported in an Anthropic tool result.", 422);

    private static IEnumerable<JsonElement> UserBlock(Protocol protocol, JsonElement part)
    {
        switch (Str(part, "type"))
        {
            case "text": case "input_text": return TextBlock(Str(part, "text"));
            case "image" or "document" when protocol == Protocol.Messages: return [part];
            case "file" when protocol == Protocol.Vercel:
                return [Attachment(Str(part, "url"), Str(part, "mediaType"), null)];
            case "image_url" when protocol == Protocol.Chat:
                return [Attachment(Str(Get(part, "image_url"), "url"), "image/*", null)];
            case "input_image" when protocol == Protocol.Responses:
                return [Attachment(Str(part, "image_url"), "image/*", Str(part, "file_id"))];
            case "input_file" when protocol == Protocol.Responses:
                return [Attachment(Str(part, "file_url") ?? Str(part, "file_data"), "application/pdf", Str(part, "file_id"))];
            case "file" when protocol == Protocol.Chat:
                var file = Get(part, "file");
                return [Attachment(Str(file, "file_data"), "application/pdf", Str(file, "file_id"))];
            default:
                if (protocol == Protocol.Vercel && (Str(part, "type")?.StartsWith("data-", StringComparison.Ordinal) == true || Str(part, "type") == "step-start")) return [];
                throw new ContractException("This content block is not supported by Anthropic managed agents.", 422);
        }
    }

    private static JsonElement Attachment(string? location, string? mediaType, string? fileId)
    {
        object source;
        if (fileId is not null) source = new { type = "file", file_id = fileId };
        else if (location is not null && location.StartsWith("data:", StringComparison.Ordinal) && location.IndexOf(";base64,", StringComparison.Ordinal) is > 5 and var end)
        {
            mediaType = location[5..end];
            source = new { type = "base64", media_type = mediaType, data = location[(end + 8)..] };
        }
        else if (Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http") source = new { type = "url", url = location };
        else throw new ContractException("Anthropic managed agents require an image or document URL, base64 data URL, or Anthropic file ID.", 422);
        var type = mediaType switch { { } image when image.StartsWith("image/", StringComparison.Ordinal) => "image", "application/pdf" or "text/plain" => "document", _ => null };
        if (type is null) throw new ContractException("This attachment media type is not supported by Anthropic managed agents.", 422);
        return Json(new { type, source });
    }

    private static string? Instructions(Protocol protocol, JsonElement request, JsonElement[] history)
    {
        IEnumerable<string?> instructions = protocol switch
        {
            Protocol.Responses => new[] { Str(request, "instructions") }.Concat(HistoryInstructions(history, "content")),
            Protocol.Messages => ContentText(Get(request, "system")),
            Protocol.Chat => HistoryInstructions(history, "content"),
            _ => HistoryInstructions(history, "parts")
        };
        var result = string.Join("\n", instructions.OfType<string>().Where(s => s.Length != 0));
        return result.Length == 0 ? null : result;
    }

    private static IEnumerable<string?> HistoryInstructions(JsonElement[] history, string field) => history
        .Where(m => Str(m, "role") is "system" or "developer").SelectMany(m => ContentText(Get(m, field)));
    private static IEnumerable<string?> ContentText(JsonElement value) => Text(value) is { } text ? [text] : Items(value).Select(p => Str(p, "text"));

    private static List<JsonElement> CustomTools(Protocol protocol, JsonElement request)
    {
        var tools = new List<JsonElement>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items(request, "tools"))
        {
            var type = Str(item, "type");
            var definition = protocol == Protocol.Chat ? Get(item, "function") : item;
            if ((protocol is Protocol.Chat or Protocol.Responses && type != "function")
                || (protocol == Protocol.Messages && type is not (null or "custom")))
                throw new ContractException("Managed agents accept client function tools; configure provider tools on the Anthropic agent.", 422);
            var name = Str(definition, "name");
            var schema = Get(definition, protocol switch { Protocol.Vercel => "inputSchema", Protocol.Messages => "input_schema", _ => "parameters" });
            if (!AnthropicId(name) || name is SessionTool or ClientToolAction || !names.Add(name!)
                || GatewayHostedTools.IsReserved(name) || Str(schema, "type") != "object")
                throw new ContractException("Managed agent client tools require unique names and object input schemas.", 422);
            tools.Add(Json(new { type = "custom", name, description = Str(definition, "description") is { Length: > 0 } description ? description : name,
                input_schema = schema }));
        }
        return tools;
    }
}
