using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Catalog;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Providers;
using Streaik.Providers.Abliteration;
using Streaik.Providers.Mistral;
using Streaik.Providers.Veralens;
using Streaik.Responses;

namespace Streaik.Gateway;

internal readonly record struct GatewayPrice(decimal Amount);

internal static partial class GatewayPricing
{
    private static readonly ConcurrentDictionary<string, JsonObject> Catalog = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public static ModelPricing? Rates(string provider, string model, string? modelType = null, string? variant = null)
    {
        // The ASR entry shares the language model ID but is billed by audio duration, not tokens.
        if (provider == SoynadeProvider.Id && modelType == "transcription") return null;
        if (RateCard(provider, model, variant) is not { } price || price["input"] is null || price["output"] is null) return null;
        var rates = price.Deserialize<ModelPricing>(Json);
        // The catalog's Luna rates are for chat. Decisions charge only for input.
        return rates is not null && provider == "openai" && modelType == "decision" && (model is "gpt-6-luna" or "openai/gpt-6-luna")
            ? new ModelPricing { Input = rates.Input, Output = 0 } : rates;
    }

    private static JsonObject? RateCard(string provider, string model, string? variant = null)
    {
        if (provider is AIANDProvider.Id or QevronProvider.Id or KittenMLProvider.Id) return null;
        // Noirdoc publishes EUR per managed route, not a USD rate per public ID.
        if (provider is NoirdocProvider.Id or NurionProvider.Id) return null;
        // Never interpret CARouter's CAD or Aditya's INR catalog prices as USD.
        if (provider is "carouter" or Streaik.Providers.Aditya.AdityaProvider.Id or EldrimProvider.Id or ModelRushProvider.Id or TrustRouteProvider.Id) return null;
        var data = Catalog.GetOrAdd(variant is null ? provider : $"{provider}/{variant}", id => ProviderCatalog.ReadPricing(id) ?? new());
        var qualified = model.StartsWith(provider + "/", StringComparison.Ordinal) ? model : $"{provider}/{model}";
        if (provider == "openai" && Streaik.Providers.OpenAI.OpenAIVoiceModels.Alias(qualified[(provider.Length + 1)..]) is { } voice)
            qualified = $"{provider}/{voice.Model}";
        // The two Mistral IDs share a rate card; leave the requested model ID unchanged for routing.
        if (provider == MistralProvider.Id && string.Equals(qualified, $"{MistralProvider.Id}/{MistralProvider.Medium35DottedAlias}", StringComparison.OrdinalIgnoreCase))
            qualified = $"{MistralProvider.Id}/{MistralProvider.Medium35Model}";
        return (data[qualified] as JsonObject)?["pricing"] as JsonObject;
    }

