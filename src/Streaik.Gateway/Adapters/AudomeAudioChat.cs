using System.Text.Json;
using Streaik.Providers;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private static Task AudomeAudioChatAsync(GatewayCall call, ChatRequest request, string type)
    {
        var provider = (AudomeProvider)call.Require<IModelListingProvider>();
        var user = request.Messages.LastOrDefault(message => message.Role == Role.user);
        if (user is null || user.Parts.Any(part => part is not TextUIPart))
            throw new ContractException("Audome audio generation requires a text prompt. Set generation options in the provider configuration.", 422);
        var prompt = string.Join('\n', user.Parts.OfType<TextUIPart>().Select(part => part.Text));
        if (string.IsNullOrWhiteSpace(prompt)) throw new ContractException("Audome audio generation requires a nonempty prompt.", 422);
        return call.WriteVercelStreamAsync(Parts());

        async IAsyncEnumerable<UIMessagePart> Parts()
        {
            var result = await provider.GenerateAudioAsync(call.NativeModel, type, prompt, request.ProviderMetadata, call.Headers, call.Ct);
            var cost = GatewayPricing.Reported(AudomeProvider.Id, result.Usage);
            var metadata = GatewayPricing.Attach(new Dictionary<string, JsonElement> { [AudomeProvider.Id] = result.Result }, cost);
            call.ObserveUsage(result.Usage, cost);
            yield return new StartStepUIPart();
            foreach (var part in MediaResult("audio_generation", type == "music" ? "Generate music" : "Generate sound effects",
                new { model = call.NativeModel }, result.Audio, metadata)) yield return part;
            yield return new FinishUIPart { FinishReason = "tool-calls", MessageMetadata = new()
                { Model = call.Model, Timestamp = DateTimeOffset.UtcNow, Usage = new(), ProviderMetadata = metadata } };
        }
    }
}
