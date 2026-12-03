using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Tools;

namespace Streaik.Gateway;

internal static partial class GatewayHostedTools
{
    internal sealed class NativeTools
    {
        private readonly List<HostedToolDefinition> local = [];
        private readonly List<McpToolDefinition> provider = [];
        private readonly HashSet<string> names = new(StringComparer.Ordinal);
        internal SelectModelDefinition? Selection { get; private set; }
        internal Tools Definitions => new(local.ToArray(), provider.ToArray());

        internal bool Extract(string? name, JsonElement? schema, string schemaName, bool nativeFunction, bool misplacedOptions = false)
        {
            if (schema is not { ValueKind: JsonValueKind.Object } body) return false;
            var markers = body.EnumerateObject().Where(field => HostedToolsJson.IsHostedKind(field.Name) || field.Name == SelectModelDefinition.Name).ToArray();
            if (markers.Length == 0) return false;
            if (markers.Length != 1 || markers[0].Name != name || !nativeFunction || misplacedOptions
                || !body.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || !type.ValueEquals("object"))
                throw new ContractException($"Use one hosted options key matching the native tool name in an object {schemaName}.");
            names.Add(name!);
            if (name == SelectModelDefinition.Name) Selection = ParseSelection(Selection, markers[0].Value);
            else
            {
                try { Add(HostedToolsJson.ParseNamedOptions(name!, markers[0].Value), local, provider); }
                catch (JsonException) { throw new ContractException($"Invalid named hosted '{name}' tool."); }
            }
            return true;
        }

        internal void ValidateChoice(string? name)
        {
            if (name is not null && names.Contains(name))
                throw new ContractException("Tool choice cannot name a hosted descriptor; use automatic or required tool choice.");
        }
    }

    internal static NativeTools Extract(ChatCompletionOptions request)
    {
        var parsed = new NativeTools();
        if (request.Tools is not null)
        {
            var retained = request.Tools.Where(tool => tool is not ChatCompletionTool function || !parsed.Extract(
                function.Function?.Name, function.Function?.Parameters, "function.parameters", function.Type == "function")).ToArray();
            request.Tools = retained;
        }
        parsed.ValidateChoice((request.ToolChoiceOption as ChatCompletionNamedToolChoice)?.Function.Name);
        return parsed;
    }

    internal static NativeTools Extract(MessagesRequest request, JsonElement raw, out JsonElement[]? retainedWireTools)
    {
        var parsed = new NativeTools();
        retainedWireTools = null;
        if (request.Tools is not { Count: > 0 } tools) return parsed;
        List<MessageToolDefinition> retained = [];
        List<int> retainedIndices = [];
        for (var index = 0; index < tools.Count; index++)
        {
            var tool = tools[index];
            if (tool is not null && parsed.Extract(tool.Name, tool.InputSchema, "input_schema", tool.Type is null or "custom",
                tool.AllowedCallers is not null || tool.DeferLoading is not null)) continue;
            retained.Add(tool!);
            retainedIndices.Add(index);
        }
        if (retained.Count != tools.Count)
        {
            var wire = raw.EnumerateObject().Last(field => field.Name.Equals("tools", StringComparison.OrdinalIgnoreCase)).Value;
            request.Tools = retained.Count == 0 ? null : retained;
            retainedWireTools = retainedIndices.Select(index => wire[index]).ToArray();
        }
        if (request.ToolChoice is { Type: "tool" } choice) parsed.ValidateChoice(choice.Name);
        return parsed;
    }

    internal static ContractException ApprovalRequiresResponses() => new("This MCP tool requires approval. Use /v1/responses to approve and continue.", 422);

    internal static void RejectApproval(Round round)
    {
        if (round.Result.OutputItems.OfType<ResponseMcpApprovalRequestItem>().Any() || round.Events.Any(part => part is
            ResponseOutputItemAdded { Item.Type: "mcp_approval_request" } or ResponseOutputItemDone { Item.Type: "mcp_approval_request" }))
            throw ApprovalRequiresResponses();
    }
}
