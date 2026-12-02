using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private sealed record ManagedAgentInput(string? Model,
        [property: JsonPropertyName("session_reference")] string? SessionReference,
        [property: JsonPropertyName("submission_id")] Guid SubmissionId, string? Text, bool Cancel = false);

    // A false acknowledgment always means no provider input was sent. Errors
    // from an attempted submission are deliberately not a signal to resend.
    private sealed record ManagedAgentAcceptance(bool Accepted);

    private static async Task SteerAsync(HttpContext context)
    {
        var input = await ReadAsync<ManagedAgentInput>(context, JsonSerializerOptions.Web);
        if (input.Model is not { Length: > 0 and <= 512 } || input.SessionReference is not { Length: > 0 and <= 8192 }
            || input.SubmissionId == Guid.Empty || (input.Cancel ? input.Text is not null
                : string.IsNullOrWhiteSpace(input.Text) || System.Text.Encoding.UTF8.GetByteCount(input.Text) > 512 * 1024))
            throw new ContractException("Provide a managed agent model, protected session reference, submission ID and message.");

        var call = new GatewayCall(context, input.Model);
        var accepted = OpenAIManagedAgents.Matches(call) ? await OpenAIManagedAgents.SubmitAsync(call, input.SessionReference, input.SubmissionId, input.Text)
            : ManagedAgents.Matches(call) ? await ManagedAgents.SubmitAsync(call, input.SessionReference, input.Text)
            : throw new ContractException("This model does not support steering.", 422);
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(new ManagedAgentAcceptance(accepted), call.Ct);
    }
}
