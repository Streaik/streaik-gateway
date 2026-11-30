using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.Anthropic;
using static Streaik.Gateway.GatewayFileArtifacts;

namespace Streaik.Gateway;

internal static class GatewayMessagesArtifacts
{
    private const string Server = "streaik-artifacts";
    private const string IdPrefix = "streaik_download_";

    public static bool IsDownload(string? id, string? name) => OwnsId(id) && name == ToolName;

    private static bool OwnsId(string? id) => id?.StartsWith(IdPrefix, StringComparison.Ordinal) == true;

    public static void StripHistory(MessagesRequest request)
    {
        // The reserved ID namespace also covers partially replayed download pairs.
        request.Messages.RemoveAll(message => message.Content.Blocks is { } blocks
            && blocks.RemoveAll(block => block switch
            {
                { Type: "mcp_tool_use", ServerName: Server } => IsDownload(block.Id, block.Name),
                { Type: "mcp_tool_result" } => OwnsId(block.ToolUseId),
                _ => false
            }) > 0 && blocks.Count == 0);
    }

    internal sealed class Turn(GatewayCall call)
    {
        private readonly IGeneratedFilesProvider? provider = call.Get<IGeneratedFilesProvider>();
        private readonly Dictionary<int, MessageContentBlock> pending = [];
        private readonly Dictionary<string, File> files = new(StringComparer.Ordinal);
        private sealed record File(string Id, string? Filename, string? MediaType);

        public void Observe(MessageStreamPart part)
        {
            if (provider is null || files.Count >= FileLimit) return;
            if (part.Type == "message_start") pending.Clear();
            if (part.Index is not { } index) return;
            if (part is { Type: "content_block_start", ContentBlock.Type: "bash_code_execution_tool_result" or "code_execution_tool_result" })
                pending.TryAdd(index, part.ContentBlock);
            else if (part.Type == "content_block_stop" && pending.Remove(index, out var block)) Observe(block);
        }

        private void Observe(MessageContentBlock block)
        {
            if (provider is null || files.Count >= FileLimit || block.IsError == true
                || block.Content?.Raw is not { ValueKind: JsonValueKind.Object } result) return;
            var itemType = (block.Type, Field(result, "type")) switch
            {
                ("bash_code_execution_tool_result", "bash_code_execution_result") => "bash_code_execution_output",
                ("code_execution_tool_result", "code_execution_result" or "encrypted_code_execution_result") => "code_execution_output",
                _ => null
            };
            if (itemType is null || !result.TryGetProperty("content", out var entries) || entries.ValueKind != JsonValueKind.Array) return;
            foreach (var entry in entries.EnumerateArray())
            {
                var fileId = Field(entry, "file_id");
                if (Field(entry, "type") == itemType && AnthropicProvider.IsGeneratedFileId(fileId))
                    files.TryAdd(fileId!, new(fileId!, Field(entry, "filename") ?? Field(entry, "file_name"),
                        Field(entry, "media_type") ?? Field(entry, "mime_type")));
                if (files.Count >= FileLimit) break;
            }
        }

        public async IAsyncEnumerable<Download> DownloadAsync()
        {
            if (provider is null) yield break;
            var remaining = ByteLimit;
            foreach (var file in files.Values)
            {
                call.Ct.ThrowIfCancellationRequested();
                GeneratedFileMetadata? metadata = null;
                try { metadata = await provider.GetGeneratedFileAsync(file.Id, call.Headers, call.Ct); }
                catch (Exception error) when (Unavailable(error, call.Ct)) { /* Content headers can supply the missing metadata. */ }
                if (metadata is { Downloadable: false } || metadata?.SizeBytes > remaining) continue;

                byte[] bytes;
                string filename, media;
                try
                {
                    using var response = await provider.DownloadGeneratedFileAsync(file.Id, call.Headers, call.Ct);
                    bytes = await ReadBytesAsync(response, remaining, call.Ct);
                    var headers = response.Content.Headers;
                    var disposition = headers.ContentDisposition;
                    filename = Filename(disposition?.FileNameStar, disposition?.FileName, metadata?.Filename, file.Filename) ?? $"{file.Id}.bin";
                    media = SpecificMime(headers.ContentType?.MediaType) ?? SpecificMime(metadata?.MimeType) ?? SpecificMime(file.MediaType) ?? MediaType(filename);
                }
                catch (Exception error) when (Unavailable(error, call.Ct)) { continue; }

                var uri = $"urn:anthropic:container-file:{file.Id}";
                var input = JsonSerializer.SerializeToElement(new { file_id = file.Id, filename });
                var output = Result(call.ProviderId, bytes, media, uri,
                    JsonSerializer.SerializeToElement(new { file_id = file.Id, filename, media_type = media, uri, bytes = bytes.Length }));
                remaining -= bytes.Length;
                yield return new Download($"{IdPrefix}{Guid.NewGuid():N}", input, output);
                if (remaining == 0) yield break;
            }
        }

        public async Task<MessagesResponse> AppendAsync(MessagesResponse message)
        {
            foreach (var block in message.Content) Observe(block);
            await foreach (var artifact in DownloadAsync()) message.Content.AddRange(Blocks(artifact));
            return message;
        }

        public async IAsyncEnumerable<MessageStreamPart> AppendAsync(IAsyncEnumerable<MessageStreamPart> source)
        {
            var nextIndex = 0;
            var emitted = false;
            await foreach (var part in source.WithCancellation(call.Ct))
            {
                Observe(part);
                if (part.Index is { } index) nextIndex = Math.Max(nextIndex, index + 1);
                if (!emitted && (part is { Type: "message_delta", Delta.StopReason: not null } || part.Type == "message_stop"))
                {
                    emitted = true;
                    await foreach (var artifact in DownloadAsync())
                        foreach (var block in Blocks(artifact))
                        {
                            yield return new() { Type = "content_block_start", Index = nextIndex, ContentBlock = block };
                            yield return new() { Type = "content_block_stop", Index = nextIndex++ };
                        }
                }
                yield return part;
            }
        }
    }

    private static MessageContentBlock[] Blocks(Download artifact) =>
    [
        new() { Type = "mcp_tool_use", ServerName = Server, Name = ToolName, Id = artifact.Id, Input = artifact.Input },
        // Messages MCP tool results accept text, not an arbitrary MCP result object.
        new() { Type = "mcp_tool_result", ToolUseId = artifact.Id, IsError = false,
            Content = new MessagesContent(JsonSerializer.Serialize(artifact.Output, JsonSerializerOptions.Web)) }
    ];

    private static string? Field(JsonElement obj, string key) => obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Filename(params string?[] hints) => hints.Where(hint => !string.IsNullOrWhiteSpace(hint))
        .Select(hint => SafeFilename(hint!.Trim().Trim('"'))).FirstOrDefault(name => name is not ("file" or "." or ".."));

    private static string? SpecificMime(string? hint) => MediaTypeHeaderValue.TryParse(hint, out var value)
        && value.MediaType?.ToLowerInvariant() is { } mime && mime != "application/octet-stream" && !mime.Contains('*') ? mime : null;
}
