using System.Text.Json;
using ModelContextProtocol.Protocol;
using Streaik.Providers;
using Streaik.Providers.OpenAI;
using Streaik.Responses;
using Streaik.Responses.Output;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static class GatewayVideoUploads
{
    internal const string Name = "upload_video";
    private const string Server = "streaik";
    private const string Prefix = "mcp_streaik_video_";

    internal static bool IsReceipt(ResponseInputItem item) => item is ResponseMcpCallItem { ServerLabel: Server, Name: Name, Id: { } id }
        && id.StartsWith(Prefix, StringComparison.Ordinal);

    internal static bool IsReceipt(ToolInvocationPart tool) => tool is { ProviderExecuted: true, ToolName: Name }
        && tool.ToolCallId.StartsWith(Prefix, StringComparison.Ordinal);

    internal static async Task<Receipt[]> StageAsync(GatewayCall call, ResponseRequest request)
    {
        if (call.ProviderId != OpenAIProvider.Id || call.Get<IResponsesProvider>() is not OpenAIProvider openAI) return [];
        if (request.Input?.Items is { } input && input.Any(IsReceipt))
            request.Input = new ResponseInput(input.Where(item => !IsReceipt(item)).ToArray());
        var uploads = await openAI.StageVideoReadAttachmentsAsync(request, call.Headers, call.Ct);
        return uploads.Select(upload => new Receipt(upload)).ToArray();
    }

    internal sealed class Receipt(OpenAIProvider.VideoUpload upload)
    {
        private readonly string id = Prefix + Guid.NewGuid().ToString("N");
        private readonly JsonElement input = JsonSerializer.SerializeToElement(new { sha256 = upload.Sha256 });
        private readonly CallToolResult result = new()
        {
            Content = [],
            StructuredContent = JsonSerializer.SerializeToElement<ResponseContentPart>(upload.Reference, ResponseJson.Default)
        };

        internal IEnumerable<UIMessagePart> ToVercel()
        {
            yield return new ToolCallPart { ToolCallId = id, ToolName = Name, Input = input, ProviderExecuted = true, Dynamic = true };
            yield return new ToolOutputAvailablePart { ToolCallId = id, Output = result, ProviderExecuted = true, Dynamic = true };
        }

        internal ResponseOutputMcpCall ToResponse(bool completed = true) => new()
        {
            Id = id, Name = Name, ServerLabel = Server, Status = completed ? "completed" : "in_progress",
            Arguments = input.GetRawText(), Output = completed ? JsonSerializer.Serialize(result, JsonSerializerOptions.Web) : null
        };
    }
}
