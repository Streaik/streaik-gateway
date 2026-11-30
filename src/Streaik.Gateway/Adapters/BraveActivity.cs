using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Gateway;

// Brave Answers reports search activity and entity art inside content deltas, not as client tool calls.
internal sealed class BraveActivity(GatewayCall call)
{
    private const string Search = "web_search";
    private readonly Queue<string> _pending = new();
    private readonly HashSet<string> _images = new(StringComparer.Ordinal);
    private string? _lastSearch;

    public async IAsyncEnumerable<UIMessagePart> PartsAsync(JsonElement events)
    {
        foreach (var entry in events.EnumerateArray())
        {
            var type = String(entry, "type");
            var data = Property(entry, "data");
            if (data.ValueKind == JsonValueKind.Undefined) continue;
            if (type == "queries")
            {
                var tool = Begin(data);
                _pending.Enqueue(tool.ToolCallId);
                yield return tool;
            }
            else if (type == "thinking")
            {
                var urls = Array(Property(data, "urls_selected")).Concat(Array(Property(data, "urls")))
                    .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!)
                    .Where(value => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (urls.Length == 0) continue;
                if (_pending.TryDequeue(out var pending)) _lastSearch = pending;
                if (_lastSearch is null)
                {
                    var tool = Begin(JsonSerializer.SerializeToElement(new { query = String(data, "query") }));
                    _lastSearch = tool.ToolCallId;
                    yield return tool;
                }
                yield return new ToolOutputAvailablePart { ToolCallId = _lastSearch, ProviderExecuted = true, Dynamic = true,
                    Output = new { urls }, ProviderMetadata = Metadata(type, data) };
            }
            else if (type == "enum_item")
            {
                foreach (var image in Array(Property(data, "images")))
                {
                    if (image.ValueKind != JsonValueKind.String || _images.Count >= 12 || !_images.Add(image.GetString()!)) continue;
                    if (await FetchImageAsync(image.GetString()!, data) is { } file) yield return file;
                }
            }
        }
    }

    private static ToolCallPart Begin(JsonElement data) => new() { ToolCallId = $"brave_search_{Guid.NewGuid():N}", ToolName = Search,
        Title = "Brave research search", Input = data.ValueKind == JsonValueKind.Object ? data : new { queries = data },
        ProviderExecuted = true, Dynamic = true, ProviderMetadata = Metadata("queries", data) };

    private async Task<FileUIPart?> FetchImageAsync(string url, JsonElement entity)
    {
        try
        {
            using var client = call.Context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(BraveProvider.Assets);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(call.Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(client, url, "image/png", 1024 * 1024, timeout.Token);
            if (data.Length == 0 || mime is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif" or "image/avif")) return null;
            return new FileUIPart { Url = $"data:{mime};base64,{data}", MediaType = mime,
                ProviderMetadata = new() { ["brave"] = new() { ["kind"] = "entity_image", ["raw"] = entity, ["origin_url"] = url } } };
        }
        catch (Exception ex) when (!call.Ct.IsCancellationRequested
            && ex is HttpRequestException or IOException or ProviderRequestException or OperationCanceledException) { return null; }
    }

    private static Dictionary<string, Dictionary<string, object>?> Metadata(string type, JsonElement raw)
        => new() { ["brave"] = new() { ["kind"] = type, ["raw"] = raw } };
}