    public static async ValueTask<GatewayPrice?> EstimateAsync(GatewayCall call, string? upstreamModel, object? usage, string? serviceTier = null)
    {
        if (call.ProviderId is OyuProvider.Id or BodhanAIProvider.Id or CicoraProvider.Id or NeuralwattProvider.Id) return null;
        if (call.ProviderId is AIANDProvider.Id or QevronProvider.Id or KittenMLProvider.Id) return null;
        if (call.ProviderId is FluenceProvider.Id or MeetWaveProvider.Id or SawtakArabiProvider.Id or LunaRouteProvider.Id or RucherioProvider.Id) return null;
        if (Reported(call.ProviderId, usage) is { } reported) return reported;
        // VIA and Morse settle per request. Webvines does not document a USD charge.
        if (call.ProviderId is ViaProvider.Id or MorseProvider.Id or WebvinesProvider.Id) return null;
        // Soynade checks original counter presence and audio inputs before protocol projections.
        if (call.ProviderId is SoynadeProvider.Id or VOXOProvider.Id or NeevCloudProvider.Id) return null;
        if (call.ProviderId is SiemaAIProvider.Id or "carouter") return null; // Only the request's reported amount is authoritative.
        var resolved = string.IsNullOrWhiteSpace(upstreamModel) || upstreamModel == call.Model ? call.NativeModel : upstreamModel;
        if (call.ProviderId == WaibeeProvider.Id && call.Get<IModelListingProvider>() is WaibeeProvider waibee && usage is not null)
        {
            var protocol = usage switch { ChatCompletionUsage => "chat", MessagesUsage => "messages", _ => "responses" };
            var counters = usage is JsonElement raw ? raw : JsonSerializer.SerializeToElement(usage, MediaHttp.Json);
            return await waibee.EstimateAsync(resolved, counters, protocol, call.Ct) is { } estimate ? new(estimate) : null;
        }
        if (call.ProviderId == WayMoreProvider.Id && usage is MessagesUsage messageUsage && call.Get<IModelListingProvider>() is WayMoreProvider wayMore)
            return await wayMore.MessageCostAsync(resolved, messageUsage, call.Ct) is { } messageCost ? new(messageCost) : null;
        if (call.ProviderId is LinkeAIProvider.Id or ProtoProvider.Id or HindsightProvider.Id or AltareProvider.Id or "gebai" or "fotohub" or "solheim" or PowerspringProvider.Id or HackrouterProvider.Id or HopscotchLabsProvider.Id
            or AuroraProvider.Id or LowRouterProvider.Id or NRouterProvider.Id) return null;
        // Native audio accounting requires the upstream modality and tier, not a projected chat token total.
        if (call.UsesProviderAudioPricing) return null;
        if (usage is JsonElement { ValueKind: JsonValueKind.Object } wire)
            usage = wire.Deserialize<ResponseUsage>(ResponseJson.Default);
        if (usage is ChatCompletionUsage { PromptTokensDetails: { } detail } && (detail.AudioTokens > 0 || detail.ImageTokens > 0 && call.ProviderId != "ezolabs"))
            return null;
        if (usage is ChatCompletionUsage { CompletionTokensDetails.AudioTokens: > 0 }
            || call.ProviderId is not ("anthropic" or AbliterationProvider.Id) && usage is MessagesUsage { ServerToolUse: not null }) return null;

        // Anthropic bills web search at $10 per 1,000 searches. Web fetch has no separate fee.
        // Code execution reports invocation counts, not billed sandbox time or free-tier usage.
        var toolCost = call.ProviderId switch
        {
            "anthropic" when usage is MessagesUsage { ServerToolUse.WebSearchRequests: > 0 } tools
                => tools.ServerToolUse!.WebSearchRequests!.Value * 0.01m,
            AbliterationProvider.Id => AbliterationToolCost(usage),
            _ => 0m
        };

        (int? Input, int? Output, int? Read, int? Write, bool IncludesCache) counts = usage switch
        {
            ChatCompletionUsage chat when chat.TotalTokens > 0 => (chat.PromptTokens, chat.CompletionTokens,
                chat.PromptTokensDetails?.CachedTokens, chat.PromptTokensDetails?.CacheWriteTokens, true),
            ResponseUsage responses => (responses.InputTokens, responses.OutputTokens,
                responses.InputTokensDetails?.CachedTokens, responses.InputTokensDetails?.CacheWriteTokens, true),
            MessagesUsage messages => (messages.InputTokens, messages.OutputTokens,
                messages.CacheReadInputTokens, messages.CacheCreationInputTokens, false),
            _ => default
        };
        if (counts.Input is not { } input || counts.Output is not { } output) return ToolCostOnly();
        if (call.ProviderId is "ezolabs" or TrueOpenProvider.Id or Db60Provider.Id)
        {
            // Both services cache automatically. A missing cached subset is not a confirmed zero.
            if (input > 0 && counts.Read is null || usage is ChatCompletionUsage turn && (long)input + output != turn.TotalTokens)
                return null;
        }
        if (call.ProviderId is AvernicProvider.Id or OlaverseLabProvider.Id && usage is ChatCompletionUsage tokens)
        {
            if ((long)input + output != tokens.TotalTokens) return null;
            if (call.ProviderId == AvernicProvider.Id)
            {
                // Avernic reports the cached subset directly on usage. Keep the native payload intact.
                if (tokens.AdditionalProperties?.GetValueOrDefault("cached_tokens") is not { ValueKind: JsonValueKind.Number } cached
                    || !cached.TryGetInt32(out var count) || counts.Read is { } nested && nested != count) return null;
                counts.Read = count;
            }
        }
        var read = counts.Read ?? 0;
        var write = counts.Write ?? 0;
        var uncached = input - (counts.IncludesCache ? (long)read + write : 0);
        if (uncached < 0 || output < 0 || read < 0 || write < 0 || uncached + output + read + write == 0) return ToolCostOnly();
        if (call.ProviderId == Db60Provider.Id)
        {
            // Never substitute a different model's rate or treat wallet credits as USD.
            if (write != 0 || usage is not (ChatCompletionUsage or MessagesUsage)) return null;
            if (resolved == "vyas" && read == 0 && usage is ChatCompletionUsage) return new((uncached + output) * 0.0000005m);
            if (Rates(call.ProviderId, resolved) is null) return null;
        }

        var rates = call.ProviderId == TogetherProvider.Id
            ? call.Get<IModelListingProvider>() is TogetherProvider together
                ? await together.ServerlessPricingAsync(call.NativeModel, upstreamModel, call.Ct) : null
            : (upstreamModel is null ? null : TurnRates(upstreamModel)) ?? TurnRates(call.NativeModel);
        if (call.ProviderId == Streaik.Providers.Mibyan.MibyanProvider.Id && call.Get<IModelListingProvider>() is Streaik.Providers.Mibyan.MibyanProvider mibyan)
        {
            if (usage is ChatCompletionUsage chatUsage && chatUsage.TotalTokens != (long)input + output
                || usage is ResponseUsage responseUsage && responseUsage.TotalTokens != (long)input + output) return null;
            var model = string.IsNullOrWhiteSpace(upstreamModel) ? call.NativeModel : upstreamModel;
            if (model == call.Model) model = call.NativeModel;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(call.Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try { rates = await mibyan.RatesAsync(model, timeout.Token); }
            catch (Exception ex) when (!call.Ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or OperationCanceledException or ProviderRequestException)
            {
                // Catalog availability must not determine whether an already-generated reply succeeds.
                return null;
            }
        }
        if (rates is null && call.Get<IModelListingProvider>() is InferenceAPIsProvider inferenceApis)
            rates = await inferenceApis.RatesAsync(call.NativeModel, call.Ct);
        if (call.ProviderId is EldrimProvider.Id or ModelRushProvider.Id)
        {
            if (usage is ChatCompletionUsage tokensUsed && tokensUsed.TotalTokens != (long)input + output) return null;
            if (call.EldrimModel is { } eldrim) rates = eldrim.Rates;
            else if (call.Get<IModelListingProvider>() is ModelRushProvider rush
                && (string.IsNullOrEmpty(upstreamModel) || upstreamModel == call.NativeModel || upstreamModel == call.Model))
                rates = await rush.TurnRatesAsync(call.NativeModel, call.Ct);
        }
        if (call.Get<IModelListingProvider>() is PerplexityProvider perplexity)
        {
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(call.Ct);
            lookup.CancelAfter(TimeSpan.FromSeconds(3));
            try { rates = await perplexity.RatesAsync(call.NativeModel, upstreamModel, lookup.Token); }
            catch (OperationCanceledException) when (!call.Ct.IsCancellationRequested) { rates = null; }
            if (rates is not null && upstreamModel is ("openai/gpt-6.3-astra" or "openai/gpt-6.2-astra") && input > 272_000)
                rates = new ModelPricing { Input = 16m / 1_000_000m, Output = 60m / 1_000_000m,
                    InputCacheRead = .8m / 1_000_000m, InputCacheWrite = 20m / 1_000_000m };
        }
        if (rates is null && call.ProviderId is ("arceeai" or "aionlabs" or "hyperbolic" or "eurouter" or LLM4AgentsProvider.Id or CheaperInferenceProvider.Id or SkytellsProvider.Id or OlaverseLabProvider.Id or PrimeIntellectProvider.Id) && call.Get<IModelListingProvider>() is { } listing)
        {
            // These providers publish rates via model discovery rather than the static catalog.
            ModelPricing? fallback = null;
            var prefix = call.ProviderId + "/";
            var upstreamId = upstreamModel?.StartsWith(prefix, StringComparison.Ordinal) == true ? upstreamModel[prefix.Length..] : upstreamModel;
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(call.Ct);
            lookup.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await foreach (var model in listing.ListModelsAsync(lookup.Token).WithCancellation(lookup.Token))
                {
                    if (model.Id == upstreamId && model.Pricing is not null) { rates = model.Pricing; break; }
                    if (model.Id == call.NativeModel) fallback = model.Pricing;
                }
            }
            catch (Exception ex) when (!call.Ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                // A rate-card failure should not fail a successful inference.
            }
            rates ??= fallback;
        }
        if (rates is null || (read > 0 && rates.InputCacheRead is null) || (write > 0 && rates.InputCacheWrite is null)) return ToolCostOnly();
        var multiplier = call.ProviderId == PerplexityProvider.Id ? serviceTier switch { "fast" or "priority" => 2m, "flex" => .5m, _ => 1m } : 1m;
        return new GatewayPrice(toolCost + multiplier * (uncached * rates.Input + output * rates.Output
            + read * (rates.InputCacheRead ?? 0) + write * (rates.InputCacheWrite ?? 0)));

        GatewayPrice? ToolCostOnly() => toolCost > 0 ? new GatewayPrice(toolCost) : null;

        ModelPricing? TurnRates(string model)
        {
            // Only use the tier reported by OpenAI. Never substitute standard rates for an unpriced tier.
            if (call.ProviderId == "openai" && serviceTier is not (null or "auto" or "default" or "standard"))
                return serviceTier is "flex" or "priority" ? Rates(call.ProviderId, model, variant: serviceTier) : null;
            if (call.ProviderId == TrueOpenProvider.Id && call.Get<IModelListingProvider>() is TrueOpenProvider trueOpen
                && trueOpen.Rates(model == call.Model ? call.NativeModel : model) is { } live) return live;
            var standard = Rates(call.ProviderId, model);
            if (call.ProviderId != "byteplus") return standard;
            var threshold = model is "deepseek-v3-2-251201" or "byteplus/deepseek-v3-2-251201" ? 32_000 : 128_000;
            return input > threshold && RateCard(call.ProviderId, model, "long_context") is { } variant
                ? variant.Deserialize<ModelPricing>(Json) ?? standard : standard;
        }
    }

