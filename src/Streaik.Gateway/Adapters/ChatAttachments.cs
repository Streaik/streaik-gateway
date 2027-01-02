using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.DocsRouter;
using Streaik.Providers.Jina;
using Streaik.Providers.Munito;
using Streaik.Providers.OCRRouter;
using Streaik.Providers.EvalMatch;
using Streaik.Providers.OCRSkill;
using Streaik.Providers.OpenOCR;
using Streaik.Providers.PaxaLabs;
using Streaik.Providers.PennyOCR;
using Streaik.Providers.SimplyParse;
using Streaik.Providers.TheParserCompany;
using Streaik.Providers.Veralens;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static class ChatAttachments
{
    public static bool PreserveDocuments(GatewayCall call) => call.ProviderId == DocsRouterProvider.Id && DocsRouterProvider.IsOcrModel(call.NativeModel)
        || call.ProviderId is AIANDProvider.Id or QevronProvider.Id
        || call.ProviderId is WayMoreProvider.Id or WaibeeProvider.Id
        || call.ProviderId == RendergridProvider.Id
        || call.OpenCodeModel?.ChatApi == "generate-content"
        || call.ProviderId == CloudFerroProvider.Id && CloudFerroProvider.IsOcrModel(call.NativeModel)
        || call.ProviderId == UpstageProvider.Id && UpstageProvider.IsDocumentParseModel(call.NativeModel)
        || call.ProviderId == NamuProvider.Id && call.NativeModel == "translation"
        || call.ProviderId == ZaiProvider.Id && ZaiProvider.IsMultimodalGlm(call.NativeModel)
        || call.ProviderId == Streaik.Providers.RekaAI.RekaAIProvider.Id
        || call.ProviderId == Streaik.Providers.Ainvented.AinventedProvider.Id
        || call.ProviderId == Streaik.Providers.Interfaze.InterfazeProvider.Id
        || IsCohereParse(call) || IsMunitoOcr(call) || IsAxForgeOcr(call) || IsDocumentOnlyOcr(call) || IsJinaReader(call)
        || call.ProviderId == PaxaLabsProvider.Id && PaxaLabsProvider.IsOcr(call.NativeModel);

    public static bool IsJinaReader(GatewayCall call) => call.ProviderId == JinaProvider.Id && JinaProvider.IsReader(call.NativeModel);

    public static bool IsMunitoOcr(GatewayCall call) => call.ProviderId == MunitoProvider.Id && MunitoProvider.IsOcr(call.NativeModel);
    public static bool IsAxForgeOcr(GatewayCall call) => call.ProviderId == AxForgeProvider.Id && call.NativeModel == AxForgeProvider.Ocr;

    public static bool IsDocumentOnlyOcr(GatewayCall call) => call.NodionOcr || call.ProviderId is OpenOCRProvider.Id or PennyOCRProvider.Id or OCRSkillProvider.Id
        or VeralensProvider.Id or OCRRouterProvider.Id or TheParserCompanyProvider.Id or SimplyParseProvider.Id or EvalMatchProvider.Id
        or Streaik.Providers.PDFluent.PDFluentProvider.Id
        || call.ProviderId == CloudRakerProvider.Id && call.NativeModel == "parse"
        || call.ProviderId == AlphaEdgeProvider.Id && AlphaEdgeProvider.OcrSlug(call.NativeModel) is not null
        || call.ProviderId == LuxiaProvider.Id && call.NativeModel == LuxiaProvider.Parse
        || call.ProviderId == IonosProvider.Id && IonosProvider.IsOcrModel(call.NativeModel)
        || call.ProviderId == Streaik.Providers.VidmanAI.VidmanAIProvider.Id && Streaik.Providers.VidmanAI.VidmanAIProvider.IsDocument(call.NativeModel);

    public static bool IsCohereParse(GatewayCall call) => call.ProviderId == CohereProvider.Id && CohereProvider.IsParseModel(call.NativeModel);

    public static bool IsImage(string mediaType) => mediaType.StartsWith("image/", StringComparison.Ordinal);

    public static bool IsAudio(string? mediaType) => mediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true;

    public static string? ChatAudioFormat(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "audio/wav" or "audio/x-wav" => "wav",
        "audio/mpeg" or "audio/mp3" => "mp3",
        _ => null
    };

    public static string? ChatAudioMediaType(string format) => format switch
    {
        "wav" => "audio/wav",
        "mp3" => "audio/mpeg",
        _ => null
    };

    public static string? ThauraAudioFormat(string mediaType) => ChatAudioFormat(mediaType) ?? (mediaType.ToLowerInvariant() switch
    {
        "audio/mp4" or "audio/m4a" or "audio/x-m4a" => "m4a",
        "audio/ogg" => "ogg",
        "audio/webm" => "webm",
        "audio/aac" or "audio/x-aac" => "aac",
        "audio/flac" or "audio/x-flac" => "flac",
        "audio/opus" => "opus",
        _ => null
    });

    public static string? ThauraAudioMediaType(string format) => ChatAudioMediaType(format) ?? (format switch
    {
        "m4a" => "audio/mp4",
        "ogg" => "audio/ogg",
        "webm" => "audio/webm",
        "aac" => "audio/aac",
        "flac" => "audio/flac",
        "opus" => "audio/opus",
        _ => null
    });

    // Thaura fetches image URLs only. Keep other files inline and associated with their original turns.
    public static MessageContentBlock ThauraAttachment(string url, string? mediaType = null, string? filename = null)
    {
        if (mediaType is not null && IsImage(mediaType) && IsLink(url))
            return new() { Type = "image", Source = new() { Type = "url", Url = url } };
        var separator = url.IndexOf(";base64,", StringComparison.Ordinal);
        if (mediaType is null && separator > 5) mediaType = url[5..separator];
        if (mediaType is null || InlineData(url, mediaType) is not { Length: > 0 } data) throw Unsupported();
        var image = IsImage(mediaType);
        return new() { Type = image ? "image" : "document", Title = image ? null : filename,
            Source = new() { Type = "base64", MediaType = mediaType, Data = data } };
    }

    public static bool NeedsThauraChatMedia(MessagesRequest request) => request.Messages?.Any(message => message.Role == "user"
        && message.Content.Blocks?.Any(block => block is { Type: "document", Source: { Type: "base64", MediaType: { } media } }
            && !media.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)) == true) == true;

    // Validate the input shape; never resolve or download an attached URL in the gateway.
    public static bool IsLink(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host) && uri.UserInfo.Length == 0;

    public static string LinkText(string url) => $"\n\nLink: {url}";

    public static string? InlineData(string url, string mediaType)
    {
        var prefix = $"data:{mediaType};base64,";
        return mediaType.Length > 0 && mediaType.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '+' or '-' or '_')
            && url.StartsWith(prefix, StringComparison.Ordinal) ? url[prefix.Length..] : null;
    }

    public static ContractException Unsupported() => new("This route does not support one of the attached file types. Use a compatible route or convert text files to text.", 422);

    public static MessageContentBlock ToMessages(FileUIPart file, bool viaChat, bool documentUrls = false, bool containerUpload = false,
        bool preserveDocuments = false)
    {
        if (file.ProviderReference is { Count: > 0 }) throw Unsupported();
        var image = IsImage(file.MediaType);
        var pdf = file.MediaType == "application/pdf";
        if (IsLink(file.Url))
            return image || documentUrls || preserveDocuments || (pdf && !viaChat)
                ? new() { Type = image ? "image" : "document", Source = new() { Type = "url", Url = file.Url }, Title = image ? null : file.Filename }
                : new() { Type = "text", Text = LinkText(file.Url) };

        var data = InlineData(file.Url, file.MediaType) ?? throw Unsupported();
        if (image || pdf || IsAudio(file.MediaType) || containerUpload || preserveDocuments) return new() { Type = image ? "image" : "document", Title = !image || containerUpload ? file.Filename : null,
            Source = new() { Type = "base64", MediaType = file.MediaType, Data = data } };
        if (file.MediaType != "text/plain" || viaChat) throw Unsupported();
        try
        {
            return new() { Type = "document", Title = file.Filename, Source = new()
                { Type = "text", MediaType = "text/plain", Data = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(data)) } };
        }
        catch (FormatException) { throw Unsupported(); }
    }
}
