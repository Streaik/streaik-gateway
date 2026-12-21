using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    // API Chat keeps its existing response_format field. The new flat Responses
    // value and the legacy nested Chat Completions value both map at the boundary.
    private static JsonElement? StructuredFormat(object? source)
    {
        if (source is null) return null;
        var format = source is JsonElement json ? json : JsonSerializer.SerializeToElement(source, Web);
        if (format.ValueKind == JsonValueKind.Null) return null;
        if (format.ValueKind != JsonValueKind.Object || !format.TryGetProperty("type", out var kind)
            || kind.ValueKind != JsonValueKind.String)
            throw new ContractException("response_format must be an object with a type.");
        if (!kind.ValueEquals("json_schema")) return format;

        var fields = format;
        var nested = format.TryGetProperty("json_schema", out var legacy);
        if (nested) fields = legacy;
        if (fields.ValueKind != JsonValueKind.Object || !fields.TryGetProperty("name", out var name)
            || name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString())
            || !fields.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Object)
            throw new ContractException("response_format requires a schema name and object schema.");
        if (!nested) return format;
        var flat = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in fields.EnumerateObject()) flat[property.Name] = property.Value;
        flat["type"] = kind;
        return JsonSerializer.SerializeToElement(flat, Web);
    }

    internal static ChatCompletionResponseFormat? StructuredChatFormat(object? source)
    {
        var flat = StructuredFormat(source);
        if (flat is not { } format) return null;
        if (format.GetProperty("type").ValueEquals("json_schema"))
        {
            // Preserve any native extensions in existing Chat Completions requests.
            var original = source is JsonElement json ? json : JsonSerializer.SerializeToElement(source, Web);
            if (original.TryGetProperty("json_schema", out _)) format = original;
            else
            {
                var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in format.EnumerateObject())
                    if (property.Name != "type") fields[property.Name] = property.Value;
                format = JsonSerializer.SerializeToElement(new { type = "json_schema", json_schema = fields }, Web);
            }
        }
        try { return format.Deserialize<ChatCompletionResponseFormat>(Web); }
        catch (JsonException) { throw new ContractException("Invalid Chat Completions response_format."); }
    }

    private static void ApplyStructuredText(Streaik.Responses.ResponseRequest request, JsonElement format)
    {
        JsonElement? text = request.Text is null ? null : JsonSerializer.SerializeToElement(request.Text, Web);
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (text is { ValueKind: JsonValueKind.Object } options)
            foreach (var property in options.EnumerateObject())
                if (!property.Name.Equals("format", StringComparison.OrdinalIgnoreCase)) fields[property.Name] = property.Value;
        fields["format"] = format;
        request.Text = fields;
    }

    private static void ApplyStructuredMessages(MessagesRequest request, JsonElement format, string? effort)
    {
        if (format.GetProperty("type").ValueEquals("text")) return;
        if (!format.GetProperty("type").ValueEquals("json_schema"))
            throw new ContractException("Messages requires a JSON schema for structured output.", 422);
        if (format.TryGetProperty("strict", out var strict) && strict.ValueKind == JsonValueKind.False)
            throw new ContractException("Messages only supports strict structured output.", 422);
        var rawKey = request.AdditionalProperties?.Keys.FirstOrDefault(key => key.Equals("output_config", StringComparison.OrdinalIgnoreCase));
        if (rawKey is not null && request.AdditionalProperties!.Remove(rawKey, out var raw))
            request.OutputConfig = ReadNativeOption<MessagesOutputConfig>(raw, MessagesJson.Default, "output_config");
        var output = request.OutputConfig ??= new MessagesOutputConfig();
        output.Format = new MessagesOutputFormat { Type = "json_schema", Schema = format.GetProperty("schema") };
        if (request.Thinking?.Type == "adaptive" || request.AdditionalProperties?.GetValueOrDefault("thinking") is
            { ValueKind: JsonValueKind.Object } thinking && StringField(thinking, "type") == "adaptive")
            output.Effort ??= effort;
    }
}
