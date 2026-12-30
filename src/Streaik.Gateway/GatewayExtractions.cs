using System.Text.Json;
using Microsoft.AspNetCore.Http;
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
        call.ApplySdkHeaders(request.Headers);
        var chat = VercelAdapter.ExtractionPrompt(call, request);
        await call.ResolveCatalogModelAsync(vercel: true);
        var result = await VercelAdapter.ExtractAsync(call, chat, request);
        await context.Response.WriteAsJsonAsync(result, ExtractionJson, call.Ct);
    }
}