    private static decimal AbliterationToolCost(object? usage)
    {
        if (usage is MessagesUsage { ServerToolUse: { } tools })
            return (Math.Max(0, tools.WebSearchRequests ?? 0) + (decimal)Math.Max(0, tools.WebFetchRequests ?? 0)) * 0.008m;
        var wire = usage switch
        {
            ResponseUsage response => response.AdditionalProperties?.GetValueOrDefault("server_tool_use") ?? default,
            ChatCompletionUsage chat => chat.AdditionalProperties?.GetValueOrDefault("server_tool_use") ?? default,
            _ => default
        };
        return (Count("web_search_requests") + (decimal)Count("web_fetch_requests")) * 0.008m;

        int Count(string name) => Property(wire, name) is { ValueKind: JsonValueKind.Number } value
            && value.TryGetInt32(out var count) && count > 0 ? count : 0;
    }

    public static GatewayPrice? Reported(string provider, object? usage)
    {
        var amount = provider switch
        {
            // Prefer the more precise unit when both are present, including a reported zero.
            SpaceXSIProvider.Id => UsageAmount("cost_in_usd_ticks") / 10_000_000_000m
                ?? UsageAmount("cost_in_nano_usd") / 1_000_000_000m,
            "cortecs" => UsageAmount("cost") / 1_000_000m,
            SiemaAIProvider.Id => SiemaAIProvider.Cost(UsageField("cost_micro_pln")),
            RendergridProvider.Id or MorseProvider.Id => UsageAmount("cost"),
            InferencePortAIProvider.Id => UsageAmount("payg_credits_charged"),
            CuddlerProvider.Id => UsageAmount("usd_micros") / 1_000_000m ?? UsageAmount("usd"),
            RetellAIProvider.Id => UsageAmount("combined_cost") / 100m,
            "openrouter" or "carouter" or "eurouter" or VeralensProvider.Id or AudomeProvider.Id or InferenceAPIsProvider.Id or AltareProvider.Id
                or OpenCodeConsoleProvider.Id or OpenCodeGoProvider.Id or ExperientialLabsProvider.Id or RunaiiProvider.Id => UsageAmount("cost"),
            Streaik.Providers.Kataleptic.KatalepticProvider.Id => UsageAmount("cost"),
            "deepinfra" => UsageAmount("estimated_cost"),
            PerplexityProvider.Id => PerplexityCost(UsageField("cost")),
            Streaik.Providers.Tako.TakoProvider.Id => UsageAmount("total_cost_usd"),
            _ => null
        };
        return amount is { } value ? new GatewayPrice(value) : null;

        decimal? UsageAmount(string field) => Amount(UsageField(field));
        JsonElement UsageField(string field) => usage switch
        {
            ChatCompletionUsage chat => chat.AdditionalProperties?.GetValueOrDefault(field) ?? default,
            ResponseUsage response => response.AdditionalProperties?.GetValueOrDefault(field) ?? default,
            MessagesUsage message => message.AdditionalProperties?.GetValueOrDefault(field) ?? default,
            JsonElement element => Property(element, field),
            _ => default
        };
    }

