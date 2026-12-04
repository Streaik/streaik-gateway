using System.IO.Compression;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Streaik.Providers;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private const int MaxSkillUploadFiles = 500;
    private static async Task<HttpContent> ReadOpenAISkillUploadAsync(HttpRequest request, bool version, bool allowRootManifest, CancellationToken ct)
    {
        if (request.HasJsonContentType())
        {
            if (request.ContentLength > SkillArchiveLimits.MaxBytes) throw new ContractException("Skill upload is too large.", 413);
            var bytes = await ReadSkillBytesAsync(request.Body, SkillArchiveLimits.MaxBytes, ct);
            try
            {
                using var json = JsonDocument.Parse(bytes);
                var body = json.RootElement;
                if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("files", out var files) || !ValidSkillUploadFiles(files))
                    throw new ContractException("'files' must contain a skill ZIP or an array of up to 500 file strings.");
                if (version && body.TryGetProperty("default", out var flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new ContractException("'default' must be a boolean.");
                // OpenAI owns the representation of JSON file strings. Never interpret them as URLs or local paths.
                return JsonContent.Create(body.Clone());
            }
            catch (JsonException) { throw new ContractException("Invalid skill upload JSON."); }
        }

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new ContractException("Expected application/json or multipart/form-data with skill files.", 415);
        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 70) throw new ContractException("Invalid multipart boundary.");
        if (request.ContentLength > SkillArchiveLimits.MaxBytes + 4 * 1024 * 1024) throw new ContractException("Skill upload is too large.", 413);

        var filesToUpload = new List<(string Field, string Name, byte[] Bytes)>();
        var remaining = SkillArchiveLimits.MaxBytes;
        bool? setDefault = null;
        try
        {
            var reader = new MultipartReader(boundary, request.Body);
            while (await reader.ReadNextSectionAsync(ct) is { } part)
            {
                if (!ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var disposition))
                    throw new ContractException("Invalid skill upload part.");
                var field = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
                if (version && field == "default" && disposition.IsFormDisposition() && setDefault is null)
                {
                    var flag = Encoding.UTF8.GetString(await ReadSkillBytesAsync(part.Body, 16, ct));
                    setDefault = bool.TryParse(flag, out var value) ? value : throw new ContractException("'default' must be a boolean.");
                    continue;
                }
                if (field is not ("files" or "files[]") || !disposition.IsFileDisposition())
                    throw new ContractException("Send a ZIP or directory files in 'files'.");
                if (filesToUpload.Count == MaxSkillUploadFiles) throw new ContractException("The skill upload exceeds the file limit.", 413);
                var name = HeaderUtilities.RemoveQuotes(disposition.FileNameStar).Value ?? HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
                if (name is null || name.Length > 512 || name.Split('/').Any(piece => !ValidSkillSegment(piece) || piece.Contains(':')))
                    throw new ContractException("The skill upload contains an unsafe filename.");
                var bytes = await ReadSkillBytesAsync(part.Body, remaining, ct);
                remaining -= bytes.Length;
                filesToUpload.Add((field, name, bytes));
            }

            if (filesToUpload.Count == 0) throw new ContractException("Send at least one skill file in 'files'.");
            var first = filesToUpload[0];
            var zipFile = filesToUpload.Count == 1 && (first.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                || first.Bytes.AsSpan().StartsWith("PK\u0003\u0004"u8));
            if (zipFile)
            {
                using var zip = new ZipArchive(new MemoryStream(first.Bytes, writable: false), ZipArchiveMode.Read);
                ValidateSkillZip(zip, allowRootManifest);
            }
            else if (!filesToUpload.Any(file => file.Bytes.Length > 0 && file.Name.Split('/')[^1] == "SKILL.md")
                || filesToUpload.Select(file => file.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != filesToUpload.Count)
                throw new ContractException("The skill directory must contain SKILL.md and have no duplicate paths.");

            var multipart = new MultipartFormDataContent();
            foreach (var (field, name, bytes) in filesToUpload)
            {
                var file = new ByteArrayContent(bytes);
                file.Headers.ContentType = new(zipFile ? "application/zip" : "application/octet-stream");
                multipart.Add(file, field, zipFile ? "skill.zip" : name);
            }
            if (setDefault is { } flagValue) multipart.Add(new StringContent(flagValue ? "true" : "false"), "default");
            return multipart;
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            throw new ContractException("Invalid skill ZIP or multipart upload.");
        }
    }

    private static bool ValidSkillUploadFiles(JsonElement files) => files.ValueKind switch
    {
        JsonValueKind.String => !string.IsNullOrWhiteSpace(files.GetString()),
        JsonValueKind.Array => files.GetArrayLength() is > 0 and <= MaxSkillUploadFiles
            && files.EnumerateArray().All(file => file.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(file.GetString())),
        _ => false
    };

    private static async Task<byte[]> ReadSkillBytesAsync(Stream stream, int limit, CancellationToken ct)
    {
        using var data = new MemoryStream();
        var buffer = new byte[Math.Min(65536, limit + 1)];
        for (int read; (read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit + 1 - (int)data.Length)), ct)) != 0;)
        {
            if (data.Length + read > limit) throw new ContractException("Skill upload is too large.", 413);
            data.Write(buffer, 0, read);
        }
        return data.ToArray();
    }
}
