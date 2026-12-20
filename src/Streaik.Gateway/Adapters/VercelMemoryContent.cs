using System.Text.Json;
using Streaik.Messages;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    internal const string NativeMemoryType = "memory_20250818";

    private static (string Mime, string Data)? MemoryImage(ToolInvocationPart tool)
    {
        if (ToolName(tool) is not ("memory" or "local_memory_view") || tool.Approval?.Approved != true || tool.State != "output-available"
            || tool.Output is not JsonElement { ValueKind: JsonValueKind.Object } result
            || !result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array || content.GetArrayLength() != 1
            || StringField(content[0], "type") != "image") return null;
        var mime = StringField(content[0], "mimeType");
        var data = StringField(content[0], "data");
        if (mime is not ("image/png" or "image/jpeg") || data is not { Length: > 0 and <= 2_796_204 } || data.Length % 4 != 0
            || data.Length - data.AsSpan().TrimEnd('=').Length > 2 || data.TrimEnd('=').Any(c => c is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/')))
            throw new ContractException("Invalid or oversized memory image result.");
        return (mime, data);
    }

    private static MessagesContent? MemoryMessagesContent(ToolInvocationPart tool) => MemoryImage(tool) is { } image
        ? new MessagesContent(new List<MessageContentBlock> { new() { Type = "image", Source = new MessageSource
            { Type = "base64", MediaType = image.Mime, Data = image.Data } } }) : null;

    private static JsonElement? MemoryResponsesContent(ToolInvocationPart tool) => MemoryImage(tool) is { } image
        ? JsonSerializer.SerializeToElement(new[] { new { type = "input_image", image_url = $"data:{image.Mime};base64,{image.Data}", detail = "auto" } }, Web)
        : null;
}
