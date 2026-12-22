using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Responses;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Gateway;

internal static class SciSpaceOutput
{
    public static string? Status(ResponseResult response) => String(Property(response.AdditionalProperties?.GetValueOrDefault("providerMetadata") ?? default,
        SciSpaceProvider.Id), "status");

    public static IEnumerable<JsonElement> Annotations(ResponseResult response) => response.OutputItems.OfType<ResponseInputMessage>()
        .SelectMany(message => message.Content.Parts ?? []).OfType<OutputTextPart>().SelectMany(text => text.Annotations ?? [])
        .Select(annotation => JsonSerializer.SerializeToElement(annotation));

    public static IEnumerable<UIMessagePart> Sources(ResponseResult response)
    {
        foreach (var (position, annotation) in Annotations(response).Index())
        {
            var raw = Property(annotation, "raw");
            var sourceId = $"{response.Id}:scispace:{position}";
            var metadata = new Dictionary<string, object> { [SciSpaceProvider.Id] = new { raw } };
            var title = String(annotation, "title") ?? String(annotation, "filename") ?? "SciSpace source";
            var label = String(raw, "label");
            if (label is { Length: > 0 } && label != title) title = $"{label} {title}";
            if (String(annotation, "url") is { } url)
                yield return new SourceUIPart { SourceId = sourceId, Url = url, Title = title, ProviderMetadata = new() { [SciSpaceProvider.Id] = new() { ["raw"] = raw } } };
            else
                yield return new SourceDocumentPart { SourceId = sourceId, Title = title, MediaType = "application/octet-stream",
                    Filename = String(raw, "path")?.Split('/')[^1], ProviderMetadata = metadata };
        }
    }

    public static MessageCitation MessageCitation(JsonElement annotation)
    {
        var raw = Property(annotation, "raw");
        var url = String(annotation, "url");
        var page = Int(raw, "page");
        return new()
        {
            Type = url is not null ? "web_search_result_location" : page is not null ? "page_location" : "content_block_location",
            CitedText = String(raw, "text") ?? String(raw, "label"), Url = url, Title = String(annotation, "title"),
            FileId = String(raw, "file_id"), DocumentTitle = String(annotation, "filename"), StartPageNumber = page, EndPageNumber = page,
            AdditionalProperties = new() { ["raw"] = annotation }
        };
    }

    public static ChatCompletionAnnotation? ChatCitation(JsonElement annotation) => String(annotation, "url") is { } url ? new()
    {
        UrlCitation = new() { Url = url, Title = String(annotation, "title") ?? url,
            StartIndex = Int(annotation, "start_index") ?? 0, EndIndex = Int(annotation, "end_index") ?? 0 },
        AdditionalProperties = annotation.TryGetProperty("raw", out var raw) ? new() { ["raw"] = raw } : null
    } : null;

    private static int? Int(JsonElement item, string key) => Property(item, key) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetInt32(out var value) ? value : null;
}
