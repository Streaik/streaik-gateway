using System.Text.Json;
using Streaik.Interactions.Models;
using Streaik.Providers;
using Streaik.Tools;

namespace Streaik.Gateway;

internal static class GoogleMcp
{
    internal static GoogleGeminiProvider? Provider(GatewayCall call) => call.ProviderId == "google"
        ? call.Get<IChatBridgeProvider>() as GoogleGeminiProvider : null;

    internal static InteractionMcpServerTool[] Tools(McpToolDefinition[]? descriptors, bool hostedSearch = false)
    {
        var labels = new HashSet<string>(StringComparer.Ordinal);
        return (descriptors ?? []).Select(server =>
        {
            if (!labels.Add(server.ServerLabel)) throw new ContractException("Provider MCP server labels must be distinct.");
            if (server.ServerDescription is not null || server.AllowedCallers is not null || server.RequireApproval is not (null or McpApprovalPolicy.Never)
                || server.AllowedTools is McpAllowedTools.Filter { Value.ReadOnly: not null })
                throw new ContractException("Google Interactions cannot represent this MCP description, caller, filter, or approval option.", 422);
            if (server.DeferLoading == true && !hostedSearch)
                throw new ContractException("Deferred Google MCP requires Hosted tool search on API Chat.", 422);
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
