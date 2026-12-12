using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Telemetry;

namespace Streaik.Gateway;

internal static class GatewayUsage
{
    private const string ClientNameHeader = "X-Streaik-Client-Name";

    private sealed class Capture(UsageRecorder recorder, HttpContext context, string endpoint)
    {
        private readonly string? _clientName = context.Request.Headers[ClientNameHeader] is { Count: 1 } values ? values[0] : null;
        public string Provider { get; set; } = null!;
        public string Model { get; set; } = null!;
        public JsonElement Usage { get; set; }
        public decimal? Cost { get; set; }

        public Task WriteAsync() => recorder.RecordAsync(context.User, endpoint, Provider, Model, Usage, Cost, _clientName);
    }

    internal static void Observe(GatewayCall call, object? usage, GatewayPrice? cost, JsonSerializerOptions? options)
    {
        if (usage is null || call.Context.RequestServices.GetService<UsageRecorder>() is not { } recorder ||
            call.Context.GetEndpoint() is not RouteEndpoint { RoutePattern.RawText: { } path }) return;

        // Serialize only the endpoint's usage DTO, never the response or provider metadata.
        var json = UsagePayload.Serialize(usage, options ?? JsonSerializerOptions.Web);
        if (!UsagePayload.HasMeasurements(json)) return;

        var capture = call.Context.Features.Get<Capture>();
        if (capture is null)
        {
            capture = new(recorder, call.Context, path.StartsWith('/') ? path : "/" + path);
            call.Context.Features.Set(capture);
            call.Context.Response.OnCompleted(capture.WriteAsync);
        }
        capture.Provider = call.ProviderId;
        capture.Model = call.NativeModel;
        capture.Usage = json.Clone();
        capture.Cost = cost?.Amount;
    }
}
