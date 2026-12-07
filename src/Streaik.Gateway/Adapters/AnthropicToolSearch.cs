using System.Text.Json;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Tools;

namespace Streaik.Gateway;

internal static class AnthropicToolSearch
{
    internal static HashSet<string> DeferredFunctions(IEnumerable<ResponseToolDefinition>? tools) => (tools ?? [])
        .Where(tool => tool.Type == "function" && tool.Extra?.GetValueOrDefault("defer_loading").ValueKind == JsonValueKind.True)
        .Select(GatewayHostedTools.FunctionName).OfType<string>().ToHashSet(StringComparer.Ordinal);

    internal static MessagesContent? References(string output, IReadOnlySet<string> deferred, bool wrapped = false)
    {
        if (deferred.Count == 0) return null;
        try
        {
            using var json = JsonDocument.Parse(output);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("isError", out var failed) && failed.ValueKind == JsonValueKind.True)
                return null;
            if (wrapped && (!root.TryGetProperty("structuredContent", out root) || root.ValueKind != JsonValueKind.Object)) return null;
            if (!root.TryGetProperty("selectedTools", out var tools) || tools.ValueKind != JsonValueKind.Array) return null;

            var names = new HashSet<string>(StringComparer.Ordinal);
            var references = new List<MessageContentBlock>();
            foreach (var tool in tools.EnumerateArray())
            {
                if (tool.ValueKind == JsonValueKind.Object && tool.TryGetProperty("name", out var name)
                    && name.ValueKind == JsonValueKind.String && name.GetString() is { } value && deferred.Contains(value) && names.Add(value))
                    references.Add(new() { Type = "tool_reference", ToolName = value });
                if (references.Count == 10) break;
            }
            return references.Count > 0 ? new MessagesContent(references) : null;
        }
        catch (JsonException) { return null; }
    }

    internal static IReadOnlyDictionary<string, string> WithBeta(IReadOnlyDictionary<string, string> headers)
    {
        const string header = "anthropic-beta", beta = "advanced-tool-use-2025-11-20";
        var existing = headers.GetValueOrDefault(header);
        if (existing?.Split(',', StringSplitOptions.TrimEntries).Contains(beta) == true) return headers;
        return new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase)
        { [header] = string.IsNullOrWhiteSpace(existing) ? beta : $"{existing},{beta}" };
    }

    internal static IReadOnlyDictionary<string, string> Headers(IReadOnlyDictionary<string, string> headers, IEnumerable<ResponseToolDefinition>? tools)
        => tools?.Any(tool => tool.Type == "function" && GatewayHostedTools.FunctionName(tool) == HostedToolTurn.ToolSearch) == true
            && DeferredFunctions(tools).Count != 0 ? WithBeta(headers) : headers;
}