    private static decimal? PerplexityCost(JsonElement cost) => Property(cost, "currency") is { ValueKind: JsonValueKind.String } currency
        && currency.GetString() == "USD" ? Amount(Property(cost, "total_cost")) : null;

    internal static bool IsAurikoRoutingSummary(ChatCompletionUpdate part, ChatCompletionUsage? previous)
        => part.Usage is { } usage && part.Choices?.Any() != true && AurikoCost(previous) is not null && AurikoCost(usage) is null;

    private static decimal? AurikoCost(ChatCompletionUsage? usage)
        => Amount(usage?.AdditionalProperties?.GetValueOrDefault("estimated_cost") ?? default)
            ?? Amount(usage?.AdditionalProperties?.GetValueOrDefault("cost") ?? default);

    public static GatewayPrice? Cost(Dictionary<string, JsonElement>? metadata)
        => metadata?.TryGetValue("gateway", out var gateway) == true && gateway.ValueKind == JsonValueKind.Object
           && gateway.TryGetProperty("cost", out var cost) && Amount(cost) is { } amount
           ? new GatewayPrice(amount) : null;

    public static GatewayPrice? Cost(ResponseResult response)
        => Cost(response.Metadata?.ToDictionary(x => x.Key, x => JsonSerializer.SerializeToElement(x.Value, Json)));

