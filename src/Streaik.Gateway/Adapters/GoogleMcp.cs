using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Interactions.Models;
using Streaik.Providers;
using Streaik.Responses;
using Streaik.Tools;

namespace Streaik.Gateway;

internal static class GoogleMcp
{
    internal static GoogleGeminiProvider? Provider(GatewayCall call) => call.ProviderId == "google"
        ? call.Get<IChatBridgeProvider>() as GoogleGeminiProvider : null;

    internal static IChatCompletionsProvider? ResponsesBridge(GatewayCall call, ResponseRequest request, McpToolDefinition[] connectors)
    {
        if (Provider(call) is not { } google) return null;
        var searches = request.Tools?.Where(tool => tool.Type == "tool_search").ToArray() ?? [];
        var imageTools = request.Tools?.Where(tool => tool.Type == "image_generation").ToArray() ?? [];
        if (imageTools.Length > 1) throw new ContractException("Google Responses supports a single image_generation declaration.", 422);
        if (searches.Length == 0 && connectors.Length == 0 && imageTools.Length == 0) return null;
        var options = new JsonObject();
        if (searches.Length != 0) options["tools"] = JsonSerializer.SerializeToNode(searches, ResponseJson.Default);
        if (imageTools.Length != 0)
        {
            if (!GoogleModelIds.IsConversationalImage(call.NativeModel))
                throw new ContractException("Select a Gemini image model to use image_generation with Google.", 422);
            var onlyImageTool = request.Tools!.Count == 1 && connectors.Length == 0;
            var force = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.Object } named && named.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String && type.ValueEquals("image_generation")
                || onlyImageTool && request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } mode && mode.ValueEquals("required");
            var disable = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } disabled && disabled.ValueEquals("none");
            if (force) request.ToolChoice = JsonSerializer.SerializeToElement("none"); // Force image output, not another tool.
            var format = ImageFormat(imageTools[0].Extra);
            options["response_format"] = disable ? new JsonObject { ["type"] = "text" }
                : force ? format : new JsonArray(new JsonObject { ["type"] = "text" }, format);
            request.Tools.RemoveAll(tool => tool.Type == "image_generation");
        }
        request.Tools?.RemoveAll(tool => tool.Type == "tool_search");
        return google.InteractionChat(JsonSerializer.SerializeToElement(options), Tools(connectors));
    }

    private static JsonObject ImageFormat(Dictionary<string, JsonElement>? fields)
    {
        var format = new JsonObject { ["type"] = "image", ["delivery"] = "inline" };
        foreach (var (field, value) in fields ?? [])
        {
            if (value.ValueKind == JsonValueKind.Null) continue;
            if (field is "quality" or "size" or "action" && value.ValueEquals("auto")
                || field is "partial_images" && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count == 0) continue;
            if (field is "size" && value.ValueKind == JsonValueKind.String)
            {
                var dimensions = GoogleGeminiProvider.GoogleImageFormat(value.GetString(), "image/png", null);
                foreach (var key in new[] { "image_size", "aspect_ratio" })
                    if (dimensions[key] is { } dimension) format[key] ??= dimension.DeepClone();
                continue;
            }
            if (field is "output_format" && value.ValueKind == JsonValueKind.String && value.GetString() is "png" or "jpeg" or "jpg")
                format["mime_type"] = value.ValueEquals("png") ? "image/png" : "image/jpeg";
            else if (field is "background" or "aspect_ratio" or "image_size" && value.ValueKind == JsonValueKind.String)
                format[field] = value.GetString();
            else throw new ContractException($"Google image_generation does not support '{field}' with this value.", 422);
        }
        return format;
    }

    internal static InteractionMcpServerTool[] Tools(McpToolDefinition[]? descriptors)
    {
        var labels = new HashSet<string>(StringComparer.Ordinal);
        return (descriptors ?? []).Select(server =>
        {
            if (!labels.Add(server.ServerLabel)) throw new ContractException("Provider MCP server labels must be distinct.");
            if (server.ServerDescription is not null || server.AllowedCallers is not null || server.RequireApproval is not (null or McpApprovalPolicy.Never)
                || server.AllowedTools is McpAllowedTools.Filter { Value.ReadOnly: not null })
                throw new ContractException("Google Interactions cannot represent this MCP description, caller, filter, or approval option.", 422);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in server.Headers ?? new Dictionary<string, string>())
                if (!headers.TryAdd(name, value)) throw new ContractException("Duplicate Google MCP header.");
            if (server.Authorization is { } token && !headers.TryAdd("Authorization", $"Bearer {token}"))
                throw new ContractException("Provide only one Google MCP Authorization value.");
            var names = server.AllowedTools switch
            {
                McpAllowedTools.Names list => list.Value,
                McpAllowedTools.Filter filter => filter.Value.ToolNames,
                _ => null
            };
            return new InteractionMcpServerTool { Name = server.ServerLabel, Url = server.ServerUrl.AbsoluteUri,
                Headers = headers.Count == 0 ? null : headers, DeferLoading = server.DeferLoading,
                AllowedTools = names is null ? null : [new() { Mode = names.Count == 0 ? "none" : "validated",
                    Tools = names.Distinct(StringComparer.Ordinal).ToList() }] };
        }).ToArray();
    }
}
