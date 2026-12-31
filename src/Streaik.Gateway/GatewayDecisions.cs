using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers;
using Streaik.Providers.Decisions;
using Streaik.Providers.DecisionNode;
using Streaik.Providers.DecisionsAPI;
using Streaik.Providers.Nodion;
using Streaik.Providers.SovereignEG;
using Streaik.Providers.TensorX;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private static void MapDecisions(IEndpointRouteBuilder endpoints)
    {
        MapGatewayPost<OpenAIDecisionRequest>(endpoints, "/v1/decisions", OpenAIDecisionsAsync)
            .Produces<OpenAIDecisionResponse>(200, JsonMediaType);
        MapGatewayPost<DecisionRequest>(endpoints, "/api/decisions", SdkDecisionsAsync, Protocol.Vercel)
            .Produces<DecisionResponse>(200, JsonMediaType);
    }

    private static async Task OpenAIDecisionsAsync(HttpContext context)
    {
        var request = await ReadAsync<OpenAIDecisionRequest>(context, JsonSerializerOptions.Web);
        var call = new GatewayCall(context, request.Model);
        request.Model = call.NativeModel;
        var provider = call.Require<IDecisionsProvider>();
        if (provider is MixlayerProvider mixlayer)
        {
            var native = await mixlayer.DecideNativeAsync(request, call.Headers, call.Ct);
            call.ObserveUsage(MediaHttp.Property(native, "usage"));
            await context.Response.WriteAsJsonAsync(native, JsonSerializerOptions.Web, call.Ct);
            return;
        }
        if (provider is ExperientialLabsProvider experiential)
        {
            var native = await experiential.DecideNativeAsync(request, call.Headers, call.Ct);
            var experientialUsage = MediaHttp.Property(native, "usage");
            call.ObserveUsage(experientialUsage, GatewayPricing.Reported(call.ProviderId, experientialUsage));
            await context.Response.WriteAsJsonAsync(native, JsonSerializerOptions.Web, call.Ct);
            return;
        }
        if (provider is SovereignEGProvider sovereign)
        {
            var native = await sovereign.DecideNativeAsync(request, call.Headers, call.Ct);
            call.ObserveUsage(native.GetProperty("usage").Deserialize<OpenAIDecisionUsage>(JsonSerializerOptions.Web));
            await context.Response.WriteAsJsonAsync(native, JsonSerializerOptions.Web, call.Ct);
            return;
        }

        if ((provider as DirectSystemOneProvider ?? (provider as NodionProvider)?.DecisionAdapter
            ?? (provider as CommandCodeProvider)?.DecisionAdapter
            ?? (provider as SferenceProvider)?.DecisionAdapter
            ?? (provider as SiemaAIProvider)?.DecisionAdapter
            ?? (provider as FluenceProvider)?.DecisionAdapter
            ?? (provider as CicoraProvider)?.DecisionAdapter(request.AdditionalProperties, call.Headers)
            ?? (provider as LunaRouteProvider)?.DecisionAdapter
            ?? (provider as TensorXProvider)?.DecisionAdapter ?? (provider as OlaverseLabProvider)?.DecisionAdapter) is { } hosted)
        {
            var decision = await hosted.DecideWithMetadataAsync(request, call.Headers, call.Ct);
            foreach (var (name, value) in decision.Headers)
                if (hosted.IsTrackingHeader(name) && value is not null) context.Response.Headers[name] = value;
            var hostedMetadata = decision.Response.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>();
            call.ObserveUsage(provider is HindsightProvider or NodionProvider or SiemaAIProvider or OlaverseLabProvider ? MediaHttp.Property(hostedMetadata?.GetValueOrDefault(call.ProviderId) ?? default, "usage")
                : (object?)decision.Usage, GatewayPricing.Cost(hostedMetadata));
            await context.Response.WriteAsJsonAsync(decision.Response, JsonSerializerOptions.Web, call.Ct);
            return;
        }

        var result = await provider.DecideAsync(request, call.Headers, call.Ct);
        if (provider is NRouterProvider or Streaik.Providers.CARouter.CARouterProvider && result.AdditionalProperties is { } nrFields)
        {
            var fields = nrFields["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>()!;
            call.ObserveUsage(MediaHttp.Property(fields[call.ProviderId], "usage"), GatewayPricing.Cost(fields));
            await context.Response.WriteAsJsonAsync(result, JsonSerializerOptions.Web, call.Ct);
            return;
        }
        if (provider is HopscotchLabsProvider && result.AdditionalProperties is { } hopFields)
        {
            var fields = hopFields["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>()!;
            var native = MediaHttp.ToObject(fields[call.ProviderId]);
            native["providerMetadata"] = MediaHttp.Copy(hopFields["providerMetadata"]);
            call.ObserveUsage(result.Usage, GatewayPricing.Cost(fields));
            await context.Response.WriteAsJsonAsync(native, JsonSerializerOptions.Web, call.Ct);
            return;
        }
        if (provider is OpenCodeInferenceProvider && result.AdditionalProperties?.GetValueOrDefault("providerMetadata")
            is { ValueKind: JsonValueKind.Object } openCodeMetadata
            && MediaHttp.Property(openCodeMetadata, call.ProviderId) is { ValueKind: JsonValueKind.Object } openCodeRaw)
        {
            var nativeUsage = MediaHttp.Property(openCodeRaw, "usage");
            var wire = MediaHttp.ToObject(openCodeRaw);
            wire["providerMetadata"] = System.Text.Json.Nodes.JsonNode.Parse(openCodeMetadata.GetRawText());
            call.ObserveUsage(nativeUsage, GatewayPricing.Reported(call.ProviderId, nativeUsage));
            await context.Response.WriteAsJsonAsync(wire, JsonSerializerOptions.Web, call.Ct);
            return;
        }
        object? usage = result.Usage;
        if (call.ProviderId is NurionProvider.Id or Db60Provider.Id or NoirdocProvider.Id
            && result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } meta
            && MediaHttp.NativeUsage(MediaHttp.Property(meta, call.ProviderId)) is { } counters) usage = counters;
        var cost = GatewayPricing.NativeDecisionCost(call, result.Model, result.Usage?.InputTokens);
        if (provider is AIANDProvider && result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } receipt)
            cost = GatewayPricing.Cost(receipt.Deserialize<Dictionary<string, JsonElement>>());
        else GatewayPricing.RemoveNativeCost(result.AdditionalProperties);
        if (provider is CortecsProvider && result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } cortecs)
        {
            var fields = GatewayPricing.AttachReportedUsage(call.ProviderId, cortecs.Deserialize<Dictionary<string, JsonElement>>());
            var reportedUsage = MediaHttp.Property(MediaHttp.Property(cortecs, call.ProviderId), "usage");
            if (reportedUsage.ValueKind == JsonValueKind.Object) usage = reportedUsage;
            cost = GatewayPricing.Cost(fields);
            result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(fields);
        }
        if (call.ProviderId == CheaperInferenceProvider.Id)
            cost = CheaperInferenceProvider.BilledCost(result.AdditionalProperties) is { } billed ? new(billed)
                : await GatewayPricing.CheaperInputEstimateAsync(call, result.Model, "decision", result.Usage?.InputTokens);
        if (call.ProviderId == PerplexityProvider.Id && result.AdditionalProperties is { } perplexity
            && perplexity.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } nativeMetadata)
        {
            var raw = MediaHttp.Property(nativeMetadata, PerplexityProvider.Id);
            if (PerplexityProvider.DecisionCost(result.Model, raw) is { } amount) cost = new(amount);
            perplexity["providerMetadata"] = JsonSerializer.SerializeToElement(GatewayPricing.Attach(nativeMetadata.Deserialize<Dictionary<string, JsonElement>>(), cost));
        }
        if (call.ProviderId == FastRouterProvider.Id && result.AdditionalProperties is { } fastRouterExtras
            && fastRouterExtras.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } fastRouterMetadata)
        {
            var fields = fastRouterMetadata.Deserialize<Dictionary<string, JsonElement>>()!;
            var native = fields.GetValueOrDefault(call.ProviderId);
            cost = await GatewayPricing.FastRouterDecisionCostAsync(call, native, FastRouterProvider.DecisionInputTokens(native));
            usage = FastRouterProvider.DecisionTelemetry(native);
            fastRouterExtras["providerMetadata"] = JsonSerializer.SerializeToElement(GatewayPricing.Attach(fields, cost));
        }
        if (call.ProviderId is DecisionNodeProvider.Id or DecisionsApiProvider.Id or TarkaProvider.Id && result.AdditionalProperties is { } extras
            && extras.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } decisionMetadata)
        {
            var decisionFields = decisionMetadata.Deserialize<Dictionary<string, JsonElement>>()!;
            if (provider is TarkaProvider) usage = MediaHttp.Property(decisionFields.GetValueOrDefault(call.ProviderId), "usage");
            cost = GatewayPricing.ReportedDecisionCost(call.ProviderId, decisionFields.GetValueOrDefault(call.ProviderId));
            extras["providerMetadata"] = JsonSerializer.SerializeToElement(GatewayPricing.Attach(decisionFields, cost));
        }
        if (call.ProviderId == "google" && GatewayPricing.CostMetadata(cost) is { } metadata)
            (result.AdditionalProperties ??= new())["providerMetadata"] = JsonSerializer.SerializeToElement(metadata);
        call.ObserveUsage(usage, cost);
        await context.Response.WriteAsJsonAsync(result, JsonSerializerOptions.Web, call.Ct);
    }

    private static async Task SdkDecisionsAsync(HttpContext context)
    {
        var request = await ReadAsync<DecisionRequest>(context, JsonSerializerOptions.Web);
        var call = new GatewayCall(context, request.Model);
        request.Model = call.NativeModel;

        call.ApplySdkHeaders(request.Headers);
        var result = await call.Require<IDecisionsProvider>().DecideAsync(request, call.Headers, call.Ct);
        result.ProviderMetadata = GatewayPricing.Decision(call, result);
        if (call.ProviderId == FastRouterProvider.Id && GatewayPricing.Cost(result.ProviderMetadata) is null)
            result.ProviderMetadata = GatewayPricing.Attach(result.ProviderMetadata, await GatewayPricing.FastRouterDecisionCostAsync(call,
                result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) ?? default, result.Usage?.InputTokens));
        if (call.ProviderId == CheaperInferenceProvider.Id && GatewayPricing.Cost(result.ProviderMetadata) is null)
            result.ProviderMetadata = GatewayPricing.Attach(result.ProviderMetadata,
                await GatewayPricing.CheaperInputEstimateAsync(call, null, "decision", result.Usage?.InputTokens));
        call.ObserveUsage(call.ProviderId is AIANDProvider.Id or HindsightProvider.Id or NodionProvider.Id or SiemaAIProvider.Id or OlaverseLabProvider.Id or TarkaProvider.Id or NRouterProvider.Id
            or NurionProvider.Id or Db60Provider.Id or NoirdocProvider.Id or "carouter" or "mixlayer"
            ? MediaHttp.Property(result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) ?? default, "usage")
            : (object?)result.Usage, GatewayPricing.Cost(result.ProviderMetadata));
        await context.Response.WriteAsJsonAsync(result, JsonSerializerOptions.Web, call.Ct);
    }
}
