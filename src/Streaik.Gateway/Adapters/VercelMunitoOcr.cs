using System.Text.Json;
using Streaik.Providers;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string MunitoOcrTool = "munito_ocr";

    private static bool IsMunitoOcrCard(ToolInvocationPart tool) => tool is { ProviderExecuted: true, Approval: null, State: "output-available" }
        && ToolName(tool) == MunitoOcrTool && tool.ToolCallId.StartsWith("munito-ocr-", StringComparison.Ordinal);

    private static IEnumerable<UIMessagePart> MunitoOcrCards(GatewayCall call, JsonElement ocr)
    {
        foreach (var file in Array(Property(ocr, "files")))
        {
            var raw = Property(file, "response");
            if (raw.ValueKind != JsonValueKind.Object) continue;
            var id = $"munito-ocr-{Guid.NewGuid():N}";
            yield return new ToolCallPart { ToolCallId = id, ToolName = MunitoOcrTool, Title = "Munito OCR", ProviderExecuted = true, Dynamic = true,
                Input = new { model = call.NativeModel, filename = String(file, "filename"), media_type = String(file, "mediaType") } };
            yield return new ToolOutputAvailablePart { ToolCallId = id, ProviderExecuted = true, Dynamic = true,
                Output = new { isError = false, content = OcrImages(raw), structuredContent = raw } };
        }
    }

    private static object[] OcrImages(JsonElement raw) => Array(Property(raw, "pages")).SelectMany(page => Array(Property(page, "images")))
        .Select(OcrImage).OfType<object>().ToArray();

    private static object? OcrImage(JsonElement image)
    {
        var data = String(image, "image_base64") ?? String(image, "base64");
        if (string.IsNullOrWhiteSpace(data)) return null;
        var mimeType = Path.GetExtension(String(image, "id"))?.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/png"
        };
        try
        {
            var file = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? EmbeddedAttachment.FromDataUrl(data, null) : EmbeddedAttachment.FromBase64(data, mimeType, null);
            return file.MediaType is "image/png" or "image/jpeg" or "image/webp" or "image/gif"
                ? new { type = "image", mimeType = file.MediaType, data = Convert.ToBase64String(file.Bytes) } : null;
        }
        catch (ProviderRequestException) { return null; }
    }
}
