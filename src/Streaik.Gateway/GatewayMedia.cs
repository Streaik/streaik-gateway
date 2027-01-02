using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Model.Providers.OpenAI.Live;
using Streaik.OpenAI.Models;
using Streaik.Providers;
using Streaik.Providers.BlackForestLabs;
using Streaik.Providers.DeepInfra;
using Streaik.Providers.ElectronHub;
using Streaik.Providers.Nodion;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private const int MaxMediaBytes = 25 * 1024 * 1024;
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;

    private static void MapMedia(IEndpointRouteBuilder endpoints)
    {
        MapGatewayPost<OpenAIImageGenerationRequest>(endpoints, "/v1/images/generations", ImageGenerationAsync)
            .Produces<OpenAIImagesResponse>(200, JsonMediaType, EventStreamMediaType);
        MapGatewayPost<OpenAIImageEditRequest>(endpoints, "/v1/images/edits", ImageEditAsync, multipart: GatewayMultipartBody.ImageEdit)
            .Produces<OpenAIImagesResponse>(200, JsonMediaType, EventStreamMediaType);
        MapGatewayPost<ImageRequest>(endpoints, "/api/images", VercelImagesAsync).Produces<ImageResponse>();
        MapGatewayPost<VideoRequest>(endpoints, "/api/videos", StartVideoAsync).Produces<VideoOperationStartResult>();
        endpoints.MapGet("/api/videos/{providerId}/{operation}", GatewayHandler(VideoStatusAsync))
            .WithTags("Vercel").Produces<VideoOperationStatusResult>();
        MapGatewayPost<AudioSpeechRequest>(endpoints, "/v1/audio/speech", NativeSpeechAsync)
            .Produces<string>(200, "audio/mpeg", "audio/wav", "audio/x-wav", "audio/ogg", "audio/flac", "audio/aac",
                "application/octet-stream", EventStreamMediaType).Produces<JsonElement>(202, JsonMediaType);
        MapGatewayPost<SpeechRequest>(endpoints, "/api/speech", SpeechAsync).Produces<SpeechResponse>();
        MapGatewayPost<StreamingSpeechRequest>(endpoints, "/api/speech/stream", SpeechStreamAsync)
            .Produces<string>(200, EventStreamMediaType);
        MapGatewayPost(endpoints, "/v1/audio/transcriptions", NativeTranscriptionAsync,
            new GatewayRequestBodyMetadata(null, GatewayMultipartBody.AudioTranscription))
            .Produces<JsonElement>(200, JsonMediaType, "text/plain", "text/vtt", "application/x-subrip", "application/octet-stream", EventStreamMediaType)
            .Produces<JsonElement>(202, JsonMediaType);
        MapGatewayPost<TranscriptionRequest>(endpoints, "/api/transcriptions", TranscriptionAsync).Produces<TranscriptionResponse>();
        MapGatewayPost<StreamingTranscriptionRequest>(endpoints, "/api/transcriptions/stream", TranscriptionStreamAsync)
            .Produces<string>(200, EventStreamMediaType);
        MapGatewayPost<RealtimeTokenRequest>(endpoints, "/api/realtime/token/{**model}", RealtimeTokenAsync).Produces<RealtimeTokenResponse>();
        MapGatewayPost<RealtimeSessionRequest>(endpoints, "/api/realtime/session/{**model}", RealtimeSessionAsync).Produces<RealtimeSessionResponse>();
        MapGatewayPost<JsonObject>(endpoints, "/v1/realtime/client_secrets", NativeRealtimeTokenAsync).Produces<JsonObject>();
        MapGatewayPost<LiveSessionRequest>(endpoints, "/v1/live/sessions", NativeLiveSessionAsync)
            .Produces<LiveSessionResponse>(StatusCodes.Status201Created);
        MapGatewayPost<OpenAIEmbeddingRequest>(endpoints, "/v1/embeddings", NativeEmbeddingsAsync).Produces<OpenAIEmbeddingResponse>();
        MapGatewayPost<EmbeddingRequest>(endpoints, "/api/embeddings", EmbeddingsAsync).Produces<EmbeddingResponse>();
        MapGatewayPost<RerankingRequest>(endpoints, "/api/rerank", RerankAsync).Produces<RerankingResponse>();
    }

    private static bool IsMonicaImageTool(GatewayCall call)
        => call.ProviderId == MonicaProvider.Id && MonicaProvider.IsImageTool(call.NativeModel);

    private static async Task ImageGenerationAsync(HttpContext context)
    {
        var request = await ReadAsync<OpenAIImageGenerationRequest>(context, Web);
        var call = new GatewayCall(context, request.Model);
        // Ideogram V4 can use a structured prompt instead of text.
        if (call.ProviderId is not ("ideogram" or QuiverAIProvider.Id or CuddlerProvider.Id or RendergridProvider.Id) && !IsMonicaImageTool(call)) Need(request.Prompt, "prompt");
        request.Model = call.NativeModel;
        if (request.Stream == true && call.Get<IStreamingImagesProvider>() is { } native)
        { await WriteImageStreamAsync(call, native.StreamImagesAsync(request, call.Headers, call.Ct)); return; }
        var result = await call.Require<IImageProvider>().GenerateImageAsync(request, call.Headers, call.Ct);
        await WriteImagesAsync(call, result, request.Stream == true, edit: false);
    }

    private static async Task ImageEditAsync(HttpContext context)
    {
        OpenAIImageEditRequest request;
        if (context.Request.HasJsonContentType()) request = await ReadAsync<OpenAIImageEditRequest>(context, Web);
        else
        {
            var form = await ReadMediaFormAsync(context);
            var json = new JsonObject();
            var replicate = form["model"].ToString().StartsWith("replicate/", StringComparison.OrdinalIgnoreCase);
            var clauddy = form["model"].ToString().StartsWith("clauddy/", StringComparison.OrdinalIgnoreCase);
            var ecoia = form["model"].ToString().StartsWith("ecoia/", StringComparison.OrdinalIgnoreCase);
            var cheaperInference = form["model"].ToString().StartsWith("cheaperinference/", StringComparison.OrdinalIgnoreCase);
            var electronHub = form["model"].ToString().StartsWith("electronhub/", StringComparison.OrdinalIgnoreCase);
            var synexa = form["model"].ToString().StartsWith("synexa/", StringComparison.OrdinalIgnoreCase);
            var onlyPixAI = form["model"].ToString().StartsWith(Streaik.Providers.OnlyPixAI.OnlyPixAIProvider.Id + "/", StringComparison.OrdinalIgnoreCase);
            var piapi = form["model"].ToString().StartsWith(PiAPIProvider.Id + "/", StringComparison.OrdinalIgnoreCase);
            var glio = form["model"].ToString().StartsWith(GlioProvider.Id + "/", StringComparison.OrdinalIgnoreCase);
            var lumenfall = form["model"].ToString().StartsWith(LumenfallProvider.Id + "/", StringComparison.OrdinalIgnoreCase);
            var parasail = form["model"].ToString().StartsWith(ParasailProvider.Id + "/", StringComparison.OrdinalIgnoreCase);
            var quiver = form["model"].ToString().StartsWith(QuiverAIProvider.Id + "/", StringComparison.OrdinalIgnoreCase);
            var monica = form["model"].ToString().StartsWith(MonicaProvider.Id + "/", StringComparison.OrdinalIgnoreCase);
            var router = form["model"].ToString().Split('/', 2)[0].ToLowerInvariant();
            var scopedEdit = router is QevronProvider.Id or Streaik.Providers.Routeway.RoutewayProvider.Id or Streaik.Providers.Requesty.RequestyProvider.Id or TokenLabProvider.Id
                or Streaik.Providers.InferenceClub.InferenceClubProvider.Id or Streaik.Providers.Radient.RadientProvider.Id or LogfareProvider.Id or FastRouterProvider.Id
                or Streaik.Providers.Lara.LaraProvider.Id or Streaik.Providers.TrueFoundry.TrueFoundryProvider.Id
                or Streaik.Providers.OrqRouter.OrqRouterProvider.Id or SudoRouterProvider.Id;
            var wai = form["model"].ToString().StartsWith(WAIProvider.Id + "/", StringComparison.OrdinalIgnoreCase);
            var flux31 = form["model"].ToString().Trim().Equals($"{BlackForestLabsProvider.Id}/{BlackForestLabsProvider.Flux31Image}", StringComparison.OrdinalIgnoreCase);
            try
            {
                foreach (var (key, value) in form)
                    json[key] = key switch
                    {
                        "stream" when bool.TryParse(value, out var boolean) => JsonValue.Create(boolean),
                        "n" or "seed" or "partial_images" or "output_compression" or "frame_count" or "frame_duration_ms"
                            when int.TryParse(value, out var number) => JsonValue.Create(number),
                        "svg" when quiver => JsonValue.Create(value.ToString()),
                        "svg" or "markup" => JsonNode.Parse(value.ToString()),
                        "quiverai" or "providerOptions" or "svg_source" or "attributes" or "stroke" or "settings" or "references" or "reference_images"
                            when quiver => JsonNode.Parse(value.ToString()),
                        MonicaProvider.Id or "providerOptions" or "providerMetadata" or "images" when monica => JsonNode.Parse(value.ToString()),
                        _ when scopedEdit && (key == router || key is "providerOptions" or "providerMetadata") => JsonNode.Parse(value.ToString()),
                        "scale" when monica && int.TryParse(value, out var scale) => JsonValue.Create(scale),
                        "max_review_steps" when quiver && int.TryParse(value, out var steps) => JsonValue.Create(steps),
                        "width" or "height" or "safety_tolerance" when flux31 && int.TryParse(value, out var fluxNumber) => JsonValue.Create(fluxNumber),
                        "bounding_boxes" when flux31 => JsonNode.Parse(value.ToString()),
                        "replicate" or "providerOptions" or "inputOverrides" when replicate => JsonNode.Parse(value.ToString()),
                        "clauddy" or "providerOptions" when clauddy => JsonNode.Parse(value.ToString()),
                        "ecoia" or "providerOptions" or "settings" when ecoia => JsonNode.Parse(value.ToString()),
                        "cheaperinference" or "providerOptions" when cheaperInference => JsonNode.Parse(value.ToString()),
                        "electronhub" or "providerOptions" when electronHub => JsonNode.Parse(value.ToString()),
                        "synexa" or "providerOptions" when synexa => JsonNode.Parse(value.ToString()),
                        "onlypixai" or "providerOptions" when onlyPixAI => JsonNode.Parse(value.ToString()),
                        PiAPIProvider.Id or "providerOptions" or "input" or "config" when piapi => JsonNode.Parse(value.ToString()),
                        GlioProvider.Id or "providerOptions" or "params" when glio => JsonNode.Parse(value.ToString()),
                        LumenfallProvider.Id or "providerOptions" or "providerMetadata" when lumenfall => JsonNode.Parse(value.ToString()),
                        ParasailProvider.Id or "providerOptions" or "providerMetadata" when parasail => JsonNode.Parse(value.ToString()),
                        "netmind" or "providerOptions" or "providerMetadata" when form["model"].ToString().StartsWith("netmind/", StringComparison.OrdinalIgnoreCase) => JsonNode.Parse(value.ToString()),
                        WAIProvider.Id or "providerOptions" or "providerMetadata" when wai => JsonNode.Parse(value.ToString()),
                        _ => JsonValue.Create(value.ToString())
                    };
                request = BindImageSettings<OpenAIImageEditRequest>(json);
            }
            catch (JsonException) { throw new ContractException("Invalid image edit settings."); }
            request.ImageFiles = form.Files.Where(f => f.Name is "image" or "image[]").ToArray();
            request.MaskFile = form.Files.GetFile("mask") ?? form.Files.GetFile("mask[]");
        }
        var call = new GatewayCall(context, request.Model);
        var monicaTool = IsMonicaImageTool(call);
        if (call.ProviderId is not (QuiverAIProvider.Id or CheaperInferenceProvider.Id or CicoraProvider.Id) && !monicaTool && request.Images is not { Length: > 0 } && request.ImageFiles is not { Length: > 0 })
            throw new ContractException("An edit requires at least one image.");
        var orqVariation = call.ProviderId == Streaik.Providers.OrqRouter.OrqRouterProvider.Id
            && Streaik.Providers.OrqRouter.OrqRouterProvider.IsVariation(request.Prompt,
                (request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0), request.Mask is not null || request.MaskFile is not null);
        if (call.ProviderId is not ("ideogram" or "vanceai" or QuiverAIProvider.Id or CuddlerProvider.Id or RendergridProvider.Id or QevronProvider.Id or OyuProvider.Id) && !monicaTool && !orqVariation) Need(request.Prompt, "prompt");
        request.Model = call.NativeModel;
        if (request.Stream == true && call.Get<IStreamingImagesProvider>() is { } native)
        { await WriteImageStreamAsync(call, native.StreamImagesAsync(request, call.Headers, call.Ct)); return; }
        var result = await call.Require<IImageProvider>().EditImageAsync(request, call.Headers, call.Ct);
        await WriteImagesAsync(call, result, request.Stream == true, edit: true);
    }

    private static async Task WriteImageStreamAsync(GatewayCall call, IAsyncEnumerable<JsonElement> source)
    {
        StartMediaStream(call);
        var completed = false;
        var openCode = call.ProviderId == OpenCodeConsoleProvider.Id;
        var openCodeUsage = default(JsonElement);
        await foreach (var evt in source.WithCancellation(call.Ct))
        {
            if (openCode && !evt.TryGetProperty("type", out _) && (evt.TryGetProperty("candidates", out _) || evt.TryGetProperty("usageMetadata", out _)))
            {
                await GatewayCall.WriteFrameAsync(call.Context.Response, JsonSerializer.Serialize(evt, Web), null, call.Ct);
                if (evt.TryGetProperty("usageMetadata", out var metered)) { openCodeUsage = metered; completed = true; }
                continue;
            }
            if (!evt.TryGetProperty("type", out var discriminator) || discriminator.ValueKind != JsonValueKind.String)
                throw new JsonException("Missing image event type.");
            var type = discriminator.GetString();
            if (type == "error") throw new IOException("The image stream failed.");
            // Serialize rather than forwarding raw JSON: pretty-print whitespace is not valid inside one SSE data field.
            var outbound = GatewayPricing.RemoveNativeImageEventCost(evt);
            await GatewayCall.WriteFrameAsync(call.Context.Response, JsonSerializer.Serialize(outbound, Web), type, call.Ct);
            if (type is "image_generation.completed" or "image_edit.completed")
            {
                if (openCode)
                {
                    if (evt.TryGetProperty("usage", out var metered)) openCodeUsage = metered;
                    completed = true;
                    continue;
                }
                if (!completed)
                {
                    var usage = outbound.TryGetProperty("usage", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
                    var cost = GatewayPricing.ImageEventCost(call, usage, type == "image_edit.completed", outbound);
                    if (usage.ValueKind == JsonValueKind.Object || cost is not null)
                        call.ObserveUsage(usage.ValueKind == JsonValueKind.Object ? usage : call.ProviderId == CheaperInferenceProvider.Id
                            ? new { generated_images = CheaperMediaCount(MediaHttp.Property(MediaHttp.Property(outbound, "providerMetadata"), call.ProviderId), "data") } : null, cost);
                }
                if (call.ProviderId is not ("aicredits" or "aisa" or "quiverai" or "alphaneural" or "ionos" or "clauddy" or "azerion" or "ecoia" or "cheaperinference" or "callmissed" or EuqaiProvider.Id or "electronhub" or "modelscope" or AppNZProvider.Id
                    or RendergridProvider.Id or CuddlerProvider.Id or Streaik.Providers.Renderful.RenderfulProvider.Id or Streaik.Providers.Runtimo.RuntimoProvider.Id or "porten" or "synexa"
                    or Streaik.Providers.ZyloAPI.ZyloAPIProvider.Id or PiAPIProvider.Id or GlioProvider.Id or Streaik.Providers.Simplismart.SimplismartProvider.Id or LumenfallProvider.Id
                     or Streaik.Providers.RewindAI.RewindAIProvider.Id or Streaik.Providers.NetMind.NetMindProvider.Id or TokenLabProvider.Id or Streaik.Providers.InferenceClub.InferenceClubProvider.Id
                     or Streaik.Providers.JouleCloud.JouleCloudProvider.Id or NexosAIProvider.Id or Streaik.Providers.Radient.RadientProvider.Id
                     or CicoraProvider.Id or Streaik.Providers.ModelMax.ModelMaxProvider.Id or Streaik.Providers.OrqRouter.OrqRouterProvider.Id)) return;
                // These providers wrap a batch result as one completion event per image. Usage is for the batch.
                completed = true;
            }
        }
        if (!completed) throw new IOException("The upstream image stream ended without completion.");
        if (openCode && openCodeUsage.ValueKind == JsonValueKind.Object)
            call.ObserveUsage(openCodeUsage, GatewayPricing.Reported(call.ProviderId, openCodeUsage));
    }

    private static async Task WriteImagesAsync(GatewayCall call, OpenAIImagesResponse result, bool stream, bool edit)
    {
        var cost = GatewayPricing.ImageCost(call, result, edit);
        var nativeUsage = call.ProviderId is SuprsonicProvider.Id or InferencePortAIProvider.Id or LinkeAIProvider.Id or RendergridProvider.Id or CuddlerProvider.Id or HopscotchLabsProvider.Id or NRouterProvider.Id or AltareProvider.Id or NodionProvider.Id or OpenCodeConsoleProvider.Id or CortecsProvider.Id or TrueOpenProvider.Id ? ImageProviderUsage.Get(result) : default;
        if (call.ProviderId == "fotohub") nativeUsage = Streaik.Providers.FOTOhub.FOTOhubProvider.MediaUsage(ImageAdapters.ProviderMetadata(result, call.ProviderId)) ?? default;
        if (call.ProviderId is AltareProvider.Id or NodionProvider.Id && ImageProviderUsage.Details(result).Headers is { } headers)
            ForwardMediaHeaders(call.Context, headers, includeDisposition: false);
        if (!stream)
        {
            GatewayPricing.RemoveNativeCost(result.AdditionalProperties);
            if (call.ProviderId is RendergridProvider.Id or CuddlerProvider.Id or OpenCodeConsoleProvider.Id or HopscotchLabsProvider.Id or NRouterProvider.Id && nativeUsage.ValueKind == JsonValueKind.Object)
            {
                var wire = MediaHttp.ToObject(JsonSerializer.SerializeToElement(result, Web));
                var raw = ImageProviderUsage.Details(result).Body;
                var usageField = MediaHttp.Property(raw, "usageMetadata").ValueKind == JsonValueKind.Object ? "usageMetadata" : "usage";
                wire[usageField] = System.Text.Json.Nodes.JsonNode.Parse(nativeUsage.GetRawText());
                await call.Context.Response.WriteAsJsonAsync(wire, Web, call.Ct);
            }
            else await call.Context.Response.WriteAsJsonAsync(result, Web, call.Ct);
            call.ObserveUsage(nativeUsage.ValueKind == JsonValueKind.Object ? nativeUsage : result.Usage ?? (object?)result.SvgUsage
                ?? (call.ProviderId is AlbastarProvider.Id or CheaperInferenceProvider.Id or PerplexityProvider.Id or AltareProvider.Id or NodionProvider.Id ? new { generated_images = result.Data?.Count } : null), cost);
            return;
        }
        if (result.Data is not [{ B64Json: { Length: > 0 } image }])
            throw new ContractException("Image streaming requires a single base64 output.", 502);
        OpenAIImageStreamEventBase completed = edit
            ? new OpenAIImageEditCompleted { B64Json = image, Usage = result.Usage }
            : new OpenAIImageGenerationCompleted { B64Json = image, Usage = result.Usage };
        completed.CreatedAt = result.Created;
        completed.OutputFormat = result.OutputFormat;
        completed.Size = result.Size;
        completed.Quality = result.Quality;
        completed.Background = result.Background;
        StartMediaStream(call);
        await GatewayCall.WriteFrameAsync(call.Context.Response, JsonSerializer.Serialize(completed, completed.GetType(), Web), completed.Type, call.Ct);
        call.ObserveUsage(nativeUsage.ValueKind == JsonValueKind.Object ? nativeUsage : result.Usage
            ?? (object?)(call.ProviderId is AlbastarProvider.Id or PerplexityProvider.Id or AltareProvider.Id ? new { generated_images = result.Data?.Count } : null), cost);
    }

    private static async Task VercelImagesAsync(HttpContext context)
    {
        var request = await ReadAsync<ImageRequest>(context, Web);
        var call = new GatewayCall(context, request.Model);
        if (call.ProviderId == "mammouth" && request.AspectRatio is not null)
            throw new ContractException("Mammouth does not translate aspectRatio. Use native image options instead.", 422);
        var quiver = call.ProviderId == "quiverai";
        var trueFoundryVariation = call.ProviderId == Streaik.Providers.TrueFoundry.TrueFoundryProvider.Id && request.Files?.Count() == 1;
        var orqVariation = call.ProviderId == Streaik.Providers.OrqRouter.OrqRouterProvider.Id
            && Streaik.Providers.OrqRouter.OrqRouterProvider.IsVariation(request.Prompt, request.Files?.Count() ?? 0, request.Mask is not null);
        if (!quiver && !IsMonicaImageTool(call) && call.ProviderId is not ("ideogram" or "segmind" or "vanceai" or CuddlerProvider.Id or RendergridProvider.Id or OyuProvider.Id)
            && !trueFoundryVariation && !orqVariation && !(call.ProviderId == QevronProvider.Id && request.Files?.Any() == true)
            && !(call.ProviderId == "deepinfra" && DeepInfraProvider.AllowsEmptyImagePrompt(call.NativeModel))
            && !(call.ProviderId == "picsart" && call.NativeModel.StartsWith("logo/", StringComparison.Ordinal))) Need(request.Prompt, "prompt");
        var provider = call.Require<IImageProvider>();
        var alphaNeural = call.ProviderId == "alphaneural";
        var electronHub = call.ProviderId == "electronhub";
        var ovhcloud = call.ProviderId == "ovhcloud";
        var wai = call.ProviderId == WAIProvider.Id;
        var senseNova = call.ProviderId == Streaik.Providers.SenseNova.SenseNovaProvider.Id;
        var libertAI = call.ProviderId == LibertAIProvider.Id;
        var simplismart = call.ProviderId == Streaik.Providers.Simplismart.SimplismartProvider.Id;
        var redPill = call.ProviderId == Streaik.Providers.RedPill.RedPillProvider.Id;
        var impossibl = call.ProviderId == Streaik.Providers.Impossibl.ImpossiblProvider.Id;
        var ofox = call.ProviderId == Streaik.Providers.OfoxAI.OfoxAIProvider.Id;
        var warnOnUnusedFiles = alphaNeural || redPill || call.ProviderId is "bytez" or "arklabs" or EuqaiProvider.Id or LiteRouterProvider.Id or Streaik.Providers.Renderful.RenderfulProvider.Id or NexosAIProvider.Id
            or Streaik.Providers.IonRouter.IonRouterProvider.Id || electronHub || ovhcloud || simplismart || ofox;
        var files = request.Files?.Select(ImageReference).ToArray();
        var lumenfall = call.ProviderId == LumenfallProvider.Id;
        var parasail = call.ProviderId == ParasailProvider.Id;
        var usesSizeOnly = lumenfall || parasail || call.ProviderId == NexosAIProvider.Id || ofox
            || call.ProviderId == Streaik.Providers.ModelMax.ModelMaxProvider.Id;
        var inferenceClub = call.ProviderId == Streaik.Providers.InferenceClub.InferenceClubProvider.Id;
        var warnOnUnusedMask = warnOnUnusedFiles || call.ProviderId == "apiairforce" || parasail || lumenfall && files is not { Length: > 0 };
        if (!warnOnUnusedMask && request.Mask is not null && files is not { Length: > 0 }) throw new ContractException("A mask requires an image.");
        // Bind the same typed fields as the native endpoints, while preserving provider extensions.
        // Gateway-owned routing, input and transport fields cannot be supplied through provider options.
        string[] reserved = ["model", "prompt", "n", "size", "stream", "partial_images", "files", "images", "mask"];
        var lara = call.ProviderId == Streaik.Providers.Lara.LaraProvider.Id;
        var options = SelectedOptions(call, request.ProviderOptions, lara ? []
            : alphaNeural || lumenfall || call.ProviderId == "apiairforce" ? reserved : [.. reserved, "response_format"]);
        var quiverOperation = quiver ? QuiverAIProvider.SplitModel(call.NativeModel).Operation : null;
        var quiverEdit = quiver && (QuiverAIProvider.IsEditOperation(call.NativeModel) || quiverOperation is null
            && QuiverAIProvider.UseVectorization(options, files is { Length: > 0 }, request.Prompt));
        if (quiver && request.Mask is not null) throw new ContractException("QuiverAI does not support image masks.");
        if (quiverOperation == "icon_generate" && files is { Length: > 0 })
            throw new ContractException("Use icon subjects or style references for QuiverAI icon generation.");
        // Native options can share a name with a standard field but have a different shape.
        var body = options is null ? new JsonObject() : lara || call.ProviderId is "yollomi" or "edenai" or GlioProvider.Id
            ? new JsonObject { [call.ProviderId] = JsonSerializer.SerializeToNode(options, Web) }
            : JsonSerializer.SerializeToNode(options, Web)!.AsObject();
        body["model"] = call.NativeModel;
        body["prompt"] = request.Prompt;
        if (request.Size is not null) body["size"] = request.Size;
        if (request.N is { } n) body["n"] = lumenfall ? Math.Clamp(n, 1, 10) : redPill ? Math.Max(1, n) : n;
        // These providers' native aspect ratios take precedence over the Vercel convenience default.
        var aisa = call.ProviderId == "aisa";
        var nativeImageAspect = call.ProviderId is "segmind" or MonicaProvider.Id or SuprsonicProvider.Id || call.ProviderId == BlackForestLabsProvider.Id
            && call.NativeModel.Trim().Equals(BlackForestLabsProvider.Flux31Image, StringComparison.OrdinalIgnoreCase);
        if (aisa && request.Mask is not null && files is not { Length: > 0 }) throw new ContractException("AIsa image editing requires at least one image.");
        if (!libertAI && !redPill && !impossibl && !aisa && !electronHub && !senseNova && !simplismart && !usesSizeOnly && !inferenceClub && !wai && call.ProviderId != "porten" && request.AspectRatio is not null && (!nativeImageAspect || !body.ContainsKey("aspect_ratio"))) body["aspect_ratio"] = request.AspectRatio;
        if (!libertAI && !redPill && !impossibl && !aisa && !electronHub && !senseNova && !usesSizeOnly && request.Seed is { } seed && (call.ProviderId != "segmind" || !body.ContainsKey("seed"))) body["seed"] = seed;
        OpenAIImagesResponse result;
        var editImage = quiver ? quiverEdit : IsMonicaImageTool(call) || !warnOnUnusedFiles && files is { Length: > 0 } && (call.ProviderId != "aether" || request.Mask is not null);
        if (editImage)
        {
            var edit = BindImageSettings<OpenAIImageEditRequest>(body);
            edit.Images = files;
            edit.Mask = request.Mask is null || warnOnUnusedMask ? null : ImageReference(request.Mask);
            result = provider switch
            {
                DeepInfraProvider deepInfra => await deepInfra.EditPrimitiveImageAsync(edit, call.Headers, call.Ct),
                Streaik.Providers.NetMind.NetMindProvider netMind => await netMind.EditPrimitiveImageAsync(edit, call.Headers, call.Ct),
                Streaik.Providers.MumeAI.MumeAIProvider mume => await mume.GenerateWithReferencesAsync(edit, call.Headers, call.Ct),
                Streaik.Providers.Melious.MeliousProvider melious => await melious.GenerateWithReferencesAsync(edit, call.Headers, call.Ct),
                NanoGPTProvider nano => await nano.GenerateWithReferencesAsync(edit, call.Headers, call.Ct),
                TokenLabProvider tokenLab => await tokenLab.EditPrimitiveImageAsync(edit, call.Headers, call.Ct),
                LogfareProvider logfare => await logfare.EditPrimitiveImageAsync(edit, call.Headers, call.Ct),
                Streaik.Providers.TrueFoundry.TrueFoundryProvider foundry => await foundry.EditImageAsync(edit, call.Headers, call.Ct, primitive: true),
                _ => await provider.EditImageAsync(edit, call.Headers, call.Ct)
            };
        }
        else
        {
            var generation = BindImageSettings<OpenAIImageGenerationRequest>(body);
            if (quiver && files is { Length: > 0 })
                (generation.AdditionalProperties ??= []).TryAdd("references", JsonSerializer.SerializeToElement(
                    files.Select(file => QuiverAIProvider.ImageInput(file.ImageUrl ?? throw new ContractException("QuiverAI requires image references."))), Web));
            if (call.ProviderId == "openai" && call.NativeModel is "dall-e-2" or "dall-e-3") generation.ResponseFormat = "b64_json";
            if (electronHub) generation.ResponseFormat = "b64_json";
            result = provider switch
            {
                DeepInfraProvider deepInfra => await deepInfra.GeneratePrimitiveImageAsync(generation, call.Headers, call.Ct),
                EuqaiProvider euqai => await euqai.GeneratePrimitiveImageAsync(generation, call.Headers, call.Ct),
                Streaik.Providers.TrueFoundry.TrueFoundryProvider foundry => await foundry.GeneratePrimitiveImageAsync(generation, call.Headers, call.Ct),
                _ => await provider.GenerateImageAsync(generation, call.Headers, call.Ct)
            };
        }
        if (aisa)
        {
            using var delivery = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(AIsaProvider.AssetClient);
            await AIsaProvider.InlineImagesAsync(delivery, result, call.Ct);
        }
        if (alphaNeural)
        {
            using var delivery = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(AlphaNeuralProvider.Assets);
            await AlphaNeuralProvider.InlineImagesAsync(delivery, result, call.Ct);
        }
        if (provider is ApertisProvider apertis) await apertis.InlineImagesAsync(result, call.Ct);
        if (provider is ElectronHubProvider electronHubProvider) await electronHubProvider.InlineImagesAsync(result, call.Ct);
        if (provider is LumenfallProvider lumenfallProvider && options?.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } lumenFormat
            && lumenFormat.GetString() == "url") await lumenfallProvider.InlineImagesAsync(result, call.Ct);
        if (!editImage && provider is ApiAirforceProvider airforce && options?.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } format
            && format.GetString() == "url") await airforce.InlineImagesAsync(result, call.Ct);
        var providerWarnings = result.AdditionalProperties?.GetValueOrDefault("warnings") is { ValueKind: JsonValueKind.Array } warnings
            ? warnings.EnumerateArray().Select(static item => (object)item).ToList() : [];
        var frontiere = call.ProviderId == Streaik.Providers.FrontiereAI.FrontiereAIProvider.Id;
        if ((call.ProviderId == "porten" || simplismart || wai) && string.IsNullOrWhiteSpace(request.Size) && !string.IsNullOrWhiteSpace(request.AspectRatio))
            providerWarnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        if (call.ProviderId == "synexa")
        {
            if (request.N is > 1) providerWarnings.Add(new { type = "unsupported", feature = "n" });
            if (files is { Length: > 1 }) providerWarnings.Add(new { type = "unsupported", feature = "files", details = "Only the first file is used." });
        }
        if ((libertAI || aisa || electronHub || call.ProviderId == EuqaiProvider.Id || ovhcloud || frontiere || senseNova) && request.Seed.HasValue)
            providerWarnings.Add(new { type = "unsupported", feature = "seed" });
        if ((libertAI || electronHub || frontiere || senseNova || aisa && string.IsNullOrWhiteSpace(request.Size)) && !string.IsNullOrWhiteSpace(request.AspectRatio))
            providerWarnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        if (call.ProviderId == "aether")
        {
            if (files is { Length: > 0 }) providerWarnings.Add(new { type = "unsupported", feature = "files" });
            if (request.Seed.HasValue) providerWarnings.Add(new { type = "unsupported", feature = "seed" });
            if (!string.IsNullOrWhiteSpace(request.AspectRatio)) providerWarnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        }
        if (warnOnUnusedFiles && files is { Length: > 0 }) providerWarnings.Add(new { type = "unsupported", feature = "files" });
        if (warnOnUnusedMask && request.Mask is not null) providerWarnings.Add(new { type = "unsupported", feature = "mask" });
        if ((redPill || impossibl) && request.Seed.HasValue) providerWarnings.Add(new { type = "unsupported", feature = "seed" });
        if ((redPill || impossibl && string.IsNullOrWhiteSpace(request.Size)) && !string.IsNullOrWhiteSpace(request.AspectRatio))
            providerWarnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        if (redPill && request.N is < 1) providerWarnings.Add(new { type = "clamped", feature = "n", details = "RedPill requires at least one image." });
        if (usesSizeOnly && request.Seed.HasValue) providerWarnings.Add(new { type = "unsupported", feature = "seed" });
        if ((usesSizeOnly || inferenceClub) && !string.IsNullOrWhiteSpace(request.AspectRatio))
            providerWarnings.Add(new { type = "unsupported", feature = parasail ? "aspect_ratio" : "aspectRatio" });
        if (lumenfall && request.N is (< 1 or > 10))
            providerWarnings.Add(new { type = "clamped", feature = "n", details = "Lumenfall supports 1 to 10 images per request." });
        if (alphaNeural)
        {
            if (request.Seed.HasValue) providerWarnings.Add(new { type = "unsupported", feature = "seed" });
            if (!string.IsNullOrWhiteSpace(request.AspectRatio) && string.IsNullOrWhiteSpace(request.Size))
                providerWarnings.Add(new { type = "unsupported", feature = "aspectRatio" });
        }
        var (responseBody, responseHeaders) = ImageProviderUsage.Details(result);
        var googleUsage = call.ProviderId == "google" ? ImageProviderUsage.Get(result) : default;
        var metadata = GatewayPricing.Image(call, result, editImage);
        // The Vercel Images response only has a headers slot, not a response body slot.
        if (responseBody.ValueKind == JsonValueKind.Object)
        {
            var native = responseBody.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
            if (metadata?.GetValueOrDefault(call.ProviderId) is { ValueKind: JsonValueKind.Object } prior)
                foreach (var field in prior.EnumerateObject()) native[field.Name] = field.Value;
            (metadata ??= [])[call.ProviderId] = JsonSerializer.SerializeToElement(native, Web);
        }
        var outbound = new ImageResponse
        {
            Images = result.Data?.Select(item => VercelImageData(item, result.OutputFormat, call.ProviderId == "digitalocean")).ToArray(),
            ProviderMetadata = metadata,
            Warnings = providerWarnings,
            Response = new() { ModelId = call.Model, Timestamp = DateTime.UtcNow, Headers = responseHeaders },
            Usage = result.Usage is { } usage ? new() { InputTokens = usage.InputTokens, OutputTokens = usage.OutputTokens, TotalTokens = usage.TotalTokens }
                : googleUsage.ValueKind == JsonValueKind.Object ? new() { InputTokens = GoogleCount("total_input_tokens"),
                    OutputTokens = GoogleCount("total_output_tokens"), TotalTokens = GoogleCount("total_tokens") } : null
        };
        await context.Response.WriteAsJsonAsync(outbound, Web, call.Ct);
        var nativeUsage = call.ProviderId is SuprsonicProvider.Id or InferencePortAIProvider.Id or LinkeAIProvider.Id or RendergridProvider.Id or CuddlerProvider.Id or HopscotchLabsProvider.Id or NRouterProvider.Id or AltareProvider.Id or NodionProvider.Id or CortecsProvider.Id or TrueOpenProvider.Id ? ImageProviderUsage.Get(result) : default;
        if (call.ProviderId == "fotohub") nativeUsage = Streaik.Providers.FOTOhub.FOTOhubProvider.MediaUsage(metadata) ?? default;
        call.ObserveUsage(nativeUsage.ValueKind == JsonValueKind.Object ? nativeUsage : outbound.Usage ?? (object?)(call.ProviderId is AlbastarProvider.Id or CheaperInferenceProvider.Id or AltareProvider.Id or NodionProvider.Id
            ? new { generated_images = outbound.Images?.Count() } : null), GatewayPricing.Cost(outbound.ProviderMetadata));

        int? GoogleCount(string name) => MediaHttp.Property(googleUsage, name) is { ValueKind: JsonValueKind.Number } value
            && value.TryGetInt32(out var count) && count >= 0 ? count : null;
    }

    private static string VercelImageData(OpenAIImageData item, string? format, bool allowUrl)
    {
        // DigitalOcean's SDK surface returns image URLs as well as inline images. Do not fetch them at the gateway.
#pragma warning disable CS0618 // Compatibility with upstream URL outputs, only on the SDK image endpoint.
        if (allowUrl && item.B64Json is null && Uri.TryCreate(item.Url, UriKind.Absolute, out var url)
            && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0) return item.Url!;
#pragma warning restore CS0618
        var image = item.B64Json ?? throw new IOException("The provider did not return an inline image.");
        var mediaType = format?.ToLowerInvariant() switch
        {
            "png" => "image/png", "jpeg" or "jpg" => "image/jpeg", "webp" => "image/webp",
            "gif" => "image/gif", "svg" => "image/svg+xml", "avif" => "image/avif", "bmp" => "image/bmp", _ => null
        };
        return mediaType is null || image.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? image : $"data:{mediaType};base64,{image}";
    }

    private static T BindImageSettings<T>(JsonObject body) where T : class
    {
        try { return body.Deserialize<T>(Web) ?? throw new JsonException(); }
        catch (JsonException) { throw new ContractException("Invalid image settings."); }
    }

    private static OpenAIImageReference ImageReference(ImageFile file)
        => new() { ImageUrl = file is ImageFileUrl url ? url.Url : $"data:{file.MediaType};base64,{file.Data}" };

    private sealed record VideoReference(string Operation, string Model);

    private static async Task StartVideoAsync(HttpContext context)
    {
        var request = await ReadAsync<VideoRequest>(context, Web);
        var call = new GatewayCall(context, request.Model);
        if (call.ProviderId == PerplexityProvider.Id)
            throw new ContractException("Perplexity video is available through streaming chat, not asynchronous video jobs.", 422);
        // Some workflows do not need a prompt, e.g. JSON2Video scenes/templates and LTX video editing.
        if (call.ProviderId is not (VoizumProvider.Id or RendergridProvider.Id or CuddlerProvider.Id or "aderra" or "atlascloud" or "bria" or "decart" or HopscotchLabsProvider.Id or "inferel" or "json2video" or "ltx" or "runway" or "spacexsi" or "together" or "vanceai" or "vidu" or Streaik.Providers.SandAI.SandAIProvider.Id or Streaik.Providers.OnlyPixAI.OnlyPixAIProvider.Id or StorkAIProvider.Id or VoiceMakerProvider.Id) && (call.ProviderId != "blackforestlabs"
            || call.NativeModel.ToLowerInvariant() is not ("flux-3-video-draft-enhance" or "flux-tools/video-upscale-v1")))
            Need(request.Prompt, "prompt");
        var provider = call.Require<IVideoProvider>();
        var references = new GatewayReferences(call, "video");
        request.Model = call.NativeModel;
        var result = await provider.StartVideoAsync(request, call.Headers, call.Ct);
        result.Operation = ProtectVideo(call, references, result.Operation);
        result.Response.ModelId = call.Model;
        if (MediaPollDelay(provider) is { } delay) context.Response.Headers.RetryAfter = delay.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (provider is Streaik.Providers.SandAI.SandAIProvider)
            context.Response.Headers.RetryAfter = Streaik.Providers.SandAI.SandAIProvider.PollSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else if (provider is StorkAIProvider)
            context.Response.Headers.RetryAfter = StorkAIProvider.PollSeconds(call.NativeModel).ToString(System.Globalization.CultureInfo.InvariantCulture);
        else if (provider is FlexAIProvider)
            context.Response.Headers.RetryAfter = FlexAIProvider.VideoPollSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else if (provider is TrueOpenProvider) context.Response.Headers.RetryAfter = TrueOpenProvider.PollSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else if (provider is FastInfraProvider)
            context.Response.Headers.RetryAfter = FastInfraProvider.PollSeconds(call.NativeModel).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await context.Response.WriteAsJsonAsync(result, Web, call.Ct);
        if (provider is Streaik.Providers.FOTOhub.FOTOhubProvider)
            call.ObserveUsage(Streaik.Providers.FOTOhub.FOTOhubProvider.MediaUsage(result.ProviderMetadata), GatewayPricing.Cost(result.ProviderMetadata));
        else ObserveVideoStart(call, result);
    }

    private static void ObserveVideoStart(GatewayCall call, VideoOperationStartResult result)
    {
        if (call.ProviderId == NRouterProvider.Id)
        {
            call.ObserveUsage(new { generated_videos = 1 }, GatewayPricing.Cost(result.ProviderMetadata));
            return;
        }
        if (call.ProviderId != CheaperInferenceProvider.Id) return;
        var metadata = result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) ?? default;
        call.ObserveUsage(new { generated_videos = CheaperMediaCount(metadata, "videos") }, GatewayPricing.Cost(result.ProviderMetadata));
    }

    private static int? CheaperMediaCount(JsonElement body, string field)
        => MediaHttp.Property(body, field) is { ValueKind: JsonValueKind.Array } collection ? collection.GetArrayLength() : null;

    private static async Task VideoStatusAsync(HttpContext context)
    {
        var call = new GatewayCall(context, $"{context.Request.RouteValues["providerId"]}/video");
        var reference = new GatewayReferences(call, "video").Read<VideoReference>((string)context.Request.RouteValues["operation"]!);
        // The route identifies only the provider. Attribute the poll to the original protected model.
        call = new GatewayCall(context, reference.Model);
        var provider = call.Require<IVideoProvider>();
        var result = await provider.GetVideoAsync(reference.Operation, call.Headers, call.Ct);
        result.Response.ModelId = reference.Model;
        if (result is VideoOperationPendingResult && MediaPollDelay(provider) is { } delay)
            context.Response.Headers.RetryAfter = delay.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (provider is Streaik.Providers.SandAI.SandAIProvider && result is VideoOperationPendingResult)
            context.Response.Headers.RetryAfter = Streaik.Providers.SandAI.SandAIProvider.PollSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else if (provider is StorkAIProvider && result is VideoOperationPendingResult)
            context.Response.Headers.RetryAfter = StorkAIProvider.PollSeconds(reference.Operation.Split(':', 2)[0]).ToString(System.Globalization.CultureInfo.InvariantCulture);
        else if (provider is FlexAIProvider && result is VideoOperationPendingResult)
            context.Response.Headers.RetryAfter = FlexAIProvider.VideoPollSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else if (provider is TrueOpenProvider && result is VideoOperationPendingResult) context.Response.Headers.RetryAfter = TrueOpenProvider.PollSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else if (provider is FastInfraProvider && result is VideoOperationPendingResult)
            context.Response.Headers.RetryAfter = FastInfraProvider.PollSeconds(reference.Model[(FastInfraProvider.Id.Length + 1)..]).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (result is VideoOperationCompletedResult || call.ProviderId == SpaceXSIProvider.Id && result is not VideoOperationPendingResult)
            result.ProviderMetadata = GatewayPricing.AttachReportedUsage(call.ProviderId, result.ProviderMetadata);
        ObserveVideoDuration(call, result);
        await context.Response.WriteAsJsonAsync(result, Web, call.Ct);
    }

    private static TimeSpan? MediaPollDelay(IVideoProvider provider) => provider switch
    {
        AIANDProvider => TimeSpan.FromSeconds(2),
        SoniloProvider => TimeSpan.FromSeconds(SoniloProvider.PollSeconds),
        FluenceProvider => TimeSpan.FromSeconds(11),
        RendergridProvider grid => TimeSpan.FromSeconds(grid.PollSeconds),
        CuddlerProvider cuddler => TimeSpan.FromSeconds(cuddler.PollSeconds),
        VoizumProvider => TimeSpan.FromSeconds(2),
        _ => null
    };

    private static void ObserveVideoDuration(GatewayCall call, VideoOperationStatusResult result)
    {
        if (call.ProviderId is AIANDProvider.Id or CicoraProvider.Id && result is VideoOperationCompletedResult)
            call.ObserveUsage(MediaHttp.NativeUsage(result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) ?? default), GatewayPricing.Cost(result.ProviderMetadata));
        if (call.ProviderId == FluenceProvider.Id && result is not VideoOperationPendingResult && GatewayPricing.Cost(result.ProviderMetadata) is { } cost)
            call.ObserveUsage(null, cost);
        if (call.ProviderId is CuddlerProvider.Id or RendergridProvider.Id or LinkeAIProvider.Id or VoizumProvider.Id && result is VideoOperationCompletedResult
            && result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) is { } native)
            call.ObserveUsage(MediaHttp.Property(native, call.ProviderId == RendergridProvider.Id ? "video" : "usage"), GatewayPricing.Cost(result.ProviderMetadata));
        if (call.ProviderId == AlbastarProvider.Id && result is VideoOperationCompletedResult
            && result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) is { } job)
            call.ObserveUsage(MediaHttp.UsageCounts(MediaHttp.Array(MediaHttp.Property(job, "results")).FirstOrDefault(), "duration_s"));
    }

    private static async Task NativeEmbeddingsAsync(HttpContext context)
    {
        var request = await ReadAsync<OpenAIEmbeddingRequest>(context, Web);
        var call = new GatewayCall(context, request.Model);
        var structuredInput = request.Input.ValueKind == JsonValueKind.Object && (call.ProviderId == Streaik.Providers.Octen.OctenProvider.Id
            && Streaik.Providers.Octen.OctenProvider.IsVlEmbedding(call.NativeModel)
            || call.ProviderId is TarkaProvider.Id or LunaRouteProvider.Id
            || call.ProviderId == SarashinaProvider.Id && call.NativeModel == SarashinaProvider.VisionEmbeddingModel);
        if (!structuredInput && request.Input.ValueKind is not (JsonValueKind.Array or JsonValueKind.String)) throw new ContractException("'input' is required.");
        request.Model = call.NativeModel;
        var provider = call.Require<IEmbeddingsProvider>();
        OpenAIEmbeddingResponse result;
        if (provider is Streaik.Providers.NeuronAI.NeuronAIProvider neuron)
        {
            var (embedding, _, headers) = await neuron.EmbedWithMetadataAsync(request, call.Headers, call.Ct);
            result = embedding;
            ForwardMediaHeaders(context, headers.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!));
        }
        else if (provider is IEmbeddingMetadataProvider raw && provider is EndpointRouterProvider or HindsightProvider or GenZiAIProvider or LibertAIProvider or OpenAdapterProvider or CheaperInferenceProvider or AltareProvider or NodionProvider or OpenCodeInferenceProvider
            or SiemaAIProvider or AudomeProvider or FluenceProvider or CicoraProvider or InferenceAPIsProvider or InferencePortAIProvider or PerplexityProvider or Streaik.Providers.VidmanAI.VidmanAIProvider or OptidataProvider or SkytellsProvider
            or Streaik.Providers.Telnyx.TelnyxProvider or Streaik.Providers.TrueFoundry.TrueFoundryProvider or CompatibleBatchGatewayAudio or LunaRouteProvider or TesseraProvider
            or Streaik.Providers.CARouter.CARouterProvider or Streaik.Providers.CanRouter.CanRouterProvider or MixlayerProvider)
        {
            var (embedding, body, headers) = await raw.EmbedWithMetadataAsync(request, call.Headers, call.Ct);
            var wire = MediaHttp.ToObject(body);
            wire["model"] = call.ResponseModel(embedding.Model);
            if (provider is AltareProvider && AltareProvider.HeaderCost(headers) is { } amount)
                context.Response.Headers[AltareProvider.CostHeader] = amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (provider is NodionProvider or InferencePortAIProvider) ForwardMediaHeaders(context, NativeHttp.SafeResponseMetadataHeaderValues(headers));
            await context.Response.WriteAsJsonAsync(wire, Web, call.Ct);
            call.ObserveUsage(provider is SiemaAIProvider or EndpointRouterProvider or HindsightProvider or GenZiAIProvider or InferenceAPIsProvider or InferencePortAIProvider or AltareProvider or PerplexityProvider or Streaik.Providers.VidmanAI.VidmanAIProvider or OptidataProvider or SkytellsProvider or NodionProvider or OpenCodeInferenceProvider
                or Streaik.Providers.CARouter.CARouterProvider or Streaik.Providers.CanRouter.CanRouterProvider or MixlayerProvider ? MediaHttp.Property(body, "usage") : embedding.Usage,
                await GatewayPricing.EmbeddingCostAsync(call, embedding, body, headers));
            return;
        }
        else result = await provider.EmbedAsync(request, call.Headers, call.Ct);
        var cost = await GatewayPricing.EmbeddingCostAsync(call, result);
        result.Model = call.Model;
        await context.Response.WriteAsJsonAsync(result, Web, call.Ct);
        call.ObserveUsage(result.Usage, cost);
    }

    private static async Task EmbeddingsAsync(HttpContext context)
    {
        var request = await ReadAsync<EmbeddingRequest>(context, Web);
        var call = new GatewayCall(context, request.Model);
        if (request.Values?.Any() != true) throw new ContractException("'values' is required.");
        var native = new OpenAIEmbeddingRequest { Model = call.NativeModel,
            Input = JsonSerializer.SerializeToElement(request.Values, Web), Dimensions = request.Dimensions, EncodingFormat = "float",
            AdditionalProperties = call.ProviderId == "isaacus"
                ? SelectedOptions(call, request.ProviderOptions, "model", "input", "encoding_format") // Isaacus accepts native null dimensions.
                : SelectedOptions(call, request.ProviderOptions, "model", "input", "dimensions", "encoding_format") };
        OpenAIEmbeddingResponse result;
        EmbeddingResponseMetadata? metadata = null;
        Dictionary<string, string?>? upstreamHeaders = null;
        if (call.Get<IEmbeddingMetadataProvider>() is { } provider)
        {
            var (embedding, body, headers) = await provider.EmbedWithMetadataAsync(native, call.Headers, call.Ct);
            result = embedding;
            if (provider is PerplexityProvider && MediaHttp.Array(MediaHttp.Property(body, "data")).Any(item => MediaHttp.Property(item, "data").ValueKind == JsonValueKind.Array))
                throw new ContractException("Grouped Perplexity embeddings require the native embeddings endpoint.", 422);
            upstreamHeaders = headers;
            metadata = new() { Body = body,
                Headers = (provider is InferenceAPIsProvider ? InferenceAPIsProvider.PublicHeaders(headers) : headers)
                    .Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) };
        }
        else result = await call.Require<IEmbeddingsProvider>().EmbedAsync(native, call.Headers, call.Ct);
        var outbound = new EmbeddingResponse
        {
            Embeddings = result.Data.OrderBy(item => item.Index).Select(item => item.Embedding.Deserialize<double[]>() ?? throw new JsonException()).ToArray(),
            ProviderMetadata = GatewayPricing.CostMetadata(await GatewayPricing.EmbeddingCostAsync(call, result, metadata?.Body is JsonElement raw ? raw : default, upstreamHeaders)),
            Usage = result.Usage is { } usage ? new() { Tokens = usage.TotalTokens } : null, Response = metadata
        };
        await context.Response.WriteAsJsonAsync(outbound, Web, call.Ct);
        call.ObserveUsage(call.ProviderId is SiemaAIProvider.Id or LowRouterProvider.Id or NRouterProvider.Id or HindsightProvider.Id or GenZiAIProvider.Id or TarkaProvider.Id or LuxiaProvider.Id or InferenceAPIsProvider.Id or InferencePortAIProvider.Id or AltareProvider.Id or Streaik.Providers.VidmanAI.VidmanAIProvider.Id or OptidataProvider.Id or SkytellsProvider.Id or NodionProvider.Id
            or "carouter" or "canrouter" or "mixlayer" && metadata?.Body is JsonElement wire
            ? MediaHttp.Property(wire, "usage") : outbound.Usage, GatewayPricing.Cost(outbound.ProviderMetadata));
    }

    private static async Task RerankAsync(HttpContext context)
    {
        var request = await ReadAsync<RerankingRequest>(context, Web);
        Need(request.Query, "query");
        if (request.Documents?.Values.ValueKind != JsonValueKind.Array || request.TopN is <= 0)
            throw new ContractException("'documents' must contain an array, and topN must be positive.");
        var call = new GatewayCall(context, request.Model);
        request.Model = call.NativeModel;
        var result = await call.Require<IRerankingProvider>().RerankAsync(request, call.Headers, call.Ct);
        if (call.ProviderId == TesseraProvider.Id && result.Response.Body is JsonElement tessera)
            call.ObserveUsage(MediaHttp.Property(tessera, "meta"));
        if (call.ProviderId == QevronProvider.Id && result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) is { } ranking)
            call.ObserveUsage(MediaHttp.Property(MediaHttp.Property(ranking, "meta"), "tokens"));
        result.Response.ModelId = call.ResponseModel(result.Response.ModelId);
        result.ProviderMetadata = GatewayPricing.AttachReportedUsage(call.ProviderId, result.ProviderMetadata);
        if (call.ProviderId is HindsightProvider.Id or CheaperInferenceProvider.Id or LunaRouteProvider.Id && result.Response.Body is JsonElement body)
            call.ObserveUsage(MediaHttp.Property(MediaHttp.Property(body, "meta"), "billed_units"), GatewayPricing.Cost(result.ProviderMetadata));
        else if (call.ProviderId is TarkaProvider.Id or InferenceAPIsProvider.Id or AltareProvider.Id or NodionProvider.Id or SarashinaProvider.Id or CortecsProvider.Id
            or "carouter" or "canrouter" && result.Response.Body is JsonElement native)
            call.ObserveUsage(MediaHttp.Property(native, "usage"), GatewayPricing.Cost(result.ProviderMetadata));
        else if (call.ProviderId == ZetaProvider.Id)
            call.ObserveUsage(new { input_documents = request.Documents.Values.GetArrayLength() });
        await context.Response.WriteAsJsonAsync(result, Web, call.Ct);
    }

    private static async Task RealtimeTokenAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        var call = new GatewayCall(context, (string?)context.Request.RouteValues["model"]);
        var request = await ReadAsync<RealtimeTokenRequest>(context, Web);
        var provider = call.Require<IRealtimeTokenProvider>();
        var headers = call.Headers;
        if (provider is Streaik.Providers.PyAI.PyAIProvider)
        {
            // Never trust a client-supplied allowed_origins option or a wildcard CORS policy.
            var origin = context.Request.Headers.Origin;
            var policyProvider = context.RequestServices.GetService<Microsoft.AspNetCore.Cors.Infrastructure.ICorsPolicyProvider>();
            var policy = policyProvider is null ? null : await policyProvider.GetPolicyAsync(context, null);
            var configured = context.RequestServices.GetService<IConfiguration>()?.GetSection("Realtime:BrowserOrigins").Get<string[]>();
            if (origin.Count != 1 || origin[0] is not { } exact || !Streaik.Providers.PyAI.PyAIProvider.IsBrowserOrigin(exact)
                || !(configured?.Contains(exact, StringComparer.Ordinal) == true || policy?.Origins.Contains(exact, StringComparer.Ordinal) == true))
                throw new ContractException("PyAI Omni requires an approved browser origin.", 403);
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Origin"] = exact };
        }
        if (provider is VoiceLabProvider voiceLab && call.NativeModel == VoiceLabProvider.Sado)
        {
            var ice = await voiceLab.IceAsync(call.Ct);
            await context.Response.WriteAsJsonAsync(new { providerMetadata = new { voicelab = ice } }, Web, call.Ct);
            return;
        }
        if (provider is RetellAIProvider retell)
        {
            var (credential, details) = await retell.CreateWebCallAsync(call.NativeModel, request, headers, call.Ct);
            await context.Response.WriteAsJsonAsync(new { credential.Token, credential.Url, credential.ExpiresAt,
                providerMetadata = new { retellai = details } }, Web, call.Ct);
            return;
        }
        var result = await provider.CreateRealtimeTokenAsync(call.NativeModel, request, headers, call.Ct);
        await context.Response.WriteAsJsonAsync(result, Web, call.Ct);
    }

    private static async Task NativeRealtimeTokenAsync(HttpContext context)
    {
        var request = await ReadAsync<JsonObject>(context, Web);
        var session = request["session"] as JsonObject;
        var isTranscription = ReadString(session?["type"]) == "transcription";
        var transcription = isTranscription ? InputTranscription(session) : null;
        var sessionModel = ReadString(session?["model"]);
        var routeModel = ReadString(request["model"]);
        var inputModel = ReadString(transcription?["model"]);
        var model = isTranscription ? routeModel ?? inputModel : sessionModel ?? routeModel;
        var call = new GatewayCall(context, model);
        context.Response.Headers.CacheControl = "no-store";
        if (call.ProviderId == Db60Provider.Id) throw new ContractException("Use the realtime token broker for 60dB agents.", 422);
        if (call.ProviderId == RetellAIProvider.Id) throw new ContractException("Use the realtime token broker for Retell AI Web calls.", 422);
        if (isTranscription && (call.ProviderId is not ("openai" or "morph") || transcription is null || sessionModel is not null ||
            string.IsNullOrWhiteSpace(inputModel) || (inputModel != call.NativeModel && inputModel != call.Model)))
            throw new ContractException("Use an OpenAI or Morph model in session.audio.input.transcription.model for a transcription session.");
        if (call.Get<IOpenAIRealtimeProvider>() is { } provider)
        {
            if (session is null) { session = new JsonObject(); request["session"] = session; }
            request.Remove("model");
            if (isTranscription) transcription!["model"] = call.NativeModel;
            else
            {
                session["type"] ??= "realtime";
                session["model"] = call.NativeModel;
            }
            var result = await provider.CreateClientSecretAsync(request, call.Headers, call.Ct);
            if (JsonNode.Parse(result.GetRawText()) is not JsonObject response) throw new JsonException();
            if (response["session"] is JsonObject returned)
            {
                if (isTranscription)
                {
                    if (InputTranscription(returned) is { } returnedInput) returnedInput["model"] = call.Model;
                }
                else returned["model"] = call.Model;
            }
            await context.Response.WriteAsJsonAsync(response, Web, call.Ct);
        }
        else
        {
            var options = request["providerOptions"] ?? session?["providerOptions"];
            var tokenRequest = new RealtimeTokenRequest
            {
                SessionConfig = options is null ? null : new()
                {
                    ProviderOptions = options.Deserialize<Dictionary<string, JsonElement>>(Web)
                }
            };
            var result = await call.Require<IRealtimeTokenProvider>().CreateRealtimeTokenAsync(call.NativeModel, tokenRequest, call.Headers, call.Ct);
            await context.Response.WriteAsJsonAsync(new { value = result.Token, expires_at = result.ExpiresAt, url = result.Url }, Web, call.Ct);
        }

        static string? ReadString(JsonNode? value) => value is JsonValue node && node.TryGetValue<string>(out var text) ? text : null;
        static JsonObject? InputTranscription(JsonObject? value)
            => (((value?["audio"] as JsonObject)?["input"] as JsonObject)?["transcription"] as JsonObject);
    }

    private static async Task RealtimeSessionAsync(HttpContext context)
    {
        var call = new GatewayCall(context, (string?)context.Request.RouteValues["model"]);
        var request = await ReadAsync<RealtimeSessionRequest>(context, Web);
        Need(request.Sdp, "sdp");
        var result = await call.Require<IRealtimeSessionProvider>().CreateRealtimeSessionAsync(call.NativeModel, request, call.Headers, call.Ct);
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(result, Web, call.Ct);
    }

    private static async Task NativeLiveSessionAsync(HttpContext context)
    {
        var request = await ReadAsync<LiveSessionRequest>(context, Web);
        if (request.Session is null || request.Transport is null) throw new ContractException("session and transport are required.");
        var call = new GatewayCall(context, request.Session.Model);
        if (request.Session.Store == true) throw new ContractException("The gateway requires store: false.");
        request.Session.Model = call.NativeModel;
        request.Session.Store = false;
        var provider = call.Get<IOpenAILiveSessionProvider>() ?? throw new ContractException("Provider does not support Live sessions.", 501);
        var result = await provider.CreateLiveSessionAsync(request, call.Headers, call.Ct);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.StatusCode = StatusCodes.Status201Created;
        await context.Response.WriteAsJsonAsync(result, Web, call.Ct);
    }

    private static async Task<IFormCollection> ReadMediaFormAsync(HttpContext context)
    {
        if (!context.Request.HasFormContentType || context.Request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true)
            throw new ContractException("Expected multipart/form-data.", 415);
        if (context.Request.ContentLength > MaxMediaBytes) throw new ContractException("Media request is too large.", 413);
        try
        {
            var form = await context.Request.ReadFormAsync(new Microsoft.AspNetCore.Http.Features.FormOptions { MultipartBodyLengthLimit = MaxMediaBytes }, context.RequestAborted);
            if (form.Files.Sum(file => file.Length) > MaxMediaBytes) throw new ContractException("Media request is too large.", 413);
            return form;
        }
        catch (InvalidDataException) { throw new ContractException("Invalid or oversized multipart request."); }
    }

    private static void Need(string? value, string name)
    { if (string.IsNullOrWhiteSpace(value)) throw new ContractException($"'{name}' is required."); }

    private static void StartMediaStream(GatewayCall call)
    { call.Context.Response.ContentType = "text/event-stream"; call.Context.Response.Headers.CacheControl = "no-cache"; }

    private static Dictionary<string, JsonElement>? SelectedOptions(GatewayCall call, Dictionary<string, JsonElement>? options, params string[] reserved)
        => options?.TryGetValue(call.ProviderId, out var selected) == true && selected.ValueKind == JsonValueKind.Object
            ? selected.EnumerateObject().Where(p => !reserved.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(p => p.Name, p => p.Value) : null;
}
