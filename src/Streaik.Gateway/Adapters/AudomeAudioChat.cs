using System.Text.Json;
using Streaik.Providers;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private static Task GeneratedAudioChatAsync(GatewayCall call, ChatRequest request, string type)
    {
        var provider = call.Require<IModelListingProvider>();
        var user = request.Messages.LastOrDefault(message => message.Role == Role.user);
        if (user is null || user.Parts.Any(part => part is not TextUIPart))
            throw new ContractException("Audio generation requires a text prompt. Set generation options in the provider configuration.", 422);
        var prompt = string.Join('\n', user.Parts.OfType<TextUIPart>().Select(part => part.Text));
        if (string.IsNullOrWhiteSpace(prompt) && provider is not CicoraProvider) throw new ContractException("Audio generation requires a nonempty prompt.", 422);
        return call.WriteVercelStreamAsync(Parts());

        async IAsyncEnumerable<UIMessagePart> Parts()
        {
            IEnumerable<object> audio;
            Dictionary<string, JsonElement>? metadata;
            if (provider is BytezProvider bytez)
                (audio, metadata) = await bytez.MusicAsync(call.NativeModel, prompt, request.ProviderMetadata, call.Headers, call.Ct);
            else if (provider is CicoraProvider cicora)
            {
                (audio, metadata) = await cicora.MusicAsync(call.NativeModel, prompt, request.ProviderMetadata, call.Headers, call.Ct);
                call.ObserveUsage(MediaHttp.NativeUsage(metadata[CicoraProvider.Id]), GatewayPricing.Cost(metadata));
            }
            else if (provider is FluenceProvider fluence)
            {
                (audio, metadata) = await fluence.MusicAsync(call.NativeModel, prompt, request.ProviderMetadata, call.Headers, call.Ct);
                call.ObserveUsage(null, GatewayPricing.Cost(metadata));
            }
            else
            {
                var result = await ((AudomeProvider)provider).GenerateAudioAsync(call.NativeModel, type, prompt, request.ProviderMetadata, call.Headers, call.Ct);
                var cost = GatewayPricing.Reported(AudomeProvider.Id, result.Usage);
                metadata = GatewayPricing.Attach(new Dictionary<string, JsonElement> { [AudomeProvider.Id] = result.Result }, cost);
                audio = result.Audio;
                call.ObserveUsage(result.Usage, cost);
            }
            yield return new StartStepUIPart();
            foreach (var part in MediaResult("audio_generation", type == "music" ? "Generate music" : "Generate sound effects",
                new { model = call.NativeModel }, audio, metadata)) yield return part;
            yield return new FinishUIPart { FinishReason = "tool-calls", MessageMetadata = new()
                { Model = call.Model, Timestamp = DateTimeOffset.UtcNow, Usage = new(), ProviderMetadata = metadata } };
        }
    }
}
