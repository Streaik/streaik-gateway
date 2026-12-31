using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Providers;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    // Field IDs are opaque and case sensitive. Never coerce quoted numbers or silently replace duplicate IDs.
    private static readonly JsonSerializerOptions ExtractionJson = new(JsonSerializerOptions.Web)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };

    private static async Task ExtractionsAsync(HttpContext context)
    {
        if (!context.Request.HasJsonContentType()) throw new ContractException("Expected application/json.", 415);
        ExtractionRequest request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<ExtractionRequest>(ExtractionJson, context.RequestAborted)
                ?? throw new JsonException();
        }
        catch (UnsupportedExtractionFieldException)
        {
            throw new ContractException("Experimental_ExtractionUnsupportedFieldTypeError: unsupported extraction field type.", 422);
        }
        catch (JsonException) { throw new ContractException("InvalidArgumentError: invalid V4 extraction request."); }

        var call = new GatewayCall(context, request.Model);
        var result = await RunExtractionAsync(call, request);
        await context.Response.WriteAsJsonAsync(result, ExtractionJson, call.Ct);
    }

    private static async Task<ExtractionResponse> RunExtractionAsync(GatewayCall call, ExtractionRequest request)
    {
        call.ApplySdkHeaders(request.Headers);
        if (call.NativeModel == "extract" && call.Get<IModelListingProvider>() is CloudRakerProvider cloudRaker)
            return await cloudRaker.ExtractAsync(request, call.Headers, call.Ct);
        if (call.Get<IModelListingProvider>() is LunaRouteProvider luna)
        {
            var result = await luna.ExtractAsync(call.NativeModel, request, call.Headers, call.Ct);
            call.ObserveUsage(MediaHttp.Property(result.ProviderMetadata![call.ProviderId], "usage"));
            return result;
        }
        if (call.ProviderId == FluenceProvider.Id && FluenceProvider.IsExtraction(call.NativeModel)
            && call.Get<IModelListingProvider>() is FluenceProvider fluence)
        {
            var result = await fluence.ExtractAsync(call.NativeModel, request, call.Headers, call.Ct);
            call.ObserveUsage(MediaHttp.Property(result.ProviderMetadata![call.ProviderId], "usage"), GatewayPricing.Cost(result.ProviderMetadata));
            return result;
        }
        var chat = VercelAdapter.ExtractionPrompt(call, request);
        await call.ResolveCatalogModelAsync(vercel: true);
        return await VercelAdapter.ExtractAsync(call, chat, request);
    }
}
