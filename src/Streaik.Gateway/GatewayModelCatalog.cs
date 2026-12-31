using Streaik.OpenAI.Models;
using Streaik.Providers;
using Streaik.Providers.Anthropic;
using Streaik.Providers.OpenAI;

namespace Streaik.Gateway;

internal static class GatewayModelCatalog
{
    internal static IAsyncEnumerable<Model> ListAsync(IModelListingProvider provider, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => provider switch
        {
            AnthropicProvider anthropic => anthropic.ListModelsAsync(headers, ct),
            OpenAIProvider openai => openai.ListModelsAsync(headers, ct),
            TrustRouteProvider trustRoute => trustRoute.ListModelsAsync(headers, ct),
            NeevCloudProvider neev => neev.ListModelsAsync(headers, ct),
            _ => provider.ListModelsAsync(ct)
        };

    internal static Model Describe(Model source, string provider, string? type = null)
    {
        // Some listings yield cached entries. Never qualify their IDs or normalize their tags in place.
        var model = new Model
        {
            Id = source.Id, Object = source.Object, Created = source.Created, OwnedBy = source.OwnedBy ?? provider,
            Name = source.Name, Description = source.Description, ContextWindow = source.ContextWindow,
            MaxTokens = source.MaxTokens, Type = source.Type, Tags = source.Tags, Pricing = source.Pricing,
            ShutdownDate = source.ShutdownDate
        };
        GatewayModelMetadata.Normalize(model, provider);
        if (type is not null) model.Type = type;
        model.Id = $"{provider}/{model.Id}";
        model.Name = (model.Name ?? model.Id).Replace(" · ", " ", StringComparison.Ordinal);
        // Inferway's credential-scoped rate card can be non-USD or tiered. Do not substitute unrelated USD rates.
        if (provider is not (InferwayProvider.Id or Streaik.Providers.VidmanAI.VidmanAIProvider.Id or Streaik.Providers.PDFluent.PDFluentProvider.Id
            or OpenCodeConsoleProvider.Id or OpenCodeGoProvider.Id or LinkeAIProvider.Id or ProtoProvider.Id or HindsightProvider.Id))
            model.Pricing ??= GatewayPricing.Rates(provider, model.Id, model.Type);
        return model;
    }
}
