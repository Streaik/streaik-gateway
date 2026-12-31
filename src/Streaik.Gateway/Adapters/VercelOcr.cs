using System.Text.Json;
using Streaik.Providers;
using Streaik.Providers.EvalMatch;
using Streaik.Providers.OCRRouter;
using Streaik.Providers.OCRSkill;
using Streaik.Providers.OpenOCR;
using Streaik.Providers.PennyOCR;
using Streaik.Providers.SimplyParse;
using Streaik.Providers.TheParserCompany;
using Streaik.Providers.Veralens;
using Streaik.Tools;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string MunitoOcrTool = "munito_ocr";

    private static bool IsMunitoOcrCard(ToolInvocationPart tool) => tool is { ProviderExecuted: true, Approval: null, State: "output-available" }
        && ToolName(tool) == MunitoOcrTool && tool.ToolCallId.StartsWith("munito-ocr-", StringComparison.Ordinal);

    private const string VeralensOcrTool = "veralens_extract";

    private static (string Tool, string Title)? DocumentResultTool(string provider) => provider switch
    {
        OCRRouterProvider.Id => ("ocrrouter_ocr", "OCRRouter"),
        AlphaEdgeProvider.Id => ("alphaedge_ocr", "AlphaEdge"),
        LuxiaProvider.Id => ("luxia_parse", "Luxia"),
        EvalMatchProvider.Id => ("evalmatch_parse", "EvalMatch"),
        TheParserCompanyProvider.Id => ("theparsercompany_ocr", "The Parser Company"),
        SimplyParseProvider.Id => ("simplyparse_parse", "SimplyParse"),
        CloudRakerProvider.Id => ("cloudraker_parse", "CloudRaker"),
        Streaik.Providers.PDFluent.PDFluentProvider.Id => ("pdfluent_extract", "PDFluent"),
        Streaik.Providers.VidmanAI.VidmanAIProvider.Id => ("vidman_extract", "Vidman"),
        _ => null
    };

    private static bool IsOcrReceipt(GatewayCall call, ToolInvocationPart tool)
        => ChatAttachments.IsMunitoOcr(call) && IsMunitoOcrCard(tool)
            || call.ProviderId == VeralensProvider.Id && tool is { ProviderExecuted: true, Approval: null, State: "output-available" }
            && ToolName(tool) == VeralensOcrTool && tool.ToolCallId.StartsWith("veralens-ocr-", StringComparison.Ordinal)
            || DocumentResultTool(call.ProviderId) is { } document && tool is { ProviderExecuted: true, Approval: null, State: "output-available" }
            && ToolName(tool) == document.Tool && tool.ToolCallId.StartsWith($"{call.ProviderId}-ocr-", StringComparison.Ordinal);

    private static IEnumerable<UIMessagePart> OcrCards(GatewayCall call, JsonElement ocr)
    {
        // OCRSkill already emits the extracted text. Its raw per-document result travels in finish metadata.
        if (call.ProviderId == OCRSkillProvider.Id) yield break;
        if (call.ProviderId == VeralensProvider.Id)
        {
            if (Property(ocr, "job") is { ValueKind: JsonValueKind.Object } job)
            {
                var callId = $"veralens-ocr-{String(job, "id")}";
                yield return new ToolCallPart { ToolCallId = callId, ToolName = VeralensOcrTool, Title = "Veralens", ProviderExecuted = true, Dynamic = true,
                    ToolMetadata = new() { [HostedToolActivity.UiMetadataKey] = JsonSerializer.SerializeToElement(true) },
                    Input = new { model = call.NativeModel, target = String(job, "target"), sources = Property(job, "sources") is
                        { ValueKind: JsonValueKind.Object } sources ? (JsonElement?)sources : null } };
                yield return new ToolOutputAvailablePart { ToolCallId = callId, ProviderExecuted = true, Dynamic = true,
                    Output = new { isError = false, content = System.Array.Empty<object>(), structuredContent = job } };
            }
            yield break;
        }
        var documentResult = DocumentResultTool(call.ProviderId);
        var (tool, title, textField) = call.ProviderId switch
        {
            OpenOCRProvider.Id => ("openocr_ocr", "OpenOCR", "extracted_text"),
            PennyOCRProvider.Id => ("pennyocr_ocr", "PennyOCR", "text"),
            _ when documentResult is { } result => (result.Tool, result.Title, null),
            _ => (MunitoOcrTool, "Munito OCR", null)
        };
        foreach (var file in Array(Property(ocr, "files")))
        {
            var raw = Property(file, "response");
            if (raw.ValueKind != JsonValueKind.Object) continue;
            var id = $"{call.ProviderId}-ocr-{Guid.NewGuid():N}";
            yield return new ToolCallPart { ToolCallId = id, ToolName = tool, Title = title, ProviderExecuted = true, Dynamic = true,
                ToolMetadata = textField is null && documentResult is null ? null : new() { [HostedToolActivity.UiMetadataKey] = JsonSerializer.SerializeToElement(true) },
                Input = new { model = call.NativeModel, filename = String(file, "filename"), media_type = String(file, "mediaType") } };
            object[] content = documentResult is not null ? [] : textField is null ? OcrImages(raw) : String(raw, textField) is { Length: > 0 } text
                ? [new { type = "text", text }] : [];
            yield return new ToolOutputAvailablePart { ToolCallId = id, ProviderExecuted = true, Dynamic = true,
                Output = new { isError = false, content, structuredContent = raw } };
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
