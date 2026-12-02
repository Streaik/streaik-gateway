using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace Streaik.Gateway;

internal static class ManagedAgentSteering
{
    private sealed record ManagedAgentInput([property: JsonPropertyName("submission_id")] Guid SubmissionId,
        string? Text, bool Cancel = false);

    // A false acknowledgment always means no provider input was sent. Errors
    // from an attempted submission are deliberately not a signal to resend.
    private sealed record ManagedAgentAcceptance(bool Accepted);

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
