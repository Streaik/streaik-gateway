using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Catalog;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.OpenAI;
using Streaik.Providers.Ainvented;
using Streaik.Providers.Octen;
using Streaik.Providers.BlackForestLabs;
using Streaik.Providers.DeepInfra;
using Streaik.Providers.EvoLinkAI;
using Streaik.Providers.Helicone;
using Streaik.Providers.InferexAI;
using Streaik.Providers.OVHcloud;
using Streaik.Providers.Requesty;
using Streaik.Providers.RewindAI;
using Streaik.Providers.Routeway;
using Streaik.Providers.Synexa;
using Streaik.Providers.Thalam;
using Streaik.Providers.WAYSCloud;
using Streaik.Providers.XVoice;
using Streaik.Responses;
using Streaik.Responses.Output;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal sealed class GatewayCall
{
    private const string StreamErrorMessage = "The upstream stream ended unexpectedly.";

    public GatewayCall(HttpContext context, string? model, bool activateProvider = true, CancellationToken? cancellationToken = null,
        string? catalogModelType = null)
    {
        Context = context;
        var slash = model?.IndexOf('/') ?? -1;
        if (slash <= 0 || string.IsNullOrWhiteSpace(model![(slash + 1)..]))
            throw new ContractException("Use a qualified model ID: provider/model.");
        Model = model!;
        ProviderId = Model[..slash].ToLowerInvariant();
        NativeModel = Model[(slash + 1)..];
        var registration = Get<ProviderRegistration>() ?? throw new ContractException("Unknown provider.", 404);
        Headers = GatewayHeaders.Select(context.Request.Headers, registration);
        if (activateProvider)
        {
            context.Items[GatewayHeaderAuth.ActiveProvider] = ProviderId;
            if (context.RequestServices.GetService<IProviderCredentials>() is IHeaderProviderCredentials credentials
                && credentials.GetApiKey(ProviderId) is not null) GatewayHeaderAuth.RequireSettings(context, ProviderId);
        }
        Ct = cancellationToken ?? context.RequestAborted;
        CatalogModelType = catalogModelType;
        if (activateProvider && ProviderId == "google") GatewayUsage.TrackGoogle(this);
        if (activateProvider && ProviderId == ASRGEProvider.Id && Get<ITranscriptionProvider>() is ASRGEProvider asr)
            asr.TerminalUsageObserver = usage => ObserveUsage(usage);
        if (activateProvider && ProviderId == CloudRakerProvider.Id && Get<IModelListingProvider>() is CloudRakerProvider cloud)
            cloud.NativeUsageObserver = usage => ObserveUsage(usage);
        if (activateProvider && ProviderId == SawtakArabiProvider.Id && Get<ISpeechProvider>() is SawtakArabiProvider sawtak)
            sawtak.InterruptedCharge = cost => ObserveUsage(null, new GatewayPrice(cost));
        if (activateProvider && ProviderId is AlphaEdgeProvider.Id or LuxiaProvider.Id or NamuProvider.Id)
        {
            // These counters have no token equivalent. Observe them before any chat or audio projection.
            void Measure(object usage) => ObserveUsage(usage);
            switch (Get<IModelListingProvider>())
            {
                case AlphaEdgeProvider alphaEdge: alphaEdge.NativeUsageObserver = Measure; break;
                case LuxiaProvider luxia: luxia.NativeUsageObserver = Measure; break;
                case NamuProvider namu: namu.NativeUsageObserver = Measure; break;
            }
        }
    }

    public HttpContext Context { get; }
    public string Model { get; }
    public string ProviderId { get; }
    public string NativeModel { get; }
    public IReadOnlyDictionary<string, string> Headers { get; private set; }

    // SDK header options obey the same provider allowlist as actual HTTP headers.
    internal void ApplySdkHeaders(Dictionary<string, string?>? options)
    {
        if (options is not { Count: > 0 }) return;
        var headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase);
        var supplied = new HeaderDictionary();
        foreach (var (name, value) in options)
            if (value is not null && !value.Any(char.IsControl)) supplied[name] = value;
        foreach (var (name, value) in GatewayHeaders.Select(supplied, Require<ProviderRegistration>()))
            headers.TryAdd(name, value);
        Headers = headers;
    }

    internal void UseOpenCodeChatSession(string? id)
    {
        if (ProviderId is not (OpenCodeConsoleProvider.Id or OpenCodeGoProvider.Id)
            || Headers.Keys.Any(OpenCodeInferenceProvider.IsSessionHeader) || !OpenCodeInferenceProvider.IsSessionId(id)) return;
        Headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase) { [OpenCodeInferenceProvider.SessionHeader] = id! };
    }
    public CancellationToken Ct { get; }
    internal bool UsesProviderAudioPricing => ProviderId == "google"
        && Get<IChatBridgeProvider>() is GoogleGeminiProvider { UsesNativeAudioPricing: true };
    internal string? CatalogModelType { get; private set; }
    internal OpenCodeInferenceProvider.OpenCodeModel? OpenCodeModel { get; private set; }
    internal CommandCodeProvider.Endpoints? CommandCodeRoutes { get; private set; }
    internal EldrimProvider.Entry? EldrimModel { get; private set; }
    internal TextRouterProvider.Offering? RouterModel { get; private set; }
    internal int? QevronMode { get; private set; }
    private LinkeAIProvider.Offering? linkeModel;
    internal bool LinkeGeminiDefault => linkeModel?.GeminiDefault == true;
    internal bool NodionOcr { get; private set; }
    private bool musherMessagesOnly;

    // These providers publish model modalities; their slugs are not a routing convention.
    internal async Task ResolveCatalogModelAsync(bool vercel = false, bool translatedResponses = false, string? conversationId = null)
    {
        if (Get<IModelListingProvider>() is CommandCodeProvider command)
        {
            var incoming = Context.Request.Headers;
            var session = CommandCodeProvider.SessionHeaders.Select(name => incoming[name].FirstOrDefault()).FirstOrDefault(value => value != null)
                ?? incoming["X-Streaik-Conversation-Id"].FirstOrDefault() ?? conversationId;
            if (session is not null && !CommandCodeProvider.ValidSession(session))
                throw new ContractException("Provide a printable ASCII conversation ID of at most 256 characters.");
            // Stateless callers without an ID can carry the returned ID into subsequent turns.
            if (session is null)
            {
                const string key = "X-Streaik-Conversation-Id";
                session = (string)(Context.Items[key] ??= Guid.NewGuid().ToString());
                Context.Response.Headers[key] = session;
            }
            Headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase) { [CommandCodeProvider.Session] = session };
            CommandCodeRoutes = await command.ResolveAsync(NativeModel, Ct);
            if (CommandCodeRoutes is { Chat: false, Messages: false, Responses: false })
                throw new ContractException("This CommandCode model has no conversational endpoint.", 422);
            CatalogModelType = "language";
            return;
        }
        if (Get<IModelListingProvider>() is QevronProvider qevron)
        {
            QevronMode = await qevron.ResolveModeAsync(NativeModel, Ct);
            CatalogModelType ??= QevronProvider.Kind(QevronMode);
            return;
        }
        if (CatalogModelType is null && Get<IModelListingProvider>() is AIANDProvider aiand)
        {
            await foreach (var model in aiand.ListModelsAsync(Ct))
                if (model.Id == NativeModel && model.Type != "decision") { CatalogModelType = model.Type; break; }
            return;
        }
        if (ProviderId == SuperAgentsLabsProvider.Id && NativeModel.StartsWith("agents/", StringComparison.Ordinal))
            throw new ContractException("Use the realtime broker for Super Agents Labs agents.", 422);
        if (ProviderId == Db60Provider.Id && NativeModel.StartsWith("agents/", StringComparison.Ordinal))
            throw new ContractException("Use the realtime broker for 60dB agents.", 422);
        if (Get<IModelListingProvider>() is LinkeAIProvider linke)
        {
            linkeModel = await linke.ResolveAsync(NativeModel, Ct);
            CatalogModelType = linkeModel.Type;
            return;
        }
        if (Get<IModelListingProvider>() is NeevCloudProvider neev)
        {
            RouterModel = await neev.ResolveAsync(NativeModel, Headers, Ct);
            var types = RouterModel.Types().ToArray();
            CatalogModelType ??= types.FirstOrDefault();
            if (CatalogModelType is null || !types.Contains(CatalogModelType))
                throw new ContractException("The selected NeevCloud model does not offer this capability.", 422);
            return;
        }
        if (Get<IModelListingProvider>() is TextRouterProvider textRouter)
        {
            RouterModel = await textRouter.ResolveAsync(NativeModel, Ct);
            CatalogModelType ??= RouterModel.Types().FirstOrDefault();
            if (CatalogModelType is null or "decision" or "embedding") throw new ContractException("The selected model does not offer a chat protocol.", 422);
            return;
        }
        if (Get<IModelListingProvider>() is EldrimProvider eldrim)
        {
            EldrimModel = await eldrim.ResolveAsync(NativeModel, Ct);
            if (!EldrimModel.Has("chat/completions") && !EldrimModel.Has("messages") && !EldrimModel.Has("responses"))
                throw new ContractException("The selected Eldrim model does not offer a conversational protocol.", 422);
            CatalogModelType = "language";
            return;
        }
        if (Get<IModelListingProvider>() is ModelRushProvider modelRush)
        {
            CatalogModelType = await modelRush.ResolveAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is TrustRouteProvider trustRoute)
        {
            CatalogModelType = await trustRoute.ResolveAsync(NativeModel, Headers, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is OpenCodeInferenceProvider openCode)
        {
            OpenCodeModel = await openCode.FindModelAsync(NativeModel, Ct)
                ?? throw new ContractException("The selected OpenCode model is not available in this catalog.", 422);
            CatalogModelType = OpenCodeModel.Model.Type;
            return;
        }
        if (Get<IModelListingProvider>() is MsingiAIProvider msingi)
        {
            CatalogModelType = await msingi.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is Streaik.Providers.Kataleptic.KatalepticProvider kataleptic)
        {
            CatalogModelType = await kataleptic.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IChatAudioRoutingProvider>() is Streaik.Providers.Anymize.AnymizeProvider anymize && anymize.IsTranscriptionModel(NativeModel))
        {
            CatalogModelType = "transcription";
            return;
        }
        if ((vercel || translatedResponses) && ProviderId == MusherProvider.Id && Get<IModelListingProvider>() is MusherProvider musher)
        {
            musherMessagesOnly = await musher.IsMessagesOnlyAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == Streaik.Providers.PrunaAI.PrunaAIProvider.Id && Streaik.Providers.PrunaAI.PrunaAIProvider.IsVideoModel(NativeModel))
            throw new ContractException("Use the video endpoint for PrunaAI video models.", 422);
        if (ProviderId == BlackForestLabsProvider.Id && NativeModel.Trim().Equals(BlackForestLabsProvider.Flux31Video, StringComparison.OrdinalIgnoreCase))
            throw new ContractException("Use the video endpoint for FLUX 3.1 Video.", 422);
        if (Get<IModelListingProvider>() is Streaik.Providers.Nodion.NodionProvider nodion)
        {
            var kind = await nodion.ResolveKindAsync(NativeModel, Ct);
            NodionOcr = kind == "ocr";
            CatalogModelType ??= kind switch { "chat" or "ocr" => "language", "stt" => "transcription", "tts" => "speech", "image" => "image", _ => null };
            return;
        }
        if (CatalogModelType is not null) return;
        if (ProviderId == Streaik.Providers.CanRouter.CanRouterProvider.Id)
        {
            CatalogModelType = Streaik.Providers.CanRouter.CanRouterProvider.GuessType(NativeModel);
            if (!vercel || CatalogModelType != "language") return;
        }
        if (Get<IModelListingProvider>() is CuddlerProvider cuddler)
        {
            CatalogModelType = await cuddler.ResolveTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is RendergridProvider rendergrid)
        {
            CatalogModelType = await rendergrid.ResolveTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is TrueOpenProvider trueOpen)
        {
            CatalogModelType = await trueOpen.ResolveTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is NavyAIProvider navy)
        {
            CatalogModelType = await navy.ResolveMediaTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is InferencePortAIProvider port)
        {
            CatalogModelType = await port.ResolveTypeAsync(NativeModel, Ct);
            if (CatalogModelType is "decision" or "embedding") throw new ContractException("The selected model does not offer a chat protocol.", 422);
            return;
        }
        if (Get<IModelListingProvider>() is ExperientialLabsProvider experiential)
        {
            CatalogModelType = await experiential.ResolveMediaTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IChatAudioRoutingProvider>() is AxForgeProvider axForge)
        {
            CatalogModelType = axForge.IsSpeechModel(NativeModel) ? "speech" : axForge.IsTranscriptionModel(NativeModel) ? "transcription"
                : await axForge.IsImageModelAsync(NativeModel, Ct) ? "image" : null;
            return;
        }
        if (Get<IChatAudioRoutingProvider>() is SovrGPTProvider sovr)
        {
            CatalogModelType = sovr.IsSpeechModel(NativeModel) ? "speech" : sovr.IsTranscriptionModel(NativeModel) ? "transcription" : null;
            return;
        }
        if (Get<IModelListingProvider>() is CompatibleBatchGatewayAudio batchGateway)
        {
            try
            {
                await foreach (var model in batchGateway.ListModelsAsync(Ct))
                {
                    if (model.Id != NativeModel) continue;
                    GatewayModelMetadata.Normalize(model, ProviderId);
                    if (model.Type is "image" or "speech" or "transcription") CatalogModelType = model.Type;
                    return;
                }
            }
            catch (Exception ex) when (!Ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                // Limited catalog access must not prevent ordinary text inference.
            }
            return;
        }
        if (Get<IModelListingProvider>() is SandBaseProvider sandbase)
        {
            CatalogModelType = await sandbase.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is Streaik.Providers.IonRouter.IonRouterProvider ionRouter)
        {
            CatalogModelType = await ionRouter.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is FastRouterProvider fastRouter)
        {
            CatalogModelType = await fastRouter.ResolveMediaTypeAsync(NativeModel, Ct);
            if (CatalogModelType == "decision") throw new ContractException("Use the Decisions endpoint for this FastRouter model.", 422);
            return;
        }
        if (Get<IModelListingProvider>() is InferwayProvider inferway)
        {
            CatalogModelType = await inferway.ResolveModelTypeAsync(NativeModel, Ct);
            if (CatalogModelType == "decision") throw new ContractException("Use the Decisions endpoint for this Inferway model.", 422);
            return;
        }
        if (Get<IModelListingProvider>() is CicoraProvider cicora)
        {
            CatalogModelType = await cicora.ResolveModelTypeAsync(NativeModel, Ct);
            if (CatalogModelType is "decision" or "embedding" || !vercel && CatalogModelType == "music")
                throw new ContractException("Select the corresponding Cicora inference route.", 422);
            return;
        }
        if (Get<IModelListingProvider>() is TranslationSpeechProvider task)
        {
            CatalogModelType = task.IsSpeechModel(NativeModel) ? "speech" : task.IsTranscriptionModel(NativeModel) ? "transcription"
                : ProviderId == OyuProvider.Id && NativeModel == "shidten" ? "image" : "language";
            return;
        }
        if (Get<IModelListingProvider>() is FluenceProvider fluence)
        {
            CatalogModelType = await fluence.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is InferenceAPIsProvider inferenceApis)
        {
            CatalogModelType = await inferenceApis.ResolveMediaTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is AltareProvider altare)
        {
            CatalogModelType = await altare.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is AudomeProvider audome)
        {
            CatalogModelType = await audome.ResolveModelTypeAsync(NativeModel, Ct);
            if (!vercel && CatalogModelType is "music" or "sfx")
                throw new ContractException("Use API Chat for Audome music and sound effects.", 422);
            return;
        }
        if (Get<IModelListingProvider>() is CheaperInferenceProvider cheaperInference)
        {
            CatalogModelType = await cheaperInference.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is Streaik.Providers.Inferel.InferelProvider inferel)
        {
            CatalogModelType = await inferel.ResolveMediaTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == Streaik.Providers.GreenPT.GreenPTProvider.Id && Get<IChatAudioRoutingProvider>()?.IsTranscriptionModel(NativeModel) == true)
        {
            CatalogModelType = "transcription";
            return;
        }
        if (Get<IModelListingProvider>() is LLM4AgentsProvider llm4agents)
        {
            CatalogModelType = await llm4agents.ResolveTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is Token360Provider token360)
        {
            CatalogModelType = await token360.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is StellarBaseProvider stellar)
        {
            CatalogModelType = await stellar.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IChatAudioRoutingProvider>() is MenaVoiceProvider mena)
        {
            CatalogModelType = mena.IsSpeechModel(NativeModel) ? "speech" : mena.IsTranscriptionModel(NativeModel) ? "transcription" : null;
            return;
        }
        if (Get<IModelListingProvider>() is VivgridProvider vivgrid)
        {
            var model = await vivgrid.FindModelAsync(NativeModel, Ct) ?? new Streaik.OpenAI.Models.Model { Id = NativeModel };
            GatewayModelMetadata.Normalize(model, ProviderId);
            CatalogModelType = model.Type;
            return;
        }
        if (ProviderId == Streaik.Providers.VLMRun.VLMRunProvider.Id && Get<IModelListingProvider>() is Streaik.Providers.VLMRun.VLMRunProvider vlmrun)
        {
            CatalogModelType = await vlmrun.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == Streaik.Providers.JouleCloud.JouleCloudProvider.Id && NativeModel == "auto") return;
        if (ProviderId is RoutewayProvider.Id or RequestyProvider.Id or Streaik.Providers.JouleCloud.JouleCloudProvider.Id
            or Streaik.Providers.Radient.RadientProvider.Id && Get<IModelListingProvider>() is { } router)
        {
            // Catalog labels, rather than a model-name guess, select the media adapter.
            // A discovery outage must not block an explicitly qualified model.
            if (string.IsNullOrWhiteSpace(Context.RequestServices.GetService<IProviderCredentials>()?.GetApiKey(ProviderId))) return;
            try
            {
                await foreach (var model in router.ListModelsAsync(Ct))
                    if (model.Id == NativeModel)
                    {
                        if (ProviderId == Streaik.Providers.JouleCloud.JouleCloudProvider.Id) GatewayModelMetadata.Normalize(model, ProviderId);
                        CatalogModelType = model.Type;
                        return;
                    }
            }
            catch (Exception ex) when (!Ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException) { }
            if (ProviderId == RoutewayProvider.Id && RoutewayProvider.IsDefaultImageModel(NativeModel)) CatalogModelType = "image";
            if (router is Streaik.Providers.Radient.RadientProvider radient)
                CatalogModelType = NativeModel == "image" ? "image" : radient.IsTranscriptionModel(NativeModel) ? "transcription"
                    : radient.IsSpeechModel(NativeModel) ? "speech" : null;
            if (ProviderId == Streaik.Providers.JouleCloud.JouleCloudProvider.Id)
            {
                var fallback = new Streaik.OpenAI.Models.Model { Id = NativeModel };
                GatewayModelMetadata.Normalize(fallback, ProviderId);
                CatalogModelType = fallback.Type;
            }
            return;
        }
        if (Get<IModelListingProvider>() is Streaik.Providers.FOTOhub.FOTOhubProvider fotohub)
        {
            CatalogModelType = await fotohub.ResolveMediaTypeAsync(NativeModel, Ct);
            if (!vercel && CatalogModelType == "music") throw new ContractException("Use API Chat for FOTOhub music or sound effects.", 422);
            return;
        }
        if (Get<IModelListingProvider>() is Streaik.Providers.Aderra.AderraProvider aderra)
        {
            CatalogModelType = await aderra.ResolveMediaTypeAsync(NativeModel, Ct);
            if (!vercel && CatalogModelType == "music") throw new ContractException("Use API Chat for Aderra music tasks.", 422);
            return;
        }
        if (ProviderId == Streaik.Providers.NetMind.NetMindProvider.Id && Get<IModelListingProvider>() is Streaik.Providers.NetMind.NetMindProvider netMind)
        {
            CatalogModelType = await netMind.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == FlexAIProvider.Id && Get<IModelListingProvider>() is FlexAIProvider flex)
        {
            CatalogModelType = await flex.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is AlbastarProvider albastar)
        {
            CatalogModelType = albastar.MediaType(NativeModel);
            return;
        }
        if (ProviderId is ProtoProvider.Id or DeepScriptProvider.Id or VoicefinderProvider.Id or TarkaProvider.Id or AthanLabProvider.Id or AishaAIProvider.Id or ShihabProvider.Id or SmAIProvider.Id
            or FourHzProvider.Id or DuudlagaProvider.Id or VoiceLabProvider.Id or WaveTranscribeProvider.Id or TranscrevoProvider.Id or LearnyaProvider.Id or NeuroBlockProvider.Id
            or SonnaLabsProvider.Id or SuperAgentsLabsProvider.Id or VatisTechProvider.Id
            or SawtakArabiProvider.Id or MeetWaveProvider.Id or VUILabsProvider.Id or AquaVoiceProvider.Id
            or GrundenProvider.Id or HelmcodeProvider.Id or OpenAdapterProvider.Id or Streaik.Providers.Telnyx.TelnyxProvider.Id
            && Get<IChatAudioRoutingProvider>() is { } audio)
        {
            CatalogModelType = audio.IsSpeechModel(NativeModel) ? "speech" : audio.IsTranscriptionModel(NativeModel) ? "transcription" : null;
            return;
        }
        if (Get<IModelListingProvider>() is Streaik.Providers.VidmanAI.VidmanAIProvider vidman)
        {
            CatalogModelType = await vidman.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == QuiverAIProvider.Id && Get<IModelListingProvider>() is QuiverAIProvider quiver)
        {
            CatalogModelType = await quiver.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == Streaik.Providers.SurplusIntelligence.SurplusIntelligenceProvider.Id && Get<IModelListingProvider>() is Streaik.Providers.SurplusIntelligence.SurplusIntelligenceProvider surplus)
        {
            CatalogModelType = await surplus.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == Streaik.Providers.ZeroG.ZeroGProvider.Id && Get<IModelListingProvider>() is Streaik.Providers.ZeroG.ZeroGProvider zeroG)
        {
            CatalogModelType = await zeroG.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (vercel && ProviderId == "apiairforce" && Get<IModelListingProvider>() is ApiAirforceProvider airforce)
        {
            CatalogModelType = await airforce.ResolveVercelModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == "deepinfra" && Get<IModelListingProvider>() is DeepInfraProvider deepInfra)
        {
            CatalogModelType = await deepInfra.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (Get<IModelListingProvider>() is FastInfraProvider fastInfra)
        {
            CatalogModelType = await fastInfra.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == AIgatewayProvider.Id && Get<IModelListingProvider>() is AIgatewayProvider aiGateway)
        {
            CatalogModelType = await aiGateway.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == Streaik.Providers.GMICloud.GMICloudProvider.Id && Get<IModelListingProvider>() is Streaik.Providers.GMICloud.GMICloudProvider gmiCloud)
        {
            CatalogModelType = await gmiCloud.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == Streaik.Providers.HiNow.HiNowProvider.Id && Get<IModelListingProvider>() is Streaik.Providers.HiNow.HiNowProvider hiNow)
        {
            CatalogModelType = await hiNow.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == XVoiceProvider.Id && Get<IModelListingProvider>() is XVoiceProvider xvoice)
        {
            CatalogModelType = await xvoice.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == SamtalProvider.Id && Get<IModelListingProvider>() is SamtalProvider samtal)
        {
            CatalogModelType = await samtal.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == LumenfallProvider.Id && Get<IModelListingProvider>() is LumenfallProvider lumenfall)
        {
            CatalogModelType = await lumenfall.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId == Streaik.Providers.Runware.RunwareProvider.Id && Get<IModelListingProvider>() is Streaik.Providers.Runware.RunwareProvider runware)
        {
            CatalogModelType = await runware.ResolveModelTypeAsync(NativeModel, Ct);
            return;
        }
        if (ProviderId is Streaik.Providers.MumeAI.MumeAIProvider.Id or LibertAIProvider.Id or NexosAIProvider.Id or LogfareProvider.Id
            or TheRouterAIProvider.Id or VeniceProvider.Id or VultrProvider.Id or SudoRouterProvider.Id or Streaik.Providers.CanRouter.CanRouterProvider.Id
            or Db60Provider.Id or NoirdocProvider.Id or NurionProvider.Id
            && Get<IModelListingProvider>() is { } listing)
        {
            try
            {
                await foreach (var model in listing.ListModelsAsync(Ct).WithCancellation(Ct))
                {
                    if (model.Id != NativeModel) continue;
                    GatewayModelMetadata.Normalize(model, ProviderId);
                    if (ProviderId is Db60Provider.Id or NoirdocProvider.Id or NurionProvider.Id
                        && model.Type is "decision" or "embedding" or "reranking" or "audio")
                        throw new ContractException("Use the dedicated endpoint for this model.", 422);
                    CatalogModelType = model.Type;
                    return;
                }
            }
            catch (Exception ex) when (!Ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                // Discovery is best effort; a catalog failure must not block an explicitly selected model.
            }
            if (ProviderId is NexosAIProvider.Id or TheRouterAIProvider.Id or VeniceProvider.Id or VultrProvider.Id or Streaik.Providers.CanRouter.CanRouterProvider.Id
                or Db60Provider.Id or NoirdocProvider.Id or NurionProvider.Id) return;
            if (ProviderId == SudoRouterProvider.Id)
            {
                CatalogModelType = SudoRouterProvider.GuessType(NativeModel);
                return;
            }
            if (ProviderId == LogfareProvider.Id)
            {
                CatalogModelType = LogfareProvider.GuessType(NativeModel);
                return;
            }
            var fallback = new Streaik.OpenAI.Models.Model { Id = NativeModel };
            GatewayModelMetadata.Normalize(fallback, ProviderId);
            CatalogModelType = fallback.Type;
            return;
        }
        if (ProviderId == PoeProvider.Id && Get<IVideoProvider>() is PoeProvider poe
            && !string.IsNullOrWhiteSpace(Context.RequestServices.GetService<IProviderCredentials>()?.GetApiKey(ProviderId)))
        {
            try
            {
                await foreach (var model in poe.ListModelsAsync(Ct))
                {
                    if (model.Id != NativeModel) continue;
                    CatalogModelType = model.Type;
                    return;
                }
            }
            catch (Exception ex) when (!Ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                // Discovery is best effort; a catalog failure cannot block an explicitly selected bot.
            }
            CatalogModelType = PoeProvider.IsVideoModel(NativeModel) ? "video" : null;
            return;
        }
        if (ProviderId == Streaik.Providers.ModelMax.ModelMaxProvider.Id && Get<IModelListingProvider>() is { } modelMax)
        {
            try
            {
                await foreach (var model in modelMax.ListModelsAsync(Ct))
                {
                    if (model.Id != NativeModel) continue;
                    CatalogModelType = model.Type;
                    return;
                }
            }
            catch (Exception ex) when (!Ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                // Discovery is best effort for explicitly selected models.
            }
            CatalogModelType = Streaik.Providers.ModelMax.ModelMaxProvider.ModelType(NativeModel);
            return;
        }
        var evoLinkMedia = vercel && ProviderId == EvoLinkAIProvider.Id;
        var volinkMedia = vercel && ProviderId == VolinkProvider.Id;
        if (!evoLinkMedia && !volinkMedia && ProviderId is not ("deapi" or "hedra" or "bytez" or "aiml" or GlioProvider.Id or LiteRouterProvider.Id or GetimgProvider.Id or SynexaProvider.Id or ThalamProvider.Id
            or MintRouterProvider.Id or Streaik.Providers.Renderful.RenderfulProvider.Id or Streaik.Providers.Runtimo.RuntimoProvider.Id or RewindAIProvider.Id or InferexAIProvider.Id
            or Streaik.Providers.InferenceClub.InferenceClubProvider.Id)) return;
        if (string.IsNullOrWhiteSpace(Context.RequestServices.GetService<IProviderCredentials>()?.GetApiKey(ProviderId)))
            throw new ProviderCredentialException(ProviderId);
        await foreach (var model in Require<IModelListingProvider>().ListModelsAsync(Ct).WithCancellation(Ct))
        {
            if (!string.Equals(model.Id, NativeModel, StringComparison.Ordinal)) continue;
            if (volinkMedia || ProviderId is LiteRouterProvider.Id or MintRouterProvider.Id or RewindAIProvider.Id) GatewayModelMetadata.Normalize(model, ProviderId);
            CatalogModelType = volinkMedia && model.Type is not ("image" or "speech") ? null : model.Type;
            if (ProviderId == BytezProvider.Id && (CatalogModelType == "embedding" || !vercel && CatalogModelType == "music"))
                throw new ContractException("Use embeddings for Bytez vectors or API Chat for generated audio.", 422);
            return;
        }
        if (ProviderId == "deapi") throw new ContractException("Unknown DeAPI model.", 404);
        if (evoLinkMedia) CatalogModelType = EvoLinkAIProvider.ModelType(NativeModel);
    }

    internal bool OpenAIAudioChat => ProviderId == OpenAIProvider.Id && OpenAIProvider.IsAudioChatModel(NativeModel);

    // These providers use Chat Completions for translated turns, even when they have other native endpoints.
    public bool PreferChatBridge => linkeModel is { PreferChat: true } || OpenAIAudioChat || ProviderId == TarkaProvider.Id && TarkaProvider.IsDocument(NativeModel)
        || ProviderId is WaibeeProvider.Id or WayMoreProvider.Id or NurionProvider.Id or Db60Provider.Id
        || ProviderId == AxForgeProvider.Id && NativeModel is (AxForgeProvider.Ocr or AxForgeProvider.VisionOcr)
        || ProviderId is GrundenProvider.Id or FlexAIProvider.Id or VerdaProvider.Id or OpenAdapterProvider.Id or InferwayProvider.Id
        or KimrelProvider.Id or NavyAIProvider.Id or NanoGPTProvider.Id
        or Streaik.Providers.TensorX.TensorXProvider.Id
        or Streaik.Providers.Osiris.OsirisProvider.Id
        or Streaik.Providers.Telnyx.TelnyxProvider.Id
        or Streaik.Providers.Nodion.NodionProvider.Id
        or Streaik.Providers.Anymize.AnymizeProvider.Id or Streaik.Providers.Kataleptic.KatalepticProvider.Id
        or Streaik.Providers.KissAPI.KissAPIProvider.Id
        or Streaik.Providers.Thaura.ThauraProvider.Id
        or Streaik.Providers.Melious.MeliousProvider.Id
        or Streaik.Providers.LovelyRouter.LovelyRouterProvider.Id
        or HeliconeProvider.Id or RoutewayProvider.Id or RequestyProvider.Id or VivgridProvider.Id
        or TheOldAPIProvider.Id or SyntheticProvider.Id or TokenLabProvider.Id or UniAPIProvider.Id or NeuralRingProvider.Id or LogfareProvider.Id or SudoRouterProvider.Id
        || ProviderId == Streaik.Providers.Situra.SituraProvider.Id
        || ProviderId == AppNZProvider.Id
        || ProviderId == HicapProvider.Id
        || ProviderId == ModelsLabProvider.Id
        || ProviderId == Streaik.Providers.Fal.FalProvider.Id
        || ProviderId == Streaik.Providers.Lightcone.LightconeProvider.Id
        || ProviderId == Streaik.Providers.MeshAPI.MeshAPIProvider.Id
        || ProviderId == OVHcloudProvider.Id
        || ProviderId == CloudflareProvider.Id
        || ProviderId == IonosProvider.Id
        || CommandCodeRoutes is { Chat: true, Responses: false }
        || ProviderId == NeuralwattProvider.Id
        || ProviderId == RampRouterProvider.Id
        || ProviderId == ParasailProvider.Id
        || ProviderId == Streaik.Providers.WaveSpeed.WaveSpeedProvider.Id
        || ProviderId == Streaik.Providers.OnlyPixAI.OnlyPixAIProvider.Id
        || ProviderId == PuterProvider.Id
        || ProviderId == WAIProvider.Id
        || ProviderId == Streaik.Providers.SurplusIntelligence.SurplusIntelligenceProvider.Id
        || ProviderId == Streaik.Providers.TokenFlux.TokenFluxProvider.Id
        || ProviderId is "groq" or "nebius" or "mixedbread" or "tetrate" or "upstage" or "akashml" or "coralbricks" or "doubleword" or "clarifai" or "tensorblock" or "aichixia" or "edgespeak" or "cognitivessai" or "baseapi" or "agnesai" or "aether" or "anyrouter" or "ambient" or "mistral" or "wafer" or "darkbloom" or "aicredits" or "aionlabs" or "aibadgr" or "aisa" or "depaza" or "byteplus" or "apipass" or "edgee"
            or "chainhub" or "aki" or "ai302" or "antbase" or ARKLabsProvider.Id or "hostyourai" or "callmissed" or "lutheos" or "mangoboost" or "hush"
             or "heabsy" or "picklyone" or "miromind" or "impossibl" or Streaik.Providers.ModelMax.ModelMaxProvider.Id
            or Streaik.Providers.ILMU.ILMUProvider.Id or LongCatProvider.Id or EvoLinkAIProvider.Id or Streaik.Providers.MumeAI.MumeAIProvider.Id
        || ProviderId == MusherProvider.Id && !musherMessagesOnly
        || ProviderId == PlungeAIProvider.Id && !PlungeAIProvider.IsAgent(NativeModel)
        || ProviderId == SandBaseProvider.Id && !SandBaseProvider.IsAgent(NativeModel);
    public bool PreferResponsesForTranslatedChat => ProviderId is "bananapeel" or LumecoderProvider.Id or HatzAIProvider.Id or M8tesProvider.Id
        || ProviderId == PerplexityProvider.Id && PerplexityProvider.ResponsesOnly(NativeModel)
        || ProviderId == AudomeProvider.Id && NativeModel == AudomeProvider.Agent
        || ProviderId == PlungeAIProvider.Id && PlungeAIProvider.IsAgent(NativeModel)
        || ProviderId == SandBaseProvider.Id && SandBaseProvider.IsAgent(NativeModel);
    public T? Get<T>() where T : class
    {
        if (ProviderId == OyuProvider.Id && typeof(T) == typeof(IResponsesProvider) && !NativeModel.Equals("oyuLLM", StringComparison.OrdinalIgnoreCase)) return null;
        if (QevronMode is 12 or 16 && typeof(T) == typeof(IChatCompletionsProvider)
            || QevronMode is 11 or 12 && typeof(T) == typeof(IResponsesProvider)
            || QevronMode is 11 or 16 && typeof(T) == typeof(IMessagesProvider)) return null;
        if (linkeModel is { } linke && (typeof(T) == typeof(IResponsesProvider) && !linke.Responses
            || typeof(T) == typeof(IMessagesProvider) && !linke.Messages
            || typeof(T) == typeof(IChatCompletionsProvider) && !linke.Chat && !linke.Gemini)) return null;
        if (typeof(T) == typeof(IMessagesProvider) && ProviderId == WayMoreProvider.Id
            && NativeModel is WayMoreProvider.Research or WayMoreProvider.Ocr) return null;
        if (CommandCodeRoutes is { } command && (typeof(T) == typeof(IResponsesProvider) && !command.Responses
            || typeof(T) == typeof(IMessagesProvider) && !command.Messages
            || typeof(T) == typeof(IChatCompletionsProvider) && !command.Chat)) return null;
        if (RouterModel is { } offer && (typeof(T) == typeof(IResponsesProvider) && !offer.Responses
            || typeof(T) == typeof(IMessagesProvider) && !offer.Messages
            || typeof(T) == typeof(IChatCompletionsProvider) && !offer.Chat && !offer.LegacyOnly)) return null;
        if (EldrimModel is { } eldrim && (typeof(T) == typeof(IResponsesProvider) && !eldrim.Has("responses")
            || typeof(T) == typeof(IMessagesProvider) && !eldrim.Has("messages")
            || typeof(T) == typeof(IChatCompletionsProvider) && !eldrim.Has("chat/completions"))) return null;
        if (OpenCodeModel is { Model.Type: "language" } openCode
            && (typeof(T) == typeof(IResponsesProvider) && !openCode.Has("responses", "openai/v1")
                || typeof(T) == typeof(IMessagesProvider) && !openCode.Has("messages", "anthropic/v1")
                || typeof(T) == typeof(IChatCompletionsProvider) && !openCode.Has("chat-completions", "openai/v1")
                    && !openCode.Has("generate-content", "google/v1beta"))) return null;
        if (ProviderId == SandBaseProvider.Id && SandBaseProvider.IsAgent(NativeModel)
            && (typeof(T) == typeof(IChatCompletionsProvider) || typeof(T) == typeof(IMessagesProvider))) return null;
        if (ProviderId == PerplexityProvider.Id && PerplexityProvider.ResponsesOnly(NativeModel)
            && (typeof(T) == typeof(IChatCompletionsProvider) || typeof(T) == typeof(IMessagesProvider))) return null;
        if (ProviderId == Streaik.Providers.VidmanAI.VidmanAIProvider.Id)
        {
            var agent = Streaik.Providers.VidmanAI.VidmanAIProvider.IsAgent(NativeModel);
            if (typeof(T) == typeof(IResponsesProvider) && !agent || typeof(T) == typeof(IChatCompletionsProvider) && agent
                || typeof(T) == typeof(IMessagesProvider) && (agent || ChatAttachments.IsDocumentOnlyOcr(this))) return null;
        }
        if (ProviderId == AudomeProvider.Id && NativeModel == AudomeProvider.Agent && typeof(T) == typeof(IChatCompletionsProvider)) return null;
        if (ProviderId == Streaik.Providers.ParallelAI.ParallelProvider.Id
            && (Streaik.Providers.ParallelAI.ParallelProvider.UsesResponses(NativeModel)
                ? typeof(T) == typeof(IChatCompletionsProvider) : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == Streaik.Providers.LovelyRouter.LovelyRouterProvider.Id &&
            (typeof(T) == typeof(IMessagesProvider) && !Streaik.Providers.LovelyRouter.LovelyRouterProvider.UsesMessages(NativeModel)
             || typeof(T) == typeof(IResponsesProvider) && !Streaik.Providers.LovelyRouter.LovelyRouterProvider.UsesResponses(NativeModel))) return null;
        if (ProviderId == QuiverAIProvider.Id && typeof(T) == typeof(IResponsesProvider) && CatalogModelType != "language") return null;
        if (ProviderId == QuiverAIProvider.Id && typeof(T) == typeof(IImageProvider) && CatalogModelType == "other") return null;
        if (ProviderId == WAYSCloudProvider.Id && (WAYSCloudProvider.IsBot(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == PawaAIProvider.Id && (PawaAIProvider.UsesResponses(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == Streaik.Providers.VLMRun.VLMRunProvider.Id && (Streaik.Providers.VLMRun.VLMRunProvider.IsAgent(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == AgenticsRegistration.Id && (NativeModel == "agent"
            ? typeof(T) == typeof(IChatCompletionsProvider) : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == Streaik.Providers.FlyMyAI.FlyMyAIProvider.Id && (Streaik.Providers.FlyMyAI.FlyMyAIProvider.IsAgent(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == PlungeAIProvider.Id && (PlungeAIProvider.IsAgent(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) || typeof(T) == typeof(IMessagesProvider)
                || typeof(T) == typeof(IEmbeddingsProvider) || typeof(T) == typeof(IEmbeddingMetadataProvider)
            : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == WriterProvider.Id && (WriterProvider.UsesResponses(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == Streaik.Providers.HCompany.HCompanyProvider.Id && (Streaik.Providers.HCompany.HCompanyProvider.IsAgent(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == AinventedProvider.Id && (AinventedProvider.IsOperation(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == OctenProvider.Id && (OctenProvider.IsOperation(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) || typeof(T) == typeof(IMessagesProvider)
            : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == Streaik.Providers.AI21.AI21Provider.Id && (Streaik.Providers.AI21.AI21Provider.IsMaestro(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) : typeof(T) == typeof(IResponsesProvider))) return null;
        if (ProviderId == CondenseChatProvider.Id && (CondenseChatProvider.IsAnthropicModel(NativeModel)
            ? typeof(T) == typeof(IChatCompletionsProvider) || typeof(T) == typeof(IResponsesProvider)
            : typeof(T) == typeof(IMessagesProvider))) return null;
        if (ProviderId == Streaik.Providers.Anymize.AnymizeProvider.Id && Streaik.Providers.Anymize.AnymizeProvider.IsAgent(NativeModel)
            && (typeof(T) == typeof(IResponsesProvider) || typeof(T) == typeof(IMessagesProvider))) return null;
        if ((ProviderId == TarkaProvider.Id && TarkaProvider.IsDocument(NativeModel)
            || ProviderId == AxForgeProvider.Id && NativeModel is (AxForgeProvider.Ocr or AxForgeProvider.VisionOcr))
            && (typeof(T) == typeof(IResponsesProvider) || typeof(T) == typeof(IMessagesProvider))) return null;
        return Context.RequestServices.GetKeyedService<T>(ProviderId);
    }
    public IChatCompletionsProvider? GetChatBridge() => Get<IChatBridgeProvider>()?.ChatBridge ?? Get<IChatCompletionsProvider>();
    public IMessagesProvider? GetNativeMessages(bool stream)
        => stream && ProviderId == DarkbloomProvider.Id ? null : Get<IMessagesProvider>();
    public IResponsesProvider? GetNativeResponses(bool stream)
        => OpenAIAudioChat || ProviderId == CloudflareProvider.Id && (stream || !CloudflareProvider.SupportsResponses(NativeModel))
            || ProviderId == IonosProvider.Id && (stream || !IonosProvider.SupportsNativeResponses(NativeModel)
                || CatalogModelType is not (null or "model" or "language"))
            ? null : Get<IResponsesProvider>();
    public T Require<T>() where T : class => Get<T>() ?? throw new ContractException("Provider does not support this protocol.");
    private GatewayPerformance Measure() => new(Context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System);
    internal GatewayVideoUploads.Receipt[] VideoUploads { get; private set; } = [];
    internal async Task StageVideoUploadsAsync(ResponseRequest request) => VideoUploads = await GatewayVideoUploads.StageAsync(this, request);

    internal void ObserveUsage(object? usage, GatewayPrice? cost = null, JsonSerializerOptions? options = null)
        => GatewayUsage.Observe(this, usage, cost, options);

    private bool ObserveDjeliaCharacters(JsonElement? metadata)
    {
        if (ProviderId != DjeliaProvider.Id || metadata is not { ValueKind: JsonValueKind.Object } native
            || MediaHttp.Property(native, "usage") is not { ValueKind: JsonValueKind.Object } usage
            || MediaHttp.String(usage, "unit_type") != "characters") return false;
        ObserveUsage(usage);
        return true;
    }

    internal static string? SafeProviderMessage(HttpContext context, string? message)
    {
        if (message is null) return null;
        var credentials = context.Request.Headers.Where(header => ProviderErrorText.IsCredentialHeader(header.Key)
            || ProviderCatalog.HeaderProvider(header.Key) is not null)
            .SelectMany(header => header.Value).OfType<string>().SelectMany(ProviderErrorText.CredentialValues);
        if (context.Items.TryGetValue(GatewayHeaderAuth.ActiveProvider, out var active) && active is string provider
            && context.RequestServices.GetService<IProviderCredentials>()?.GetApiKey(provider) is { } key)
            credentials = credentials.Append(key);
        return ProviderErrorText.Sanitize(message, credentials);
    }

    internal static string? ResponseErrorMessage(ResponseError error) => !string.IsNullOrWhiteSpace(error.Message) ? error.Message
        : error.AdditionalProperties?.TryGetValue("error", out var nested) == true ? ProviderErrorText.Message(nested) : null;

    private void SanitizeResponseError(ResponseResult response)
    {
        if (response.Error is not { } error) return;
        error.Message = SafeProviderMessage(Context, error.Message) ?? StreamErrorMessage;
        error.Code = SafeProviderMessage(Context, error.Code);
        error.Param = SafeProviderMessage(Context, error.Param);
        error.Type = SafeProviderMessage(Context, error.Type);
    }

    internal string ResponseModel(string? upstreamModel)
        => ProviderId is WaibeeProvider.Id or LowRouterProvider.Id or NRouterProvider.Id && !string.IsNullOrWhiteSpace(upstreamModel) && upstreamModel != Model
            ? $"{ProviderId}/{upstreamModel}"
            : ProviderId == PerplexityProvider.Id && !PerplexityProvider.IsOperation(NativeModel) && upstreamModel?.Contains('/') == true
            ? $"{ProviderId}/{(PerplexityProvider.IsAgent(NativeModel) ? PerplexityProvider.Agent : PerplexityProvider.Orchestrator)}{upstreamModel}"
            : (ProviderId is AltareProvider.Id or LahjaProvider.Id || ProviderId == StellarBaseProvider.Id && StellarBaseProvider.IsPolicy(NativeModel)) && !string.IsNullOrWhiteSpace(upstreamModel)
            ? upstreamModel.StartsWith(ProviderId + "/", StringComparison.Ordinal) ? upstreamModel : $"{ProviderId}/{upstreamModel}"
            : Model;

    public async Task WriteAsync(ChatCompletion result)
    {
        var cost = ProviderId == "evalmatch" ? GatewayPricing.EvalMatchCost(result.AdditionalProperties)
            : GatewayPricing.Cost(result.MetadataExtensions) ?? await GatewayPricing.EstimateAsync(this, result.Model, result.Usage, result.ServiceTier);
        if (result.Metadata?.ContainsKey("gateway") != true)
            result.MetadataExtensions = GatewayPricing.Attach(result.MetadataExtensions, cost);
        result.Model = ResponseModel(result.Model);
        await Context.Response.WriteAsJsonAsync(result, Ct);
        if (ProviderId == ZetaProvider.Id) ObserveUsage(ZetaProvider.UsageForTelemetry(result.Usage, result.MetadataExtensions));
        else if (ProviderId == OlguProvider.Id) ObserveUsage(OlguProvider.UsageForTelemetry(result.Usage, result.AdditionalProperties?.GetValueOrDefault(ProviderId) ?? default));
        else if (!ObserveDjeliaCharacters(result.MetadataExtensions?.GetValueOrDefault(DjeliaProvider.Id)))
            ObserveUsage(result.Usage, GatewayPricing.Cost(result.MetadataExtensions) ?? cost);
    }

    public async Task WriteAsync(ResponseResult result, GatewayContainerArtifacts.Turn? artifacts = null)
    {
        SanitizeResponseError(result);
        var cost = GatewayPricing.Cost(result) ?? await GatewayPricing.EstimateAsync(this, result.Model, result.Usage, result.ServiceTier);
        GatewayPricing.Attach(result, cost);
        GatewayContainerArtifacts.AddResponseReferences(this, result);
        if (VideoUploads.Length > 0) result.Output = [.. result.Output, .. VideoUploads.Select(receipt => receipt.ToResponse())];
        if (artifacts is not null && result.Status is "completed" or "incomplete")
        {
            var output = result.Output.ToList();
            await foreach (var artifact in artifacts.DownloadAsync(result)) output.Add(artifact.ToResponse());
            result.Output = output;
        }
        result.Model = ResponseModel(result.Model);
        await Context.Response.WriteAsJsonAsync(result, ResponseJson.Default, Ct);
        ObserveResponseUsage(result, GatewayPricing.Cost(result) ?? cost);
    }

    public async Task WriteAsync(MessagesResponse result)
    {
        var cost = GatewayPricing.Cost(result.Metadata) ?? await GatewayPricing.EstimateAsync(this, result.Model, result.Usage);
        result.Metadata = GatewayPricing.Attach(result.Metadata, cost);
        result.Model = ResponseModel(result.Model);
        await Context.Response.WriteAsJsonAsync(result, MessagesJson.Default, Ct);
        if (ProviderId == ZetaProvider.Id) ObserveUsage(ZetaProvider.UsageForTelemetry(result.Usage, result.Metadata));
        else if (ProviderId == OlguProvider.Id) ObserveOlguBridge(result.Usage, result.Metadata?.GetValueOrDefault(ProviderId));
        else if (!ObserveDjeliaCharacters(result.Metadata?.GetValueOrDefault(DjeliaProvider.Id)))
            ObserveUsage(result.Usage, GatewayPricing.Cost(result.Metadata) ?? cost, MessagesJson.Default);
    }

    public async Task WriteChatStreamAsync(IAsyncEnumerable<ChatCompletionUpdate> source, bool? includeUsage = null)
    {
        BeginStream();
        await WriteMcpContextAsync();
        var performance = Measure();
        string? upstreamModel = null, upstreamTier = null;
        ChatCompletionUsage? authoritativeUsage = null;
        GatewayPrice? reportedCost = null;
        JsonElement? djeliaMetadata = null;
        await foreach (var part in source.WithCancellation(Ct))
        {
            if (ProviderId == WayMoreProvider.Id && part.Id is null && part.Choices?.Any() != true && part.Usage is null
                && part.AdditionalProperties is { Count: 1 } fields && fields.TryGetValue("reasoning_effort", out var effort))
            {
                await WriteFrameAsync(Context.Response, JsonSerializer.Serialize(effort), "reasoning_effort", Ct);
                continue;
            }
            var metadata = GatewayPricing.ChatMetadata(part.AdditionalProperties);
            var cost = GatewayPricing.Cost(metadata);
            if (ProviderId == DjeliaProvider.Id && metadata?.TryGetValue(DjeliaProvider.Id, out var djelia) == true) djeliaMetadata = djelia;
            if (ProviderId == "evalmatch" && GatewayPricing.EvalMatchCost(part.AdditionalProperties) is { } reported)
            {
                cost = reported;
                part.AdditionalProperties = GatewayPricing.AttachChat(part.AdditionalProperties, cost);
            }
            if (ProviderId == CheaperInferenceProvider.Id
                && part.AdditionalProperties?.GetValueOrDefault("type") is { ValueKind: JsonValueKind.String } discriminator
                && discriminator.GetString() is "response.cheaper_inference.request" or "response.cheaper_inference.receipt")
            {
                await WriteFrameAsync(Context.Response, JsonSerializer.Serialize(part.AdditionalProperties, JsonSerializerOptions.Web), null, Ct);
                continue;
            }
            if (part.AdditionalProperties?.TryGetValue("error", out var error) == true)
            {
                if (ProviderId is Streaik.Providers.Aditya.AdityaProvider.Id or OpenInferProvider.Id or SiemaAIProvider.Id or MorseProvider.Id)
                {
                    var message = SafeProviderMessage(Context, ProviderErrorText.Message(error)) ?? StreamErrorMessage;
                    var type = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("type", out var nativeType)
                        && nativeType.ValueKind == JsonValueKind.String ? SafeProviderMessage(Context, nativeType.GetString()) : null;
                    // Only Aditya follows the error with [DONE].
                    if (ProviderId != Streaik.Providers.Aditya.AdityaProvider.Id)
                    {
                        var code = SafeProviderMessage(Context, MediaHttp.String(error, "code"));
                        await WriteFrameAsync(Context.Response, JsonSerializer.Serialize(new { error = new { message, type, code } }, JsonSerializerOptions.Web), null, Ct);
                        return;
                    }
                    await WriteFrameAsync(Context.Response, JsonSerializer.Serialize(new { error = new { message, type } }, JsonSerializerOptions.Web), null, Ct);
                    break;
                }
                if (ProviderId == CheaperInferenceProvider.Id && cost is not null) ObserveUsage(authoritativeUsage ?? part.Usage, cost);
                throw new UpstreamStreamException(ProviderErrorText.Message(error));
            }
            upstreamModel = part.Model ?? upstreamModel;
            upstreamTier = part.ServiceTier ?? upstreamTier;
            if (part.Usage is not null && cost is null && ProviderId != "evalmatch")
            {
                part.AdditionalProperties = GatewayPricing.AttachChat(part.AdditionalProperties,
                    await GatewayPricing.EstimateAsync(this, upstreamModel, part.Usage, upstreamTier));
                cost = GatewayPricing.Cost(GatewayPricing.ChatMetadata(part.AdditionalProperties));
            }
            reportedCost = cost ?? reportedCost;
            if (ProviderId == CheaperInferenceProvider.Id && part.Id is null && part.Model is null && part.Choices?.Any() != true && cost is not null)
            {
                ObserveUsage(authoritativeUsage ?? part.Usage, cost);
                continue;
            }
            performance.Observe(part);
            if (includeUsage != false || part.Usage is null || part.Choices?.Any() == true) await WritePartAsync(part);
            if (part.Usage is { } usage && (ProviderId != "auriko" || !GatewayPricing.IsAurikoRoutingSummary(part, authoritativeUsage)))
            {
                authoritativeUsage = usage;
                if (ProviderId == ZetaProvider.Id) ObserveUsage(ZetaProvider.UsageForTelemetry(usage, GatewayPricing.ChatMetadata(part.AdditionalProperties)));
                else if (ProviderId == OlguProvider.Id) ObserveUsage(OlguProvider.UsageForTelemetry(usage, part.AdditionalProperties?.GetValueOrDefault(ProviderId) ?? default));
                else ObserveUsage(usage, includeUsage.HasValue ? reportedCost : cost);
            }
        }
        if ((includeUsage.HasValue || ProviderId is AIANDProvider.Id or "evalmatch" or Streaik.Providers.Tako.TakoProvider.Id or ViaProvider.Id or MorseProvider.Id)
            && authoritativeUsage is null && reportedCost is not null) ObserveUsage(null, reportedCost);
        if (djeliaMetadata is not null) ObserveDjeliaCharacters(djeliaMetadata);
        await WriteFrameAsync(Context.Response, "[DONE]", null, Ct);

        Task WritePartAsync(ChatCompletionUpdate part)
        {
            part.Model = ResponseModel(upstreamModel);
            return WriteFrameAsync(Context.Response, JsonSerializer.Serialize(part, JsonSerializerOptions.Web), null, Ct);
        }
    }

    public async Task WriteResponsesStreamAsync(IAsyncEnumerable<ResponseStreamPart> source, GatewayContainerArtifacts.Turn? artifacts = null)
    {
        if (!Context.Response.HasStarted) BeginStream();
        await WriteMcpContextAsync();
        var performance = Measure();
        await foreach (var part in source.WithCancellation(Ct))
        {
            if (part is ResponseError error)
            {
                await WriteResponseEventAsync(new ResponseError { SequenceNumber = error.SequenceNumber,
                    Message = SafeProviderMessage(Context, ResponseErrorMessage(error)) ?? StreamErrorMessage,
                    Code = SafeProviderMessage(Context, error.Code), Param = SafeProviderMessage(Context, error.Param), ResponseId = error.ResponseId });
                return;
            }
            artifacts?.Observe(part);
            var outbound = part;
            var response = part switch
            {
                ResponseCreated evt => evt.Response, ResponseInProgress evt => evt.Response, ResponseCompleted evt => evt.Response,
                ResponseFailed evt => evt.Response, ResponseIncompleteEvent evt => evt.Response, ResponseQueuedEvent evt => evt.Response, _ => null
            };
            if (response is not null)
            {
                if (part is ResponseFailed) SanitizeResponseError(response);
                if (part is ResponseCompleted or ResponseIncompleteEvent)
                {
                    if (GatewayPricing.Cost(response) is null)
                        GatewayPricing.Attach(response, await GatewayPricing.EstimateAsync(this, response.Model, response.Usage, response.ServiceTier));
                    GatewayContainerArtifacts.AddResponseReferences(this, response);
                    if (artifacts is not null)
                    {
                        var sequence = part is ResponseCompleted completed ? completed.SequenceNumber : ((ResponseIncompleteEvent)part).SequenceNumber;
                        var next = await WriteArtifactEventsAsync(artifacts, response, sequence);
                        if (next != sequence)
                            outbound = part is ResponseCompleted
                                ? new ResponseCompleted { Response = response, SequenceNumber = next, AdditionalProperties = part.AdditionalProperties }
                                : new ResponseIncompleteEvent { Response = response, SequenceNumber = next, AdditionalProperties = part.AdditionalProperties };
                    }
                }
                if (VideoUploads.Length > 0 && outbound is ResponseCompleted or ResponseIncompleteEvent or ResponseFailed)
                {
                    var sequence = outbound switch
                    {
                        ResponseCompleted completed => completed.SequenceNumber,
                        ResponseIncompleteEvent incomplete => incomplete.SequenceNumber,
                        ResponseFailed failed => failed.SequenceNumber,
                        _ => throw new InvalidOperationException()
                    };
                    var output = response.Output.ToList();
                    foreach (var receipt in VideoUploads)
                    {
                        var item = receipt.ToResponse();
                        sequence = await WriteMcpItemAsync(output.Count, sequence, item, receipt.ToResponse(completed: false));
                        output.Add(item);
                    }
                    response.Output = output;
                    outbound = outbound switch
                    {
                        ResponseCompleted completed => new ResponseCompleted { Response = response, SequenceNumber = sequence, AdditionalProperties = completed.AdditionalProperties },
                        ResponseIncompleteEvent incomplete => new ResponseIncompleteEvent { Response = response, SequenceNumber = sequence, AdditionalProperties = incomplete.AdditionalProperties },
                        ResponseFailed failed => new ResponseFailed { Response = response, SequenceNumber = sequence, AdditionalProperties = failed.AdditionalProperties },
                        _ => outbound
                    };
                }
                response.Model = ResponseModel(response.Model);
            }
            performance.Observe(part, response);
            await WriteResponseEventAsync(outbound);
            if (response is not null && part is ResponseCompleted or ResponseIncompleteEvent or ResponseFailed)
                ObserveResponseUsage(response, GatewayPricing.Cost(response) ?? GatewayPricing.Reported(ProviderId, response.Usage));
            if (part is ResponseFailed) return;
        }
    }

    private async Task<int> WriteArtifactEventsAsync(GatewayContainerArtifacts.Turn artifacts, ResponseResult response, int sequence)
    {
        var output = response.Output.ToList();
        var initialCount = output.Count;
        await foreach (var artifact in artifacts.DownloadAsync(response))
        {
            var item = artifact.ToResponse();
            sequence = await WriteMcpItemAsync(output.Count, sequence, item, artifact.ToResponse(completed: false));
            output.Add(item);
        }
        if (output.Count != initialCount) response.Output = output;
        return sequence;
    }

    private async Task<int> WriteMcpItemAsync(int index, int sequence, ResponseOutputMcpCall item, ResponseOutputMcpCall started)
    {
        await WriteResponseEventAsync(new ResponseOutputItemAdded
            { SequenceNumber = sequence++, OutputIndex = index, Item = started.ToStreamItem() });
        await WriteResponseEventAsync(new ResponseMcpCallArgumentsDone
            { SequenceNumber = sequence++, OutputIndex = index, ItemId = item.Id, Arguments = item.Arguments });
        await WriteResponseEventAsync(new ResponseOutputItemDone
            { SequenceNumber = sequence++, OutputIndex = index, Item = item.ToStreamItem() });
        return sequence;
    }

    private Task WriteResponseEventAsync(ResponseStreamPart part) =>
        WriteFrameAsync(Context.Response, JsonSerializer.Serialize(part, ResponseJson.Default), part.Type, Ct);

    private void ObserveOlguBridge(object? usage, JsonElement? scoped)
    {
        var nativeUsage = MediaHttp.Property(scoped ?? default, "usage");
        var raw = MediaHttp.Property(scoped ?? default, "raw");
        ObserveUsage(OlguProvider.UsageForTelemetry(nativeUsage.ValueKind == JsonValueKind.Object ? nativeUsage : usage,
            MediaHttp.Property(raw, OlguProvider.Id)));
    }

    internal void ObserveResponseUsage(ResponseResult response, GatewayPrice? cost)
    {
        var usage = EndpointResponseUsage(response);
        if (ProviderId == ZetaProvider.Id)
            ObserveUsage(ZetaProvider.UsageForTelemetry(usage, response.Metadata?.GetValueOrDefault(ZetaProvider.Id) is JsonElement zeta ? zeta : default));
        else if (ProviderId == OlguProvider.Id)
            ObserveOlguBridge(usage, response.Metadata?.GetValueOrDefault(ProviderId) is JsonElement olgu ? olgu : null);
        else if (!ObserveDjeliaCharacters(response.Metadata?.GetValueOrDefault(DjeliaProvider.Id) is JsonElement djelia ? djelia : null))
            ObserveUsage(usage, cost, ResponseJson.Default);
    }

    private static ResponseUsage? EndpointResponseUsage(ResponseResult response) => response.Usage switch
    {
        ResponseUsage typed => typed,
        JsonElement { ValueKind: JsonValueKind.Object } json => json.Deserialize<ResponseUsage>(ResponseJson.Default),
        _ => null
    };

    public async Task WriteMessagesStreamAsync(IAsyncEnumerable<MessageStreamPart> source)
    {
        if (!Context.Response.HasStarted) BeginStream();
        await WriteMcpContextAsync();
        var performance = Measure();
        var usage = new MessagesUsage();
        string? upstreamModel = null;
        GatewayPrice? reportedCost = null;
        await foreach (var part in source.WithCancellation(Ct))
        {
            if (part.Type == "error")
            {
                var error = new MessageStreamPart { Type = "error", Error = new MessageStreamError
                {
                    Type = SafeProviderMessage(Context, part.Error?.Type) ?? "api_error",
                    Message = SafeProviderMessage(Context, part.Error?.Message) ?? StreamErrorMessage
                } };
                await WriteFrameAsync(Context.Response, JsonSerializer.Serialize(error, MessagesJson.Default), error.Type, Ct);
                return;
            }
            if (part.Message is { } message)
            {
                upstreamModel = message.Model;
                MessagesHistory.MergeUsage(usage, message.Usage);
                reportedCost = GatewayPricing.Cost(message.Metadata) ?? GatewayPricing.Reported(ProviderId, message.Usage) ?? reportedCost;
                message.Model = ResponseModel(message.Model);
            }
            MessagesHistory.MergeUsage(usage, part.Usage);
            reportedCost = GatewayPricing.Cost(part.Metadata) ?? GatewayPricing.Reported(ProviderId, part.Usage) ?? reportedCost;
            if (part.Type == "message_stop")
                part.Metadata = GatewayPricing.Attach(part.Metadata, reportedCost ?? await GatewayPricing.EstimateAsync(this, upstreamModel, usage));
            performance.Observe(part);
            // Native Messages clients require these counters. Bridged streams can
            // start before the upstream reports usage, or end without a usage tail.
            // Fill the wire defaults only after measuring real usage for pricing.
            if (part is { Type: "message_start", Message: { } start })
            {
                start.Usage ??= new();
                start.Usage.InputTokens ??= 0;
                start.Usage.OutputTokens ??= 0;
            }
            else if (part.Type == "message_delta")
            {
                part.Usage ??= new();
                part.Usage.OutputTokens ??= 0;
            }
            await WriteFrameAsync(Context.Response, JsonSerializer.Serialize(part, MessagesJson.Default), part.Type, Ct);
            if (part.Type == "message_stop")
            {
                if (ProviderId == ZetaProvider.Id) ObserveUsage(ZetaProvider.UsageForTelemetry(usage, part.Metadata));
                else if (ProviderId == OlguProvider.Id) ObserveOlguBridge(usage, part.Metadata?.GetValueOrDefault(ProviderId));
                else if (!ObserveDjeliaCharacters(part.Metadata?.GetValueOrDefault(DjeliaProvider.Id)))
                    ObserveUsage(usage, GatewayPricing.Cost(part.Metadata) ?? reportedCost, MessagesJson.Default);
            }
        }
    }

    internal Task WriteHostedActivityAsync(Streaik.Tools.HostedToolActivity activity)
    {
        if (!Context.Response.HasStarted) BeginStream();
        const string type = Streaik.Tools.HostedToolActivity.ResponsesEvent;
        return WriteFrameAsync(Context.Response, JsonSerializer.Serialize(new { type, activity }, JsonSerializerOptions.Web), type, Ct);
    }

    private IReadOnlyList<Streaik.Tools.McpContextBlock>? _mcpContext;
    internal void CaptureMcpContext(IReadOnlyList<Streaik.Tools.McpContextBlock> blocks)
    {
        if (blocks.Count != 0 && Context.Request.Headers[Streaik.Tools.McpContextBlock.RequestHeader] == "1") _mcpContext = blocks;
    }

    private Task WriteMcpContextAsync()
    {
        if (_mcpContext is not { } blocks) return Task.CompletedTask;
        _mcpContext = null;
        const string type = Streaik.Tools.McpContextBlock.StreamType;
        return WriteFrameAsync(Context.Response, JsonSerializer.Serialize(new { type, blocks }, Streaik.Tools.McpContextBlock.Json), type, Ct);
    }

    public Task WriteVercelStreamAsync(IAsyncEnumerable<UIMessagePart> source) => WriteVercelStreamAsync(_ => Task.FromResult(source));

    internal async Task WriteVercelStreamAsync(Func<Func<UIMessagePart, Task>, Task<IAsyncEnumerable<UIMessagePart>>> prepare)
    {
        BeginStream();
        Context.Response.Headers["x-vercel-ai-ui-message-stream"] = "v1";
        var performance = Measure();
        async Task Write(UIMessagePart part)
        {
            var outbound = performance.Observe(part);
            await WriteFrameAsync(Context.Response, JsonSerializer.Serialize(outbound, JsonSerializerOptions.Web), null, Ct);
            if (outbound is FinishUIPart { MessageMetadata: { } metadata })
            {
                if (ProviderId == ZetaProvider.Id) ObserveUsage(ZetaProvider.UsageForTelemetry(metadata.Usage, metadata.ProviderMetadata));
                else if (ProviderId == OlguProvider.Id) ObserveOlguBridge(metadata.Usage, metadata.ProviderMetadata?.GetValueOrDefault(ProviderId));
                else if (ProviderId == "fotohub" && Streaik.Providers.FOTOhub.FOTOhubProvider.MediaUsage(metadata.ProviderMetadata) is { } media)
                    ObserveUsage(media, GatewayPricing.Cost(metadata.ProviderMetadata));
                else if (!ObserveDjeliaCharacters(metadata.ProviderMetadata?.GetValueOrDefault(DjeliaProvider.Id)))
                    ObserveUsage(metadata.Usage, GatewayPricing.Cost(metadata.ProviderMetadata));
            }
        }
        var source = await prepare(Write);
        if (_mcpContext is { } blocks)
        {
            _mcpContext = null;
            await Write(new DataUIPart { Type = Streaik.Tools.McpContextBlock.UiPartType, Transient = true,
                Data = JsonSerializer.SerializeToElement(new { location = "gateway", blocks }, Streaik.Tools.McpContextBlock.Json) });
        }
        await foreach (var part in source.WithCancellation(Ct)) await Write(part);
        await WriteFrameAsync(Context.Response, "[DONE]", null, Ct);
    }

    private void BeginStream()
    {
        Context.Response.ContentType = "text/event-stream";
        Context.Response.Headers.CacheControl = "no-cache";
    }

    public static Task ErrorAsync(HttpContext context, Protocol protocol, int status, string message,
        UpstreamRetryHint? retry = null, string? checkpoint = null, string? nativeCode = null)
    {
        context.Response.StatusCode = status;
        context.Response.Headers.Remove("x-vercel-ai-ui-message-stream");
        context.Response.Headers.Remove("Cache-Control");
        if (retry is not null) GatewayRetryHeaders.Write(context.Response, retry, checkpoint);
        var type = status >= 500 ? "api_error" : "invalid_request_error";
        var code = retry?.Code ?? nativeCode;
        object error = code is null ? new { type, message } : new { type, message, code };
        return protocol == Protocol.Messages
            ? context.Response.WriteAsJsonAsync(new { type = "error", error }, context.RequestAborted)
            : context.Response.WriteAsJsonAsync(new { error }, context.RequestAborted);
    }

    public static async Task StreamErrorAsync(HttpContext context, Protocol protocol, string? diagnostic)
    {
        var message = diagnostic ?? StreamErrorMessage;
        var ct = context.RequestAborted;
        var error = new { type = "api_error", message };
        var payload = protocol switch
        {
            Protocol.Messages => JsonSerializer.Serialize(new { type = "error", error }),
            Protocol.Responses => JsonSerializer.Serialize(new { type = "error", code = "upstream_error", message }),
            Protocol.Vercel => JsonSerializer.Serialize(new ErrorUIPart { ErrorText = message }, JsonSerializerOptions.Web),
            _ => JsonSerializer.Serialize(new { error })
        };
        await WriteFrameAsync(context.Response, payload, protocol is Protocol.Messages or Protocol.Responses ? "error" : null, ct);
        if (protocol is Protocol.Chat or Protocol.Vercel) await WriteFrameAsync(context.Response, "[DONE]", null, ct);
    }

    internal static async Task WriteFrameAsync(HttpResponse response, string data, string? name, CancellationToken ct)
    {
        // Only controlled or JSON-decoded event names get here. Do not allow SSE field injection.
        if (name is not null && name.IndexOfAny(['\r', '\n']) >= 0) throw new IOException("Invalid upstream SSE event name.");
        await response.WriteAsync(name is null ? $"data: {data}\n\n" : $"event: {name}\ndata: {data}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}
