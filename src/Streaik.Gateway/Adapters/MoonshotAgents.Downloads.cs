using System.Text.Json;
using Streaik.Providers;
using static Streaik.Gateway.GatewayFileArtifacts;

namespace Streaik.Gateway;

internal static partial class MoonshotAgents
{
    private sealed class Downloads(Prepared turn, CancellationToken ct, Func<MoonshotProvider.AgentRetry, Task>? retry)
    {
        private readonly HashSet<(string Kind, string Id, string? Version)> seen = new();
        private readonly string prefix = $"kimi_download_{Guid.NewGuid():N}_";
        private int remaining = ByteLimit;

        public async Task<Tool?> TryReadAsync(JsonElement descriptor)
        {
            if (seen.Count == FileLimit || remaining == 0) return null;
            var kind = Str(descriptor, "type");
            var path = Str(descriptor, "path");
            var version = Str(descriptor, "version");
            var artifact = kind == "artifact";
            var id = artifact ? Str(descriptor, "id") : kind == "file" ? RelativePath(path) : null;
            if (id is not { Length: > 0 and <= 4096 } || artifact && (id is "." or ".." || version is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(version)) ||
                !seen.Add((kind!, id, artifact ? version : null))) return null;

            var callId = prefix + seen.Count;
            var filename = SafeFilename(Str(descriptor, artifact ? "name" : "title") ?? path);
            var input = Json(new { filename, kind, version = artifact ? version : null });
            var uri = "urn:moonshot:" + callId;
            var suggestedMedia = Str(descriptor, "mime_type");
            try
            {
                if (Size(descriptor) > remaining) return Failed("The Kimi output exceeds the inline download limit.");
                if (artifact)
                {
                    var metadata = await turn.Provider.GetArtifactAsync(id, version!, ct, retry);
                    if (Str(metadata, "session_id") != turn.Session.Id || Str(metadata, "id") != id || Str(metadata, "version") != version)
                        return Failed("The Kimi artifact did not match this session and version.");
                    if (Size(metadata) > remaining) return Failed("The Kimi output exceeds the inline download limit.");
                    suggestedMedia = Str(metadata, "mime_type") ?? suggestedMedia;
                }
                else if (!await ListedFileAsync(id))
                    return Failed("The file was not available at that path in the Kimi session filesystem.");

                var (bytes, media) = artifact
                    ? await turn.Provider.ReadArtifactAsync(id, version!, ReadAsync, ct, retry)
                    : await turn.Provider.ReadSessionFileAsync(turn.Session.Id, id, ReadAsync, ct, retry);
                remaining -= bytes.Length;
                var details = Json(new { filename, media_type = media, uri, bytes = bytes.Length, descriptor });
                return new(callId, ToolName, input, default, Json(Result(MoonshotProvider.Id, bytes, media, uri, details)));
            }
            catch (Exception error) when (Unavailable(error, ct))
            { return Failed("Could not download this Kimi output."); }

            async Task<(byte[] Bytes, string Media)> ReadAsync(HttpResponseMessage response)
            {
                var bytes = await ReadBytesAsync(response, remaining, ct);
                var media = response.Content.Headers.ContentType?.MediaType;
                if (media is null or "application/octet-stream")
                    media = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(suggestedMedia, out var type)
                        ? type.MediaType : MediaType(filename);
                return (bytes, media ?? MediaType(filename));
            }

            Tool Failed(string message) => new(callId, ToolName, input, default,
                Json(new { isError = true, content = new[] { new { type = "text", text = message } }, structuredContent = new { filename, descriptor } }));
        }

        private async Task<bool> ListedFileAsync(string path)
        {
            var slash = path.LastIndexOf('/');
            var listing = await turn.Provider.ListSessionFilesAsync(turn.Session.Id, slash < 0 ? "" : path[..slash], ct, retry);
            return Items(Get(listing, "items")).Any(entry => Str(entry, "path") == path && Get(entry, "is_dir").ValueKind == JsonValueKind.False);
        }

        private static string? RelativePath(string? path)
        {
            if (path is not { Length: > 0 and <= 4096 } || path.Contains('\\') || path.Any(char.IsControl)) return null;
            var relative = path.StartsWith('/') ? path[1..] : path;
            return relative.Split('/').Any(segment => segment is "" or "." or "..") ? null : relative;
        }

        private static long Size(JsonElement descriptor) => Get(descriptor, "size_bytes") is { ValueKind: JsonValueKind.Number } value
            && value.TryGetInt64(out var bytes) ? bytes : 0;
    }
}
