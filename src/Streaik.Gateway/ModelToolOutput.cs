using System.Text;
using System.Text.Json;

namespace Streaik.Gateway;

internal static class ModelToolOutput
{
    // Native Responses wraps completed MCP results in a JSON string on the wire.
    public static string Serialized(string value)
    {
        if (!value.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)) return value;
        try
        {
            using var document = JsonDocument.Parse(value);
            var projected = Text(document.RootElement);
            return projected == document.RootElement.GetRawText() ? value : projected;
        }
        catch (JsonException) { return value; }
    }

    public static string Text(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return value.GetString()!;
        if (value.ValueKind != JsonValueKind.Object) return value.GetRawText();
        var field = Property(value, "content").ValueKind == JsonValueKind.Array ? "content" : "contents";
        if (Property(value, field) is not { ValueKind: JsonValueKind.Array } contents) return value.GetRawText();

        var read = field == "contents";
        var textResources = new HashSet<(string Uri, string? Mime)>();
        foreach (var block in contents.EnumerateArray())
        {
            var resource = Resource(block, read);
            if (Identity(resource) is { } key && Property(resource, "text").ValueKind == JsonValueKind.String
                && Property(resource, "blob").ValueKind == JsonValueKind.Undefined) textResources.Add(key);
        }
        if (textResources.Count == 0) return value.GetRawText();

        bool Redundant(JsonElement block)
        {
            var resource = Resource(block, read);
            return Property(resource, "blob").ValueKind == JsonValueKind.String && Property(resource, "text").ValueKind == JsonValueKind.Undefined
                && Identity(resource) is { } key && textResources.Contains(key);
        }
        if (!contents.EnumerateArray().Any(Redundant)) return value.GetRawText();

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject())
            {
                if (!property.NameEquals(field)) { property.WriteTo(writer); continue; }
                writer.WriteStartArray(field);
                foreach (var block in contents.EnumerateArray())
                    if (!Redundant(block)) block.WriteTo(writer);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static JsonElement Resource(JsonElement block, bool read) => read ? block
        : Property(block, "type").ValueKind == JsonValueKind.String && Property(block, "type").ValueEquals("resource") ? Property(block, "resource") : default;

    private static (string Uri, string? Mime)? Identity(JsonElement value) => Property(value, "uri") is { ValueKind: JsonValueKind.String } uri
        && uri.GetString() is { Length: > 0 } name
        ? (name, Property(value, "mimeType") is { ValueKind: JsonValueKind.String } mime ? mime.GetString()!.Trim().ToLowerInvariant() : null) : null;

    private static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field)
        ? field : default;
}
