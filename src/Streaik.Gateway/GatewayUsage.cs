using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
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
        public bool NativeGoogle { get; set; }
        public string? NativeModel { get; set; }

        public Task WriteAsync() => NativeGoogle
            ? context.Response.StatusCode is >= 200 and < 300 && !context.RequestAborted.IsCancellationRequested
                ? recorder.RecordNativeGoogleAsync(context.User, endpoint, Provider, NativeModel ?? Model, Usage, Cost, _clientName) : Task.CompletedTask
            : recorder.RecordAsync(context.User, endpoint, Provider, Model, Usage, Cost, _clientName);
    }

    internal static void TrackGoogle(GatewayCall call)
    {
        if (call.Context.RequestServices.GetService<UsageRecorder>() is not { } recorder ||
            call.Get<IChatBridgeProvider>() is not GoogleGeminiProvider google) return;

        google.NativeUsageObserver = (usage, cost, model) =>
        {
            if (GetCapture(call, recorder) is not { } capture) return;
            SetTarget(capture, call);
            capture.NativeGoogle = true;
            capture.NativeModel = model;
            capture.Usage = usage.ValueKind == JsonValueKind.Object ? usage.Clone() : default;
            capture.Cost = cost;
        };
    }

    internal static void Observe(GatewayCall call, object? usage, GatewayPrice? cost, JsonSerializerOptions? options)
    {
        if (call.ProviderId is "qevron" or "kittenml") cost = null;
        if (call.Context.Features.Get<Capture>() is { NativeGoogle: true } native &&
            native.Provider == call.ProviderId && native.Model == call.NativeModel)
        {
            // The endpoint may supply an estimate, but must never replace native usage with its projection.
            native.Cost ??= cost?.Amount;
            return;
        }
        if (usage is null && cost is null || call.Context.RequestServices.GetService<UsageRecorder>() is not { } recorder) return;

        var json = usage is null ? default : UsagePayload.Serialize(usage, options ?? JsonSerializerOptions.Web);
        if (!UsagePayload.HasMeasurements(json))
        {
            // A chat finish can carry cost but no tokens for inline video. Keep the provider's measured media usage.
            if (call.ProviderId == PerplexityProvider.Id && call.Context.Features.Get<Capture>() is { } recorded
                && recorded.Provider == call.ProviderId && recorded.Model == call.NativeModel && UsagePayload.HasMeasurements(recorded.Usage))
            {
                recorded.Cost ??= cost?.Amount;
                return;
            }
            // These adapters report settled charges even when the provider supplies no token counters.
            if (cost is null || call.ProviderId is not ("evalmatch" or "fotohub" or NRouterProvider.Id or MorseProvider.Id or ViaProvider.Id
                or Streaik.Providers.DecisionsAPI.DecisionsApiProvider.Id or Streaik.Providers.Tako.TakoProvider.Id or PerplexityProvider.Id or FluenceProvider.Id)) return;
            json = JsonSerializer.SerializeToElement(new { });
        }
        if (GetCapture(call, recorder) is not { } capture) return;
        SetTarget(capture, call);
        capture.NativeGoogle = false;
        capture.Usage = json.Clone();
        capture.Cost = cost?.Amount;
    }

    private static Capture? GetCapture(GatewayCall call, UsageRecorder recorder)
    {
        if (call.Context.Features.Get<Capture>() is { } existing) return existing;
        if (call.Context.GetEndpoint() is not RouteEndpoint { RoutePattern.RawText: { } path }) return null;
        var capture = new Capture(recorder, call.Context, path.StartsWith('/') ? path : "/" + path);
        call.Context.Features.Set(capture);
        call.Context.Response.OnCompleted(capture.WriteAsync);
        return capture;
    }

    private static void SetTarget(Capture capture, GatewayCall call)
    {
        capture.Provider = call.ProviderId;
        capture.Model = call.NativeModel;
    }
}
