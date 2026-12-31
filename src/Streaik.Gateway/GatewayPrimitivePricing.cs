using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Providers;
using Streaik.Providers.DecisionNode;
using Streaik.Providers.DecisionsAPI;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class GatewayPricing
{
    // Provider metadata is retained as-is. Only documented USD fields are promoted to gateway.cost.
    private static JsonElement Property(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static JsonElement Native(Dictionary<string, JsonElement>? metadata, string provider)
        => metadata?.GetValueOrDefault(provider) ?? default;

    private static GatewayPrice? Scale(decimal? units, decimal? rate)
    {
        if (units is not >= 0 || rate is not >= 0) return null;
        try { return new GatewayPrice(units.Value * rate.Value); }
        catch (OverflowException) { return null; } // An invalid meter must not fail successful inference.
    }

    // The catalog's existing `pricing.input` is per second for these models, not per token.
    public static Dictionary<string, JsonElement>? Transcription(GatewayCall call, Dictionary<string, JsonElement>? metadata)
    {
        if (Cost(metadata) is not null) return metadata;
        var native = Native(metadata, call.ProviderId);
        var cost = call.ProviderId switch
        {
            "gladia" when call.NativeModel is "solaria-1" or "solaria-3" => Scale(
                Amount(Property(Property(native, "metadata"), "billing_time")), CatalogInput(call.ProviderId, call.NativeModel)),
            "openrouter" => Reported(call.ProviderId, native), // Transcription adapter stores the usage object directly.
            AudomeProvider.Id => Reported(call.ProviderId, Property(native, "usage")),
            // Voxtral's catalog rate is per audio minute; the API reports seconds.
            "mistral" when call.NativeModel is "voxtral-mini-transcribe-3-0" or "voxtral-small-transcribe-3-0"
                => Scale(Meter(Property(Property(native, "usage"), "prompt_audio_seconds")) / 60m, CatalogInput(call.ProviderId, call.NativeModel)),
            "openai" => OpenAiTranscription(call.NativeModel, native),
            FastInfraProvider.Id => Scale(Meter(Property(native, "duration")), CatalogInput(call.ProviderId, FastInfraProvider.Whisper)),
            _ => null
        };
        return Attach(metadata, cost);
    }

    private static decimal? CatalogInput(string provider, string model)
        => RateCard(provider, model)?["input"] is { } rate ? Amount(JsonSerializer.SerializeToElement(rate, Json)) : null;

    private static decimal? Meter(JsonElement value) => value.ValueKind == JsonValueKind.Number ? Amount(value) : null;

    private static GatewayPrice? OpenAiTranscription(string model, JsonElement native)
    {
        if (model != "gpt-transcribe") return null;
        var usage = Property(native, "usage");
        var seconds = Property(usage, "type") is { ValueKind: JsonValueKind.String } type && type.GetString() == "duration"
            ? Meter(Property(usage, "seconds")) : null;
        return Scale(seconds, CatalogInput("openai", model));
    }

    public static Dictionary<string, JsonElement>? Decision(GatewayCall call, DecisionResponse result)
    {
        var metadata = result.ProviderMetadata;
        if (Cost(metadata) is not null) return metadata;
        var native = Native(metadata, call.ProviderId);
        var nativeModel = Property(native, "model") is { ValueKind: JsonValueKind.String } model ? model.GetString() : null;
        var cost = call.ProviderId switch
        {
            DecisionNodeProvider.Id or DecisionsApiProvider.Id or TarkaProvider.Id => ReportedDecisionCost(call.ProviderId, native),
            FastRouterProvider.Id => ReportedDecisionCost(call.ProviderId, native),
            "openrouter" or CortecsProvider.Id or InferencePortAIProvider.Id => Reported(call.ProviderId, Property(native, "usage")),
            PerplexityProvider.Id when PerplexityProvider.DecisionCost(nativeModel ?? call.NativeModel, native) is { } amount => new(amount),
            "google" or "openai" or AxForgeProvider.Id => NativeDecisionCost(call, nativeModel, result.Usage?.InputTokens),
            _ => null
        };
        return Attach(metadata, cost);
    }

    public static GatewayPrice? ReportedDecisionCost(string provider, JsonElement native) => provider switch
    {
        TarkaProvider.Id when Property(Property(native, "usage"), "cost") is { ValueKind: JsonValueKind.Number } charge
            && charge.TryGetDecimal(out var amount) && amount >= 0 => new(amount),
        FastRouterProvider.Id when FastRouterProvider.ReportedCost(native) is { } cost => new(cost),
        DecisionNodeProvider.Id when Amount(Property(Property(Property(native, "usage"), "cost"), "usd")) is { } usd => new(usd),
        DecisionsApiProvider.Id when Property(Property(native, "data"), "creditsUsed") is { ValueKind: JsonValueKind.Number } used
            && used.TryGetInt64(out var credits) && credits >= 1 => new(credits / 10_000m),
        _ => null
    };

    internal static async Task<GatewayPrice?> FastRouterDecisionCostAsync(GatewayCall call, JsonElement native, int? inputTokens)
    {
        if (ReportedDecisionCost(FastRouterProvider.Id, native) is { } reported) return reported;
        var served = Property(native, "model") is { ValueKind: JsonValueKind.String } name ? name.GetString() : null;
        var prefix = call.NativeModel.Split('/', 2);
        if (inputTokens is not >= 0 || served is not { Length: > 0 } || prefix.Length != 2 || call.Get<IModelListingProvider>() is not FastRouterProvider provider)
            return null;
        var model = served.Contains('/') ? served : prefix[0] + "/" + served;
        if (!model.StartsWith(prefix[0] + "/", StringComparison.Ordinal)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(call.Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await foreach (var item in provider.ListModelsAsync(timeout.Token))
                if (item.Id == model && item.Type == "decision" && item.Pricing is { } rates) return Scale(inputTokens, rates.Input);
        }
        catch (Exception ex) when (!call.Ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException) { }
        return null;
    }

    public static GatewayPrice? EvalMatchCost(Dictionary<string, JsonElement>? extras)
    {
        var files = Property(Property(extras?.GetValueOrDefault("providerMetadata") ?? default, "evalmatch"), "files");
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() == 0) return null;
        decimal total = 0;
        foreach (var file in files.EnumerateArray())
        {
            if (Amount(Property(Property(file, "response"), "total_charged_usd")) is not { } charged || total > decimal.MaxValue - charged) return null;
            total += charged;
        }
        return new(total);
    }

    public static GatewayPrice? NativeDecisionCost(GatewayCall call, string? nativeModel, int? inputTokens)
    {
        var model = string.IsNullOrEmpty(nativeModel) ? call.NativeModel : nativeModel;
        if (call.ProviderId == AxForgeProvider.Id)
            return Scale(inputTokens, CatalogInput(call.ProviderId, model == "xev" ? "xev-latest" : model));
        if (call.ProviderId == PerplexityProvider.Id) return Scale(inputTokens, PerplexityProvider.DecisionRate(model));
        if (call.ProviderId == "google")
        {
            if (model.StartsWith("google/", StringComparison.Ordinal)) model = model[7..];
            if (model.StartsWith("models/", StringComparison.Ordinal)) model = model[7..];
            return model.StartsWith("gemini-decision-", StringComparison.Ordinal)
                ? Scale(inputTokens, CatalogInput(call.ProviderId, model)) : null;
        }
        // Luna uses the catalog input rate for both capabilities, but decisions have no output charge.
        return call.ProviderId == "openai" && model is "gpt-6-luna" or "openai/gpt-6-luna"
            ? Scale(inputTokens, CatalogInput(call.ProviderId, "gpt-6-luna")) : null;
    }

    public static Dictionary<string, JsonElement>? Image(GatewayCall call, OpenAIImagesResponse result, bool hasImageInput)
    {
        var metadata = ImageAdapters.ProviderMetadata(result, call.ProviderId);
        if (Cost(metadata) is not null) return metadata;
        if (call.ProviderId is "openrouter" or AudomeProvider.Id)
        {
            var usage = ImageProviderUsage.Get(result);
            if (usage.ValueKind == JsonValueKind.Object)
                (metadata ??= []).TryAdd(call.ProviderId, JsonSerializer.SerializeToElement(new { usage }, Json));
            return Attach(metadata, Reported(call.ProviderId, usage));
        }
        return Attach(metadata, ImageCost(call, result, hasImageInput));
    }

    public static GatewayPrice? ImageCost(GatewayCall call, OpenAIImagesResponse result, bool hasImageInput)
        => call.ProviderId switch
        {
            FluenceProvider.Id or CicoraProvider.Id => Cost(ImageAdapters.ProviderMetadata(result, call.ProviderId)),
            CheaperInferenceProvider.Id => CheaperCost(Native(ImageAdapters.ProviderMetadata(result, call.ProviderId), call.ProviderId)),
            RendergridProvider.Id or CuddlerProvider.Id or AltareProvider.Id or "fotohub" or TrueOpenProvider.Id or HopscotchLabsProvider.Id or NRouterProvider.Id => Cost(ImageAdapters.ProviderMetadata(result, call.ProviderId)),
            "openrouter" or AudomeProvider.Id or OpenCodeConsoleProvider.Id or ExperientialLabsProvider.Id or CortecsProvider.Id or InferencePortAIProvider.Id
                => Reported(call.ProviderId, ImageProviderUsage.Get(result)),
            AxForgeProvider.Id when result.Data is { Count: > 0 } images => Scale(images.Count, CatalogInput(call.ProviderId, call.NativeModel)),
            PerplexityProvider.Id => PerplexityImage(call.NativeModel, result),
            LLM4AgentsProvider.Id => Amount(Property(ImageProviderUsage.Get(result), "cost")) is { } cost ? new(cost) : null,
            "lumenfall" => LumenfallImageCost(result.AdditionalProperties?.GetValueOrDefault("providerMetadata") ?? default),
            MiniMaxProvider.Id => MiniMaxImageCost(call.NativeModel, Native(ImageAdapters.ProviderMetadata(result, call.ProviderId), call.ProviderId), false),
            // Do not report a rendering-only cost when an SVG authoring call was also billed.
            "openai" when result.SvgUsage is null && result.OutputFormat != "svg" => OpenAiImage(call.NativeModel, result.Usage, hasImageInput),
            _ => null
        };

    private static GatewayPrice? PerplexityImage(string model, OpenAIImagesResponse result)
    {
        var native = Native(ImageAdapters.ProviderMetadata(result, PerplexityProvider.Id), PerplexityProvider.Id);
        var rawUsage = Property(native, "usage");
        if (Reported(PerplexityProvider.Id, rawUsage) is { } reported) return reported;
        if (model.EndsWith("/seedream-5", StringComparison.Ordinal)) return new(.09m * (result.Data?.Count ?? 0));
        if (result.Usage is not { InputTokens: >= 0 and var input, OutputTokens: >= 0 and var output } usage) return null;
        var cached = Amount(Property(Property(rawUsage, "input_tokens_details"), "cached_tokens")) ?? 0;
        if (cached < 0 || cached > input) return null;
        if (model.Contains("openai/gpt-image-", StringComparison.Ordinal))
            return new(((input - cached) * 5m + cached * 1.25m + output * 30m) / 1_000_000m);
        if (model.Contains("google/nano-banana-", StringComparison.Ordinal)
            && Amount(Property(Property(rawUsage, "output_tokens_details"), "reasoning_tokens")) is { } reasoning && reasoning <= output)
            return new(((input - cached) * 1.5m + cached * .15m + (output - reasoning) * 30m + reasoning * 7.5m) / 1_000_000m);
        // Nano Banana can report only a combined total. Its output and reasoning rates differ.
        return null;
    }

    public static GatewayPrice? ImageEventCost(GatewayCall call, JsonElement usage, bool hasImageInput, JsonElement evt)
    {
        if (call.ProviderId == "lumenfall") return LumenfallImageCost(Property(evt, "providerMetadata"));
        if (call.ProviderId == CheaperInferenceProvider.Id) return CheaperCost(Property(Property(evt, "providerMetadata"), call.ProviderId));
        if (call.ProviderId == MiniMaxProvider.Id) return MiniMaxImageCost(call.NativeModel, Property(Property(evt, "providerMetadata"), call.ProviderId), true);
        if (usage.ValueKind != JsonValueKind.Object) return null;
        if (call.ProviderId != "openai") return Reported(call.ProviderId, usage);
        try { return OpenAiImage(call.NativeModel, usage.Deserialize<OpenAIImageUsage>(Json), hasImageInput); }
        catch (JsonException) { return null; }
    }

    private static GatewayPrice? LumenfallImageCost(JsonElement metadata)
        => Amount(Property(Property(Property(metadata, "lumenfall"), "metadata"), "cost")) is >= 0 and var cost ? new(cost) : null;

    private static GatewayPrice? MiniMaxImageCost(string model, JsonElement native, bool stream)
    {
        if (model is not ("MiniMax-H3-Image" or "MiniMax-H3-Image-Highspeed")) return null;
        var usage = Property(stream ? Property(native, "completion") : native, "usage");
        var input = Property(usage, "input_tokens_details");
        var output = Property(usage, "output_tokens_details");
        if (Amount(Property(input, "text_tokens")) is not { } text || Amount(Property(input, "image_tokens")) is not { } images
            || Amount(Property(output, "image_tokens")) is not { } generated || Amount(Property(usage, "generated_images")) is not > 0)
            return null;
        if (Amount(Property(usage, "input_tokens")) != text + images || Amount(Property(usage, "output_tokens")) != generated) return null;
        var data = Property(native, stream ? "sizes" : "data");
        if (data.ValueKind != JsonValueKind.Array) return null;
        var areas = data.EnumerateArray().Where(item => stream || Property(item, "error").ValueKind != JsonValueKind.Object)
            .Select(item => Area(stream ? item : Property(item, "size"))).ToArray();
        if (areas.Any(area => area is null) || areas.Length != Amount(Property(usage, "generated_images"))) return null;
        // The API aggregates input and output tokens. A mixed discounted batch cannot be split reliably.
        var discounted = areas.Count(area => area >= 16_600_000);
        if (discounted != 0 && discounted != areas.Length) return null;
        var highspeed = model == "MiniMax-H3-Image-Highspeed";
        return new((text * 2.30m + images * (highspeed ? 3m : 1.50m) + generated * (highspeed ? 7.60m : 3.80m))
            / 1_000_000m * (discounted > 0 ? .5m : 1m));

        static long? Area(JsonElement size) => size.ValueKind == JsonValueKind.String && size.GetString()!.Split('x', 'X') is [var w, var h]
            && int.TryParse(w, out var width) && int.TryParse(h, out var height) && width > 0 && height > 0 ? (long)width * height : null;
    }

    private static GatewayPrice? OpenAiImage(string model, OpenAIImageUsage? usage, bool hasImageInput)
    {
        // These modality-specific rates do not fit the catalog's single input/output rate pair.
        if (model is not ("gpt-image-2" or "gpt-image-2-2026-04-21" or "gpt-image-2.5-sunburst" or "gpt-image-2.5-flare"
            or "gpt-image-2.5-sunburst-2026-09-08" or "gpt-image-2.5-flare-2026-09-08"
            or "gpt-image-2.6-sunburst" or "gpt-image-2.6-flare") || usage?.InputTokens is not >= 0
            || usage.OutputTokens is not >= 0 || usage.OutputTokensDetails?.TextTokens is not (null or 0)) return null;

        var detail = usage.InputTokensDetails;
        var image = detail?.ImageTokens ?? 0;
        var text = detail?.TextTokens ?? (usage.InputTokens.Value - image);
        if (image < 0 || text < 0 || (long)image + text != usage.InputTokens ||
            (hasImageInput && detail?.ImageTokens is null) ||
            (usage.OutputTokensDetails?.ImageTokens is { } imageOutput && imageOutput != usage.OutputTokens)) return null;

        // The official Images usage has no cached-token meter; use the published standard rates.
        return new GatewayPrice((image * 8m + text * 5m + usage.OutputTokens.Value * 30m) / 1_000_000m);
    }

    public static void RemoveNativeCost(Dictionary<string, JsonElement>? extensions)
    {
        if (extensions?.TryGetValue("providerMetadata", out var value) == true && WithoutGatewayCost(value) is { } metadata)
        {
            if (metadata.Count == 0) extensions.Remove("providerMetadata");
            else extensions["providerMetadata"] = JsonSerializer.SerializeToElement(metadata, Json);
        }
    }

    public static JsonElement RemoveNativeImageEventCost(JsonElement evt)
    {
        if (WithoutGatewayCost(Property(evt, "providerMetadata")) is not { } metadata) return evt;
        var body = JsonObject.Create(evt)!;
        if (metadata.Count == 0) body.Remove("providerMetadata");
        else body["providerMetadata"] = metadata;
        return JsonSerializer.SerializeToElement(body, Json);
    }

    private static JsonObject? WithoutGatewayCost(JsonElement value)
    {
        if (Property(value, "gateway") is not { ValueKind: JsonValueKind.Object } gateway
            || !gateway.TryGetProperty("cost", out _)) return null;
        var result = JsonObject.Create(value)!;
        var entry = (JsonObject)result["gateway"]!;
        entry.Remove("cost");
        if (entry.Count == 0) result.Remove("gateway");
        return result;
    }

    public static Dictionary<string, JsonElement>? AttachReportedUsage(string provider, Dictionary<string, JsonElement>? metadata)
        => Attach(metadata, Reported(provider, Property(Native(metadata, provider), "usage")));

    public static Dictionary<string, JsonElement>? Speech(GatewayCall call, Dictionary<string, JsonElement>? metadata, int? characters)
    {
        if (Cost(metadata) is not null) return metadata;
        var native = Native(metadata, call.ProviderId);
        var cost = call.ProviderId switch
        {
            "openai" when call.NativeModel is "tts-1" or "tts-1-hd" or "tts-1-1106" or "tts-1-hd-1106"
                => Scale(characters, CatalogInput(call.ProviderId, call.NativeModel)),
            SoynadeProvider.Id => Scale(characters, CatalogInput(call.ProviderId, SoynadeProvider.Voices)),
            "google" => GoogleSpeechCost(call, native),
            FastInfraProvider.Id => Scale(characters, CatalogInput(call.ProviderId, FastInfraProvider.SpeechModel(call.NativeModel))),
            "mistral" => MistralSpeechCost(call.NativeModel, native),
            CastReaderProvider.Id when CastReaderProvider.ReportedCost(native) is { } reported => new(reported),
            FastRouterProvider.Id when FastRouterProvider.ReportedCost(native) is { } reported => new(reported),
            MiniMaxProvider.Id when Amount(Property(Property(native, "extra_info"), "usage_voice_count")) is null or 0
                => Scale(Amount(Property(Property(native, "extra_info"), "usage_characters")), CatalogInput(call.ProviderId, call.NativeModel)),
            _ => null
        };
        return Attach(metadata, cost);
    }

    private static GatewayPrice? MistralSpeechCost(string model, JsonElement native)
    {
        // A voice suffix is an adapter shortcut, not a distinct billable model.
        model = model.Split('/', 2)[0];
        if (model is not ("voxtral-mini-tts-3-0" or "voxtral-mini-tts-2603" or "voxtral-mini-tts-latest")) return null;
        var meter = Property(Property(native, "usage"), "input_characters");
        return meter.ValueKind == JsonValueKind.Number && meter.TryGetInt64(out var count)
            ? Scale(count, CatalogInput("mistral", model)) : null;
    }

    private static GatewayPrice? GoogleSpeechCost(GatewayCall call, JsonElement native)
    {
        var model = call.NativeModel.Split(':', 2)[0];
        if (model.StartsWith("models/", StringComparison.Ordinal)) model = model[7..];
        if (model is not ("gemini-2.5-flash-preview-tts" or "gemini-2.5-pro-preview-tts" or "gemini-3.1-flash-tts-preview"
            or "gemini-3.8-flash-tts" or "gemini-3.8-flash-lite-tts")) return null;
        var tier = Property(native, "service_tier");
        if (tier.ValueKind is JsonValueKind.String ? !GoogleGeminiProvider.StandardMediaTier(tier.GetString())
            : tier.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) return null;
        if (!GoogleGeminiProvider.TryMediaTokens(Property(native, "usage"), "text", "audio", out var input, out var output)) return null;

        if (RateCard("google", model) is not { } rates) return null;
        var inputRate = Amount(JsonSerializer.SerializeToElement(rates["input"], Json));
        var outputRate = Amount(JsonSerializer.SerializeToElement(rates["output"], Json));
        return inputRate is { } i && outputRate is { } o ? new GatewayPrice(input * i + output * o) : null;
    }

    internal static GatewayPrice? CheaperCost(JsonElement body)
        => CheaperInferenceProvider.BilledCost(body) is { } amount ? new(amount) : null;

    internal static async Task<GatewayPrice?> CheaperInputEstimateAsync(GatewayCall call, string? model, string type, int? tokens)
    {
        if (tokens is not > 0 || call.Get<IModelListingProvider>() is not CheaperInferenceProvider provider) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(call.Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            decimal? fallback = null;
            await foreach (var item in provider.ListModelsAsync(timeout.Token))
            {
                if (item.Type != type || item.Pricing is not { } rates) continue;
                if (item.Id == model) return Scale(tokens, rates.Input);
                if (item.Id == call.NativeModel) fallback = rates.Input;
            }
            return Scale(tokens, fallback);
        }
        catch (Exception ex) when (!call.Ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException) { return null; }
    }

    public static async ValueTask<GatewayPrice?> EmbeddingCostAsync(GatewayCall call, OpenAIEmbeddingResponse result, JsonElement body = default,
        IReadOnlyDictionary<string, string?>? headers = null)
    {
        if (call.ProviderId == Streaik.Providers.CARouter.CARouterProvider.Id)
            return Streaik.Providers.CARouter.CARouterProvider.BilledCost(body, headers) is { } billedCost ? new(billedCost) : null;
        if (call.ProviderId == NRouterProvider.Id) return NRouterProvider.ExactCost(headers) is { } exact ? new(exact) : null;
        if (call.ProviderId == LowRouterProvider.Id)
            return LowRouterProvider.Meter(Property(body, "usage"), headers?.GetValueOrDefault("x-litellm-response-cost")) is { } meter ? new(meter) : null;
        if (call.Get<IModelListingProvider>() is HindsightProvider hindsight)
            return await hindsight.CostAsync(result.Model, "embedding", Property(Property(body, "usage"), "prompt_tokens"), call.Ct)
                is { } billed ? new(billed) : null;
        if (call.Get<IModelListingProvider>() is WaibeeProvider waibee)
            return await waibee.EstimateAsync(result.Model, Property(body, "usage"), "embedding", call.Ct) is { } amountWaibee ? new(amountWaibee) : null;
        if (call.Get<IModelListingProvider>() is EldrimProvider eldrim)
        {
            var entry = await eldrim.ResolveAsync(call.NativeModel, call.Ct);
            return entry.Rates is { } rates && result.Usage is { PromptTokens: > 0 } counts && counts.PromptTokens == counts.TotalTokens
                ? new(counts.PromptTokens * rates.Input) : null;
        }
        if (call.ProviderId is SiemaAIProvider.Id or OpenCodeConsoleProvider.Id or OpenCodeGoProvider.Id or ExperientialLabsProvider.Id) return Reported(call.ProviderId, Property(body, "usage"));
        if (call.ProviderId == InferencePortAIProvider.Id)
            return (InferencePortAIProvider.ResponseCost(body) ?? InferencePortAIProvider.ReadCharge(headers?.GetValueOrDefault(InferencePortAIProvider.Charge)))
                is { } charge ? new(charge) : null;
        if (call.ProviderId == AltareProvider.Id) return AltareProvider.Cost(body, headers) is { } amount ? new(amount) : null;
        if (call.ProviderId == PerplexityProvider.Id) return Reported(call.ProviderId, Property(body, "usage"));
        if (call.ProviderId == FluenceProvider.Id)
            return FluenceProvider.Cost(body, headers ?? new Dictionary<string, string?>()) is { } settledFluence ? new(settledFluence) : null;
        if (call.Get<IModelListingProvider>() is InferenceAPIsProvider inferenceApis)
        {
            var cost = InferenceAPIsProvider.Cost(body, headers)
                ?? await inferenceApis.EstimateAsync(call.NativeModel, "USD per 1M tokens", result.Usage?.PromptTokens is > 0 and var tokens ? tokens : null, 1_000_000m, call.Ct);
            return cost is { } amount ? new(amount) : null;
        }
        if (call.ProviderId == AudomeProvider.Id) return Reported(call.ProviderId, Property(body, "usage"));
        if (call.ProviderId == CheaperInferenceProvider.Id)
            return CheaperCost(body) ?? await CheaperInputEstimateAsync(call, result.Model, "embedding", result.Usage?.PromptTokens);
        if (result.Usage?.PromptTokens is not > 0) return null;
        var model = string.IsNullOrEmpty(result.Model) ? call.NativeModel : result.Model;
        if (call.ProviderId == AxForgeProvider.Id)
            return Scale(result.Usage.PromptTokens, CatalogInput(call.ProviderId, model) ?? CatalogInput(call.ProviderId, call.NativeModel));
        if (call.ProviderId == LLM4AgentsProvider.Id && call.Get<IModelListingProvider>() is { } listing)
        {
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(call.Ct);
            lookup.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                ModelPricing? fallback = null;
                await foreach (var entry in listing.ListModelsAsync(lookup.Token))
                {
                    if (entry.Type != "embedding" || entry.Pricing is not { } rates) continue;
                    if (entry.Id == model) return Scale(result.Usage.PromptTokens, rates.Input);
                    if (entry.Id == call.NativeModel) fallback = rates;
                }
                return Scale(result.Usage.PromptTokens, fallback?.Input);
            }
            catch (Exception ex) when (!call.Ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException) { return null; }
        }
        return (call.ProviderId, model) switch
        {
            (LuxiaProvider.Id, "luxia-embedding") when result.Usage is { PromptTokens: > 0 } measured && measured.PromptTokens == measured.TotalTokens
                => Scale(measured.PromptTokens, CatalogInput(call.ProviderId, model)),
            ("openai", "text-embedding-3-small" or "text-embedding-3-large") or
            ("upstage", "solar-embedding-2-query" or "solar-embedding-2-passage") => Scale(result.Usage.PromptTokens, CatalogInput(call.ProviderId, model)),
            _ => null
        };
    }
}