    public static Dictionary<string, JsonElement>? CostMetadata(GatewayPrice? cost) => Attach((Dictionary<string, JsonElement>?)null, cost);

    public static Dictionary<string, JsonElement>? ChatMetadata(Dictionary<string, JsonElement>? extras)
        => extras?.TryGetValue("metadata", out var metadata) == true && metadata.ValueKind == JsonValueKind.Object
            ? metadata.Deserialize<Dictionary<string, JsonElement>>() : null;

    internal static decimal? Amount(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDecimal(out var number) && number >= 0 => number,
        JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && number >= 0 => number,
        _ => null
    };

    public static Dictionary<string, JsonElement>? Attach(Dictionary<string, JsonElement>? metadata, GatewayPrice? cost)
    {
        if (cost is null) return metadata;
        var gateway = metadata?.TryGetValue("gateway", out var prior) == true
            ? prior.ValueKind == JsonValueKind.Object ? JsonObject.Create(prior) : null : new JsonObject();
        if (gateway is null || (gateway.TryGetPropertyValue("cost", out var existing) && Amount(JsonSerializer.SerializeToElement(existing)) is not null)) return metadata;
        gateway["cost"] = cost.Value.Amount;

        (metadata ??= [])["gateway"] = JsonSerializer.SerializeToElement(gateway);
        return metadata;
    }

    public static void Attach(ResponseResult response, GatewayPrice? cost)
    {
        if (cost is null) return;
        var metadata = response.Metadata?.ToDictionary(x => x.Key, x => JsonSerializer.SerializeToElement(x.Value, Json));
        var enriched = Attach(metadata, cost);
        if (enriched?.TryGetValue("gateway", out var gateway) == true)
            (response.Metadata ??= [])["gateway"] = gateway;
    }

    public static Dictionary<string, JsonElement>? AttachChat(Dictionary<string, JsonElement>? extras, GatewayPrice? cost)
    {
        if (cost is null) return extras;
        Dictionary<string, JsonElement>? metadata = null;
        if (extras?.TryGetValue("metadata", out var prior) == true)
        {
            if (prior.ValueKind != JsonValueKind.Object) return extras;
            metadata = prior.Deserialize<Dictionary<string, JsonElement>>();
        }
        (extras ??= [])["metadata"] = JsonSerializer.SerializeToElement(Attach(metadata, cost));
        return extras;
    }
}
