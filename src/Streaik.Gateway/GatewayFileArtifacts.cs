using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.StaticFiles;
using ModelContextProtocol.Protocol;
using Streaik.Providers;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static class GatewayFileArtifacts
{
    public const string ToolName = "download_file";
    public const int ByteLimit = 10 * 1024 * 1024;
    public const int FileLimit = 16;
    private static readonly FileExtensionContentTypeProvider Types = new();
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal sealed record Download(string Id, JsonElement Input, CallToolResult Output)
    {
        public IEnumerable<UIMessagePart> ToVercel()
        {
            yield return new ToolCallPart { ToolCallId = Id, ToolName = ToolName, Input = Input, ProviderExecuted = true, Dynamic = true };
            yield return new ToolOutputAvailablePart { ToolCallId = Id, Output = Output, ProviderExecuted = true, Dynamic = true };
        }
    }

    public static CallToolResult Result(string provider, byte[] bytes, string media, string uri, JsonElement details, string? reference = null)
    {
        var metadata = new JsonObject { ["provider"] = provider };
        if (reference is not null) metadata["file_reference"] = reference;
        return new CallToolResult
        {
            Content = Content(bytes, media, uri), StructuredContent = details,
            Meta = new JsonObject { ["streaik/gateway"] = metadata }
        };
    }

    public static async Task<byte[]> ReadBytesAsync(HttpResponseMessage download, int limit, CancellationToken ct)
    {
        download.EnsureSuccessStatusCode();
        if (download.Content.Headers.ContentLength > limit) throw new ContractException("The container file exceeds the inline byte limit.", 413);
        await using var stream = await download.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        while (await stream.ReadAsync(buffer, ct) is > 0 and var count)
        {
            if (output.Length + count > limit) throw new ContractException("The container file exceeds the inline byte limit.", 413);
            output.Write(buffer, 0, count);
        }
        ct.ThrowIfCancellationRequested();
        return output.ToArray();
    }

    public static bool Unavailable(Exception error, CancellationToken ct) => !ct.IsCancellationRequested
        && error is HttpRequestException or IOException or JsonException or OperationCanceledException or ContractException or ProviderRequestException;

    public static string SafeFilename(string? original) => new string((original ?? "file").Split('/', '\\').Last().Where(c => !char.IsControl(c)).Take(150).ToArray()) is { Length: > 0 } name ? name : "file";
    public static string MediaType(string filename) => Types.TryGetContentType(filename, out var type) ? type : "application/octet-stream";
    public static bool InlineImage(string media) => media is "image/png" or "image/jpeg" or "image/gif" or "image/webp";

    private static IList<ContentBlock> Content(byte[] bytes, string media, string uri)
    {
        if (InlineImage(media)) return [ImageContentBlock.FromBytes(bytes, media)];
        var blob = new EmbeddedResourceBlock { Resource = BlobResourceContents.FromBytes(bytes, uri, media) };
        if (media.StartsWith("text/", StringComparison.Ordinal) || media is "application/json" or "application/xml"
            || media.EndsWith("+json", StringComparison.Ordinal) || media.EndsWith("+xml", StringComparison.Ordinal))
        {
            try
            {
                return [new EmbeddedResourceBlock { Resource = new TextResourceContents { Uri = uri, MimeType = media, Text = Utf8.GetString(bytes) } }, blob];
            }
            catch (DecoderFallbackException) { /* Keep non-UTF-8 text lossless as a blob. */ }
        }
        return [blob];
    }
}
