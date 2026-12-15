using System.Text.Json;
using Streaik.Responses;

namespace Streaik.Gateway;

internal static class OpenAICompaction
{
    internal const string CheckpointsKey = "openai.compaction_checkpoints";

    internal static bool IsAutomatic(ResponseRequest request) => request.Store != true && request.PreviousResponseId is null
        && request.Conversation is null && request.Input?.Items?.Any(item => item is ResponseCompactionTriggerItem or ResponseItemReference) != true
        && request.ContextManagement?.Any(rule => Field(rule, "type") == "compaction") == true;

    internal static IReadOnlyList<ResponseInputItem> Prune(IReadOnlyList<ResponseInputItem> input, HashSet<ResponseInputItem> checkpoints)
    {
        if (checkpoints.Count == 0) return input;
        var start = 0;
        // These are current instructions that the chat transport supplies afresh, not prior turns.
        while (start < input.Count && input[start] is ResponseInputMessage { Role: ResponseRole.System or ResponseRole.Developer }) start++;
        for (var index = input.Count - 1; index > start; index--)
        {
            if (input[index] is not ResponseCompactionItem) continue;
            // Never trim past a newer checkpoint whose origin is unknown.
            if (!checkpoints.Contains(input[index])) return input;
            var before = new HashSet<string>(StringComparer.Ordinal);
            var after = new HashSet<string>(StringComparer.Ordinal);
            for (var i = start; i < input.Count; i++)
            {
                var type = input[i].Type;
                if (type is null || !(type.EndsWith("_call", StringComparison.Ordinal) || type == "program" ||
                    type == "mcp_approval_request" || i > index && (type.EndsWith("_output", StringComparison.Ordinal) || type == "mcp_approval_response"))) continue;
                var raw = JsonSerializer.SerializeToElement(input[i], ResponseJson.Default);
                if (i > index)
                {
                    if (type.EndsWith("_output", StringComparison.Ordinal) && Crosses(CallKey(raw, type))) return input;
                    if (Crosses(Field(raw, "approval_request_id"))) return input;
                    if (raw.TryGetProperty("caller", out var caller) && Field(caller, "type") == "program" && Crosses(Field(caller, "caller_id"))) return input;
                }
                if (type.EndsWith("_call", StringComparison.Ordinal) || type is "program" or "mcp_approval_request")
                {
                    var target = i < index ? before : after;
                    if (Field(raw, "id") is { } id) target.Add(id);
                    if (CallKey(raw, type) is { } call) target.Add(call);
                }
            }
            return [.. input.Take(start), .. input.Skip(index)];

            bool Crosses(string? id) => id is not null && before.Contains(id) && !after.Contains(id);
        }
        return input;
    }

    private static string? CallKey(JsonElement item, string type) => Field(item, "call_id")
        ?? (type is "tool_search_call" or "tool_search_output" && Field(item, "execution") == "server" ? "tool_search:server" : null);

    private static string? Field(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
}
