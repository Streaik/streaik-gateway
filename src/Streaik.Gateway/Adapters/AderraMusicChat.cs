using System.Text.Json;
using Streaik.Providers;
using Streaik.Providers.Aderra;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private static Task AderraMusicChatAsync(GatewayCall call, ChatRequest request)
    {
        var provider = (AderraProvider)call.Require<IModelListingProvider>();
        var user = request.Messages.LastOrDefault(message => message.Role == Role.user)
            ?? throw new ContractException("Aderra music requires a user turn.");
        var files = user.Parts.OfType<FileUIPart>().ToArray();
        if (files.Length > 1 || files.Any(file => file.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
            || user.Parts.Any(part => part is not (TextUIPart or FileUIPart)))
            throw new ContractException("Use text and one optional inspiration image. Pass tracks and task references using Aderra options.", 422);
        return call.WriteVercelStreamAsync(Parts());

        async IAsyncEnumerable<UIMessagePart> Parts()
        {
            var prompt = string.Join('\n', user.Parts.OfType<TextUIPart>().Select(part => part.Text));
            var result = await provider.GenerateMusicAsync(call.NativeModel, prompt, files.FirstOrDefault()?.Url, request.ProviderMetadata, call.Headers, call.Ct);
            var metadata = new Dictionary<string, JsonElement> { [AderraProvider.Id] = result.Raw };
            yield return new StartStepUIPart();
            foreach (var part in MediaResult("audio_generation", "Generate music", new { model = call.NativeModel }, result.Content, metadata)) yield return part;
            yield return new FinishUIPart { FinishReason = "tool-calls", MessageMetadata = new()
                { Model = call.Model, Timestamp = DateTimeOffset.UtcNow, Usage = new(), ProviderMetadata = metadata } };
        }
    }
}
