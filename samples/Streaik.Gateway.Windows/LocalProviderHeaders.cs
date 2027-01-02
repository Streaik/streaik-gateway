using System.Text.Json;

namespace Streaik.Windows.Hosting;

internal sealed class LocalProviderHeaders
{
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

    internal static LocalProviderHeaders Load(string? configuredPath)
    {
        var path = string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "streaik", "headers.json")
            : Path.GetFullPath(configuredPath, AppContext.BaseDirectory);
        var result = new LocalProviderHeaders();

        try
        {
            using var stream = File.OpenRead(path);
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw InvalidFile(path);

            foreach (var entry in json.RootElement.EnumerateObject())
            {
                var name = entry.Name;
                if (name.Length <= 6 || !name.StartsWith("x-", StringComparison.OrdinalIgnoreCase)
                    || !name.EndsWith("-key", StringComparison.OrdinalIgnoreCase)
                    || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                    || entry.Value.ValueKind != JsonValueKind.String
                    || entry.Value.GetString() is not { Length: > 0 } key
                    || key.Any(c => c <= ' ' || c >= '\x7f' || c == ',')
                    || !result._headers.TryAdd(name, key))
                    throw InvalidFile(path);
            }
        }
        catch (FileNotFoundException) when (string.IsNullOrWhiteSpace(configuredPath)) { }
        catch (DirectoryNotFoundException) when (string.IsNullOrWhiteSpace(configuredPath)) { }
        catch (JsonException) { throw InvalidFile(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Cannot read provider headers from '{path}'.");
        }

        return result;
    }

    internal void Apply(IHeaderDictionary requestHeaders)
    {
        foreach (var (name, key) in _headers)
            requestHeaders.TryAdd(name, key);
    }

    private static InvalidOperationException InvalidFile(string path) => new(
        $"Invalid provider headers in '{path}'. Use a JSON object of unique X-<provider>-Key names and nonempty key strings.");
}
