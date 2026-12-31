using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway;

internal static class ManagedAgentSteering
{
    private sealed record ManagedAgentInput([property: JsonPropertyName("submission_id")] Guid SubmissionId,
        string? Text, bool Cancel = false);

    // A false steering acknowledgment means no provider input was sent; a false
    // cancellation acknowledgment means it was not confirmed. Do not retry an ambiguous submission.
    private sealed record ManagedAgentAcceptance(bool Accepted);

    internal static Task<bool> TryCancelSessionRunAsync(GatewayCall call, Dictionary<string, JsonElement>? scoped)
    {
        if (call.ProviderId is not (OmnaraProvider.Id or LatentStackProvider.Id or SciSpaceProvider.Id or AuthoricProvider.Id or RushProvider.Id or XpanderProvider.Id) || scoped is null) return Task.FromResult(false);
        var options = NativeMediaOptions.Read(call.ProviderId, scoped.Where(pair => pair.Key == call.ProviderId || pair.Key == "providerOptions").ToDictionary(),
            new HashSet<string>(StringComparer.Ordinal));
        if (!options.ContainsKey("session_input")) return Task.FromResult(false);
        return TrySubmitAsync(call, JsonSerializer.SerializeToElement(options, JsonSerializerOptions.Web), async (current, token, submission, text) =>
        {
            if (current.ProviderId == OmnaraProvider.Id)
                return await current.Context.RequestServices.GetRequiredService<OmnaraProvider>().SteerAsync(token, current.NativeModel, submission, text, current.Ct);
            if (text is not null) throw new ContractException($"Only run cancellation is supported by this {current.ProviderId} session control.", 422);
            var services = current.Context.RequestServices;
            return current.ProviderId switch
            {
                AuthoricProvider.Id => await services.GetRequiredService<AuthoricProvider>().CancelAsync(token, current.NativeModel, current.Ct),
                RushProvider.Id => await services.GetRequiredService<RushProvider>().CancelAsync(token, current.NativeModel, current.Ct),
                XpanderProvider.Id => await services.GetRequiredService<XpanderProvider>().CancelAsync(token, current.NativeModel, current.Ct),
                SciSpaceProvider.Id => await services.GetRequiredService<SciSpaceProvider>().CancelAsync(token, current.NativeModel, current.Ct),
                _ => await services.GetRequiredService<LatentStackProvider>().CancelAsync(token, current.NativeModel, current.Ct)
            };
        });
    }

    public static async Task<bool> TrySubmitAsync(GatewayCall call, JsonElement options,
        Func<GatewayCall, string, Guid, string?, Task<bool>> submit)
    {
        if (options.ValueKind != JsonValueKind.Object || !options.TryGetProperty("session_input", out var operation)) return false;
        if (!options.TryGetProperty("session_reference", out var token) || token.ValueKind != JsonValueKind.String
            || options.TryGetProperty("session_id", out _))
            throw new ContractException("Provide a protected managed-agent session reference.");
        ManagedAgentInput? input;
        try { input = operation.Deserialize<ManagedAgentInput>(JsonSerializerOptions.Web); }
        catch (JsonException) { throw new ContractException("Invalid managed-agent session input."); }
        if (input is null || input.SubmissionId == Guid.Empty || (input.Cancel ? input.Text is not null
                : string.IsNullOrWhiteSpace(input.Text) || System.Text.Encoding.UTF8.GetByteCount(input.Text) > 512 * 1024))
            throw new ContractException("Provide a submission ID and a message or cancellation.");

        var accepted = await submit(call, token.GetString()!, input.SubmissionId, input.Text);
        call.Context.Response.Headers.CacheControl = "no-store";
        await call.Context.Response.WriteAsJsonAsync(new ManagedAgentAcceptance(accepted), call.Ct);
        return true;
    }
}
