using System.Text.Json;
using Streaik.Providers.OrqAgentRuntime;
using Streaik.Responses;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static class OrqChatReplay
{
    private const string Provider = OrqAgentRuntimeProvider.Id;

    internal static Dictionary<string, JsonElement>? Options(ChatRequest request, string model)
    {
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (request.ProviderMetadata?.TryGetValue(Provider, out var supplied) == true)
        {
            if (supplied.ValueKind != JsonValueKind.Object) throw new ContractException($"providerMetadata.{Provider} must be an object.");
            foreach (var field in supplied.EnumerateObject()) options[field.Name] = field.Value;
        }

        // The last assistant turn is the only replay source. Explicit thread settings, including null, win.
        if (!options.ContainsKey("thread") && request.Messages.LastOrDefault(message => message.Role == Role.assistant)?.Metadata is { } history)
        {
            var native = Field(JsonSerializer.SerializeToElement(history), "providerMetadata");
            var scoped = Field(native, Provider);
            var thread = Field(scoped, "thread");
            if (Text(scoped, "deploymentKey") == model && thread.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                options["thread"] = thread;
        }
        return options.Count > 0 ? new() { [Provider] = JsonSerializer.SerializeToElement(options) } : null;
    }

    internal static IEnumerable<SourceDocumentPart> Sources(ResponseResult result)
    {
        if (result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is not { ValueKind: JsonValueKind.Object } metadata
            || Field(Field(metadata, Provider), "retrievals") is not { ValueKind: JsonValueKind.Array } retrievals) yield break;
        var index = 0;
        foreach (var retrieval in retrievals.EnumerateArray())
        {
            if (retrieval.ValueKind != JsonValueKind.Object) continue;
            var details = Field(retrieval, "metadata");
            var id = Text(retrieval, "id") ?? $"{result.Id}_source_{index++}";
            var filename = Text(details, "file_name") ?? id;
            var page = Field(details, "page_number");
            var mediaType = Text(details, "file_type");
            yield return new SourceDocumentPart
            {
                SourceId = id, Title = page.ValueKind == JsonValueKind.Number ? $"{filename} (page {page.GetRawText()})" : filename,
                Filename = filename, MediaType = mediaType?.Contains('/') == true ? mediaType : mediaType?.ToLowerInvariant() switch
                { "pdf" => "application/pdf", "txt" => "text/plain", _ => "application/octet-stream" },
                ProviderMetadata = new() { [Provider] = new Dictionary<string, object> { ["raw"] = retrieval } }
            };
        }
    }

    private static JsonElement Field(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    private static string? Text(JsonElement value, string name)
        => Field(value, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
}
