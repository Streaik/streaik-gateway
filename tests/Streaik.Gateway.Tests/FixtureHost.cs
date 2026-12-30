using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Streaik.Providers;
using Streaik.Providers.AIRouter;
using Streaik.Providers.DocsRouter;
using Streaik.Providers.ModelScope;
using Streaik.Providers.AIHubMix;
using Streaik.Providers.BotVerse;
using Streaik.Providers.ByteIT;
using Streaik.Providers.EvoLinkAI;
using Streaik.Providers.Blackbox;
using Streaik.Providers.ElectronHub;
using Streaik.Providers.HostYourAI;
using Streaik.Providers.Auriko;
using Streaik.Providers.BeastLabAI;
using Streaik.Providers.EdenAI;
using Streaik.Providers.Assisters;
using Streaik.Providers.AbacusAI;
using Streaik.Providers.ChainGPT;
using Streaik.Providers.Abliteration;
using Streaik.Providers.AIMagicx;
using Streaik.Providers.Speechmatics;
using Streaik.Providers.Anthropic;
using Streaik.Providers.APIpie;
using Streaik.Providers.AtlasCloud;
using Streaik.Providers.BlackForestLabs;
using Streaik.Providers.CanRouter;
using Streaik.Providers.CanopyWave;
using Streaik.Providers.Claudible;
using Streaik.Providers.CARouter;
using Streaik.Providers.Databricks;
using Streaik.Providers.DeepInfra;
using Streaik.Providers.Daglo;
using Streaik.Providers.Deepdub;
using Streaik.Providers.Deepgram;
using Streaik.Providers.Mistral;
using Streaik.Providers.Fireworks;
using Streaik.Providers.Gladia;
using Streaik.Providers.ImageRouter;
using Streaik.Providers.Jina;
using Streaik.Providers.LTX;
using Streaik.Providers.Mammouth;
using Streaik.Providers.OpenAI;
using Streaik.Providers.OpenRouter;
using Streaik.Providers.Respeecher;
using Streaik.Providers.VoyageAI;
using Streaik.Providers.Sluis;
using Streaik.Providers.ZeroEntropy;
using Streaik.Providers.Zyphra;

namespace Streaik.Gateway.Tests;

internal sealed class FixtureHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FixtureHost(WebApplication app, ConcurrentQueue<UpstreamRequest> requests, bool fixtureProviderSettings)
    {
        _app = app;
        Client = new HttpClient(fixtureProviderSettings ? new ProviderSettingsFixture(app.Configuration) : new HttpClientHandler())
            { BaseAddress = new Uri(app.Urls.Single()) };
        Requests = requests;
    }

    public HttpClient Client { get; }
    public ConcurrentQueue<UpstreamRequest> Requests { get; }

    public static async Task<FixtureHost> StartAsync(Func<UpstreamRequest, HttpResponseMessage>? upstream = null,
        Action<IServiceCollection>? configure = null, bool media = false,
        Action<WebApplicationBuilder>? configureHost = null, string? authorization = null, bool compatibleChat = false, bool liveProviders = false,
        Action<WebApplication>? configureApp = null, bool decisions = false, bool gladia = false, bool portedProviders = false,
        bool sluisZyphraZeroEntropy = false, bool moonshotJinaBlackForestLabs = false, bool chutesPineconeRecraft = false,
        bool arliAICartesiaCeleris = false, bool basetenCohereBria = false, bool cencoriDecartElevenLabs = false,
        bool sonnaVatisSuperAgents = false,
        bool fluenceMeetWaveSawtak = false,
        bool tsubasaLunaRouteRucherio = false,
        bool nebiusNomicIdeogram = false, bool huggingFaceMixedbreadSegmind = false, bool tetrateUpstageTypecast = false,
        bool akashArceeAsync = false, bool nscaleDigitalOceanSpeechify = false, bool cloudRiftCoralBricksAudixa = false,
        bool crusoeAtlasCloudDeepdub = false, bool doublewordBananaPeelCreora = false, bool akumiClarifaiBespokeLabs = false,
        bool arkRouteBergetAstica = false, bool bastionTensorUnreal = false, bool aichixiaEdgeSpeakIsaacus = false,
        bool abliterationAIMagicxSpeechmatics = false, bool dandoloBinericAstria = false, bool asiOneRimeStabilityAI = false,
        bool andyApiArWriterCortecs = false, bool flexGrundenHelmcode = false,
        bool avianFishAudioLumaAI = false, bool augureCognitivessAIHorde = false, bool tikHubAIWellSaidYollomi = false,
        bool commonstackLeonardoNeuphonic = false, bool baseApiByteSpaceCambai = false, bool aiBramhaReveAddisAI = false,
        bool antimatterMurfAIPicsart = false, bool inceptionRavenResemble = false, bool aivaraApekeyDeapi = false,
        bool athenaConnect0Crazyrouter = false,
        bool clineEphoAgen = false,
        bool askArcAgnesSoniox = false, bool anyRouterAetherRunway = false, bool ambientAllTokenCirrascale = false, bool mistral = false,
        bool waferSpeechactorsVanceAI = false, bool askCodiReplicateYourVoic = false, bool cailosNvidiaJSON2Video = false, bool vakyamHasab = false,
        bool tarkaAthanLabAishaAI = false,
        bool dataVaultShihabSm = false,
        bool braveHumeAicc = false, bool chatQTGuardGradium = false, bool darkbloomAICreditsDataForSEO = false,
        bool deepbricksRegoloHedra = false, bool mammouthRespeecherLtx = false, bool clodViduVoiceAI = false,
        bool aionLabsHyperbolicAIBadgr = false, bool apiPieCanRouterClaudible = false, bool embyAIAIsaDepaza = false, bool apiYiChainGptAbacusAI = false,
        bool apiPodBytePlusSmallestAI = false, bool docketRouterQuiverVerbatik = false, bool apiPassEntrimAlphaNeural = false,
        bool stellarBaseMenaVoice = false,
        bool edgeeEagmBytez = false, bool brainiallIonosNarakeet = false, bool aiApiWorldCaseDevCometApi = false,
        bool concentrateClauddyAzerion = false, bool dedalusAssistersAIHubMix = false, bool caRouterDatabricksDeepInfra = false,
        bool emberCloudEuGPTAIgateway = false, bool verdaVocalStackZebracat = false, bool chainHubAkiAI302 = false,
        bool circuitNotionTwelveLabsAiml = false, bool cheapGrokEcoiaCheaperInference = false, bool aurikoBeastLabEden = false,
        bool baiduNagaAISambaNova = false, bool allternitAmntApertis = false, bool antbaseARKLabsApiAirforce = false, bool tierUpToAPIsVolink = false,
        bool creeksideComputeEuqaiLOVO = false, IEnumerable<string>? additionalHttpClients = null, bool blackboxElectronHubHostYourAI = false,
        bool botVerseByteITEvoLinkAI = false, bool airouterDocsRouterModelScope = false, bool evidenceMDEvrocEverypixelLabs = false,
        bool fixtureProviderSettings = true, bool headerAuth = true, bool whissle = false, bool telenow = false,
        bool vidModelOpenInferHetaf = false)
    {
        var requests = new ConcurrentQueue<UpstreamRequest>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddOpenAI().AddAnthropic();
        if (creeksideComputeEuqaiLOVO) builder.Services.AddCreeksideCompute().AddEuqai();
        if (blackboxElectronHubHostYourAI) builder.Services.AddBlackbox().AddElectronHub().AddHostYourAI();
        if (media) builder.Services.AddImageRouter().AddDeepgram();
        if (media || decisions) builder.Services.AddOpenRouter();
        if (decisions) builder.Services.AddFireworks();
        if (compatibleChat) builder.Services.AddDeepSeek().AddGroq().AddTogether().AddCerebras();
        if (antbaseARKLabsApiAirforce) builder.Services.AddAntbase().AddARKLabs().AddApiAirforce();
        if (tierUpToAPIsVolink) builder.Services.AddTierUp().AddToAPIs().AddVolink();
        if (liveProviders) builder.Services.AddGoogle().AddSpaceXSI().AddAssemblyAI();
        if (gladia) builder.Services.AddGladia();
        if (portedProviders) builder.Services.AddCanopyWave().AddDaglo().AddVoyageAI();
        if (sluisZyphraZeroEntropy) builder.Services.AddSluis().AddZyphra().AddZeroEntropy();
        if (moonshotJinaBlackForestLabs) builder.Services.AddMoonshot().AddJina().AddBlackForestLabs();
        if (chutesPineconeRecraft) builder.Services.AddChutes().AddPinecone().AddRecraft();
        if (arliAICartesiaCeleris) builder.Services.AddArliAI().AddCartesia().AddCeleris();
        if (basetenCohereBria) builder.Services.AddBaseten().AddCohere().AddBria();
        if (cencoriDecartElevenLabs) builder.Services.AddCencori().AddDecart().AddElevenLabs();
        if (sonnaVatisSuperAgents) builder.Services.AddSonnaLabs().AddVatisTech().AddSuperAgentsLabs();
        if (fluenceMeetWaveSawtak) builder.Services.AddFluence().AddMeetWave().AddSawtakArabi();
        if (tsubasaLunaRouteRucherio) builder.Services.AddTsubasa().AddLunaRoute().AddRucherio();
        if (nebiusNomicIdeogram) builder.Services.AddNebius().AddNomic().AddIdeogram();
        if (huggingFaceMixedbreadSegmind) builder.Services.AddHuggingFace().AddMixedbread().AddSegmind();
        if (tetrateUpstageTypecast) builder.Services.AddTetrate().AddUpstage().AddTypecast();
        if (akashArceeAsync) builder.Services.AddAkashML().AddArceeAI().AddAsyncAI();
        if (nscaleDigitalOceanSpeechify) builder.Services.AddNscale().AddDigitalOcean().AddSpeechify();
        if (cloudRiftCoralBricksAudixa) builder.Services.AddCloudRift().AddCoralBricks().AddAudixa();
        if (crusoeAtlasCloudDeepdub) builder.Services.AddCrusoe().AddAtlasCloud().AddDeepdub();
        if (doublewordBananaPeelCreora) builder.Services.AddDoubleword().AddBananaPeel().AddCreora();
        if (akumiClarifaiBespokeLabs) builder.Services.AddClarifai().AddBespokeLabs();
        if (arkRouteBergetAstica) builder.Services.AddArkRoute().AddBergetAI().AddAstica();
        if (flexGrundenHelmcode) builder.Services.AddFlexAI().AddGrunden().AddHelmcode();
        if (bastionTensorUnreal) builder.Services.AddBastionGPT().AddTensorBlock().AddUnrealSpeech();
        if (aichixiaEdgeSpeakIsaacus) builder.Services.AddAichixia().AddEdgeSpeak().AddIsaacus();
        if (abliterationAIMagicxSpeechmatics) builder.Services.AddAbliteration().AddAIMagicx().AddSpeechmatics();
        if (dandoloBinericAstria) builder.Services.AddDandolo().AddBineric().AddAstria();
        if (andyApiArWriterCortecs) builder.Services.AddAndyAPI().AddARWriter().AddCortecs();
        if (asiOneRimeStabilityAI) builder.Services.AddASIOne().AddRime().AddStabilityAI();
        if (avianFishAudioLumaAI) builder.Services.AddAvian().AddFishAudio().AddLumaAI();
        if (augureCognitivessAIHorde) builder.Services.AddAugure().AddCognitivessAI().AddAIHorde();
        if (tikHubAIWellSaidYollomi) builder.Services.AddTikHubAI().AddWellSaid().AddYollomi();
        if (commonstackLeonardoNeuphonic) builder.Services.AddCommonstack().AddLeonardo().AddNeuphonic();
        if (baseApiByteSpaceCambai) builder.Services.AddBaseAPI().AddByteSpace().AddCAMBAI();
        if (aiBramhaReveAddisAI) builder.Services.AddAIBramha().AddReve().AddAddisAI();
        if (antimatterMurfAIPicsart) builder.Services.AddAntimatter().AddMurfAI().AddPicsart();
        if (inceptionRavenResemble) builder.Services.AddInceptionLabs().AddRaven().AddResembleAI();
        if (aivaraApekeyDeapi) builder.Services.AddAivara().AddApekey().AddDeAPI();
        if (athenaConnect0Crazyrouter) builder.Services.AddAthena().AddConnect0().AddCrazyrouter();
        if (clineEphoAgen) builder.Services.AddCline().AddEpho().AddAgen();
        if (askArcAgnesSoniox) builder.Services.AddAskARC().AddAgnesAI().AddSoniox();
        if (anyRouterAetherRunway) builder.Services.AddAnyRouter().AddAether().AddRunway();
        if (ambientAllTokenCirrascale) builder.Services.AddAmbient().AddAllToken().AddCirrascale();
        if (mistral) builder.Services.AddMistral();
        if (waferSpeechactorsVanceAI) builder.Services.AddWafer().AddSpeechactors().AddVanceAI();
        if (vakyamHasab) builder.Services.AddVakyam().AddHasab();
        if (tarkaAthanLabAishaAI) builder.Services.AddTarka().AddAthanLab().AddAishaAI();
        if (dataVaultShihabSm) builder.Services.AddDataVault().AddShihab().AddSmAI();
        if (whissle) builder.Services.AddWhissle();
        if (telenow) builder.Services.AddTelenow();
        if (askCodiReplicateYourVoic) builder.Services.AddAskCodi().AddReplicate().AddYourVoic();
        if (cailosNvidiaJSON2Video) builder.Services.AddCailos().AddNvidia().AddJSON2Video();
        if (braveHumeAicc) builder.Services.AddBrave().AddHumeAI().AddAICC();
        if (chatQTGuardGradium) builder.Services.AddChatQT().AddPredictionGuard().AddGradium();
        if (darkbloomAICreditsDataForSEO) builder.Services.AddDarkbloom().AddAICredits().AddDataForSEO();
        if (concentrateClauddyAzerion) builder.Services.AddConcentrate().AddClauddy().AddAzerion();
        if (deepbricksRegoloHedra) builder.Services.AddDeepbricks().AddRegoloAI().AddHedra();
        if (aionLabsHyperbolicAIBadgr) builder.Services.AddAionLabs().AddHyperbolic().AddAIBadgr();
        if (chainHubAkiAI302) builder.Services.AddChainHub().AddAKI().AddAI302();
        if (mammouthRespeecherLtx) builder.Services.AddMammouth().AddRespeecher().AddLTX();
        if (clodViduVoiceAI) builder.Services.AddClod().AddVidu().AddVoiceAI();
        if (vidModelOpenInferHetaf) builder.Services.AddVidModel().AddOpenInfer().AddHetaf();
        if (apiPieCanRouterClaudible) builder.Services.AddAPIpie().AddCanRouter().AddClaudible();
        if (embyAIAIsaDepaza) builder.Services.AddEmbyAI().AddAIsa().AddDepaza();
        if (caRouterDatabricksDeepInfra) builder.Services.AddCARouter().AddDatabricks().AddDeepInfra();
        if (apiYiChainGptAbacusAI) builder.Services.AddAPIyi().AddChainGPT().AddAbacusAI();
        if (apiPodBytePlusSmallestAI) builder.Services.AddAPIPod().AddBytePlus().AddSmallestAI();
        if (docketRouterQuiverVerbatik) builder.Services.AddDocketRouter().AddQuiverAI().AddVerbatik();
        if (stellarBaseMenaVoice) builder.Services.AddStellarBase().AddMenaVoice();
        if (apiPassEntrimAlphaNeural) builder.Services.AddAPIPASS().AddEntrim().AddAlphaNeural();
        if (edgeeEagmBytez) builder.Services.AddEdgee().AddEAGM().AddBytez();
        if (brainiallIonosNarakeet) builder.Services.AddBrainiall().AddIONOS().AddNarakeet();
        if (aiApiWorldCaseDevCometApi) builder.Services.AddAiApiWorld().AddCaseDev().AddCometAPI();
        if (dedalusAssistersAIHubMix) builder.Services.AddDedalusLabs().AddAssisters().AddAIHubMix();
        if (botVerseByteITEvoLinkAI) builder.Services.AddBotVerse().AddByteIT().AddEvoLinkAI();
        if (airouterDocsRouterModelScope) builder.Services.AddAIRouter().AddDocsRouter().AddModelScope();
        if (evidenceMDEvrocEverypixelLabs) builder.Services.AddEvidenceMD().AddEvroc().AddEverypixelLabs();
        if (allternitAmntApertis) builder.Services.AddAllternit().AddAmnt().AddApertis();
        if (aurikoBeastLabEden) builder.Services.AddAuriko().AddBeastLabAI().AddEdenAI();
        if (emberCloudEuGPTAIgateway) builder.Services.AddEmberCloud().AddEuGPT().AddAIgateway();
        if (verdaVocalStackZebracat) builder.Services.AddVerda().AddVocalStack().AddZebracat();
        if (circuitNotionTwelveLabsAiml) builder.Services.AddCircuitNotion().AddTwelveLabs().AddAIML();
        if (cheapGrokEcoiaCheaperInference) builder.Services.AddCheapGrok().AddEcoia().AddCheaperInference();
        if (baiduNagaAISambaNova) builder.Services.AddBaidu().AddNagaAI().AddSambaNova();
        if (authorization is null && headerAuth) builder.Services.AddStreaikHeaderAuth();
        var ids = new List<string> { "openai", "anthropic" };
        if (creeksideComputeEuqaiLOVO) ids.AddRange(["creeksidecompute", "euqai", "euqai-assets"]);
        if (blackboxElectronHubHostYourAI) ids.AddRange(["blackbox", "blackbox-cloud", "electronhub", "electronhub-assets", "hostyourai"]);
        if (apiYiChainGptAbacusAI) ids.AddRange(["apiyi", "chaingpt", "abacusai", "abacusai-assets"]);
        if (apiPodBytePlusSmallestAI) ids.AddRange(["apipod", "byteplus", "byteplus-delivery", "smallestai"]);
        if (docketRouterQuiverVerbatik) ids.AddRange(["docketrouter", "quiverai", "quiverai-assets", "verbatik", "verbatik-assets"]);
        if (stellarBaseMenaVoice) ids.AddRange(["stellarbase", "menavoice"]);
        if (apiPassEntrimAlphaNeural) ids.AddRange(["apipass", "entrim", "alphaneural", "alphaneural-assets"]);
        if (edgeeEagmBytez) ids.AddRange(["edgee", "eagm", "bytez", "bytez-assets"]);
        if (brainiallIonosNarakeet) ids.AddRange(["brainiall", "ionos", "ionos-media-delivery", "narakeet", "narakeet-media-delivery"]);
        if (aiApiWorldCaseDevCometApi) ids.AddRange(["aiapiworld", "casedev", "casedev-storage", "cometapi"]);
        if (dedalusAssistersAIHubMix) ids.AddRange(["dedaluslabs", "assisters", "aihubmix", "aihubmix-assets"]);
        if (botVerseByteITEvoLinkAI) ids.AddRange(["botverse", "byteit", "byteit-documents", "evolinkai", "evolinkai-uploads", "evolinkai-assets"]);
        if (airouterDocsRouterModelScope) ids.AddRange(["airouter", "docsrouter", "modelscope", "modelscope-assets"]);
        if (evidenceMDEvrocEverypixelLabs) ids.AddRange(["evidencemd", "evroc", "everypixellabs", "everypixellabs-assets"]);
        if (aurikoBeastLabEden) ids.AddRange(["auriko", "beastlabai", "edenai", "edenai-assets"]);
        if (emberCloudEuGPTAIgateway) ids.AddRange(["embercloud", "eugpt", "aigateway", "aigateway-assets"]);
        if (verdaVocalStackZebracat) ids.AddRange(["verda", "vocalstack", "zebracat", "zebracat-assets"]);
        if (circuitNotionTwelveLabsAiml) ids.AddRange(["circuitnotion", "twelvelabs", "aiml", "aiml-assets"]);
        if (cheapGrokEcoiaCheaperInference) ids.AddRange(["cheapgrok", "ecoia", "ecoia-assets", "cheaperinference", "cheaperinference-assets"]);
        if (baiduNagaAISambaNova) ids.AddRange(["baidu", "nagaai", "sambanova", "sambanova-agents"]);
        if (media) ids.AddRange(["deepgram", "imagerouter"]);
        if (media || decisions) ids.Add("openrouter");
        if (decisions) ids.Add("fireworks");
        if (compatibleChat) ids.AddRange(["deepseek", "groq", "together", "cerebras"]);
        if (liveProviders) ids.AddRange(["google", "spacexsi", "assemblyai"]);
        if (gladia) ids.Add("gladia");
        if (portedProviders) ids.AddRange(["canopywave", "daglo", "voyageai"]);
        if (sluisZyphraZeroEntropy) ids.AddRange(["sluis", "zyphra", "zeroentropy"]);
        if (moonshotJinaBlackForestLabs) ids.AddRange(["moonshot", "jina", "jina-search", "jina-reader", "blackforestlabs", "blackforestlabs-assets"]);
        if (chutesPineconeRecraft) ids.AddRange(["chutes", "pinecone", "recraft", "recraft-assets"]);
        if (arliAICartesiaCeleris) ids.AddRange(["arliai", "cartesia", "celeris"]);
        if (basetenCohereBria) ids.AddRange(["baseten", "cohere", "bria", "bria-delivery"]);
        if (cencoriDecartElevenLabs) ids.AddRange(["cencori", "decart", "elevenlabs"]);
        if (sonnaVatisSuperAgents) ids.AddRange(["sonnalabs", "sonnalabs-delivery", "vatistech", "superagentslabs"]);
        if (fluenceMeetWaveSawtak) ids.AddRange(["fluence", "fluence-delivery", "meetwave", "sawtakarabi"]);
        if (tsubasaLunaRouteRucherio) ids.AddRange(["tsubasa", "lunaroute", "rucherio", "rucherio-storage", "lunaroute-content"]);
        if (nebiusNomicIdeogram) ids.AddRange(["nebius", "nomic", "ideogram", "ideogram-assets"]);
        if (huggingFaceMixedbreadSegmind) ids.AddRange(["huggingface", "mixedbread", "segmind"]);
        if (tetrateUpstageTypecast) ids.AddRange(["tetrate", "upstage", "typecast"]);
        if (akashArceeAsync) ids.AddRange(["akashml", "akashml-assets", "arceeai", "async"]);
        if (nscaleDigitalOceanSpeechify) ids.AddRange(["nscale", "digitalocean", "speechify", "speechify-stream"]);
        if (cloudRiftCoralBricksAudixa) ids.AddRange(["cloudrift", "coralbricks", "audixa", "audixa-assets"]);
        if (crusoeAtlasCloudDeepdub) ids.AddRange(["crusoe", "atlascloud", "atlascloud-catalog", "atlascloud-assets", "deepdub", "deepdub-eu"]);
        if (doublewordBananaPeelCreora) ids.AddRange(["doubleword", "bananapeel", "creora"]);
        if (akumiClarifaiBespokeLabs) ids.AddRange(["clarifai", "clarifai-catalog", "bespokelabs"]);
        if (arkRouteBergetAstica) ids.AddRange(["arkroute", "bergetai", "astica", "astica-design"]);
        if (flexGrundenHelmcode) ids.AddRange(["flexai", "grunden", "helmcode"]);
        if (bastionTensorUnreal) ids.AddRange(["bastiongpt", "tensorblock", "tensorblock-assets", "unrealspeech", "unrealspeech-assets"]);
        if (aichixiaEdgeSpeakIsaacus) ids.AddRange(["aichixia", "edgespeak", "isaacus"]);
        if (abliterationAIMagicxSpeechmatics) ids.AddRange(["abliteration", "aimagicx", "speechmatics"]);
        if (dandoloBinericAstria) ids.AddRange(["dandolo", "bineric", "astria", "astria-delivery"]);
        if (andyApiArWriterCortecs) ids.AddRange(["andyapi", "arwriter", "cortecs"]);
        if (asiOneRimeStabilityAI) ids.AddRange(["asione", "rime", "stabilityai"]);
        if (avianFishAudioLumaAI) ids.AddRange(["avian", "fishaudio", "lumaai", "lumaai-delivery"]);
        if (augureCognitivessAIHorde) ids.AddRange(["augure", "cognitivessai", "aihorde", "aihorde-images", "aihorde-assets"]);
        if (tikHubAIWellSaidYollomi) ids.AddRange(["tikhubai", "wellsaid", "yollomi", "yollomi-assets"]);
        if (commonstackLeonardoNeuphonic) ids.AddRange(["commonstack", "leonardo", "leonardo-assets", "neuphonic"]);
        if (baseApiByteSpaceCambai) ids.AddRange(["baseapi", "bytespace", "cambai", "cambai-assets"]);
        if (aiBramhaReveAddisAI) ids.AddRange(["aibramha", "reve", "addisai", "addisai-assets"]);
        if (antimatterMurfAIPicsart) ids.AddRange(["antimatter", "murfai", "picsart"]);
        if (inceptionRavenResemble) ids.AddRange(["inceptionlabs", "raven", "resembleai"]);
        if (aivaraApekeyDeapi) ids.AddRange(["aivara", "apekey", "deapi", "deapi-assets"]);
        if (athenaConnect0Crazyrouter) ids.AddRange(["athena", "connect0", "crazyrouter", "crazyrouter-assets"]);
        if (clineEphoAgen) ids.AddRange(["cline", "epho", "agen"]);
        if (askArcAgnesSoniox) ids.AddRange(["askarc", "agnesai", "agnesai-delivery", "soniox", "soniox-speech"]);
        if (anyRouterAetherRunway) ids.AddRange(["anyrouter", "aether", "aether-delivery", "runway", "runway-delivery"]);
        if (ambientAllTokenCirrascale) ids.AddRange(["ambient", "alltoken", "alltoken-assets", "cirrascale"]);
        if (mistral) ids.Add("mistral");
        if (waferSpeechactorsVanceAI) ids.AddRange(["wafer", "speechactors", "vanceai", "vanceai-transfer"]);
        if (vidModelOpenInferHetaf) ids.AddRange(["vidmodel", "vidmodel-delivery", "openinfer", "hetaf"]);
        if (vakyamHasab) ids.AddRange(["vakyamai", "hasabai"]);
        if (tarkaAthanLabAishaAI) ids.AddRange(["tarka", "athanlab", "aishaai"]);
        if (dataVaultShihabSm) ids.AddRange(["datavault", "shihab", "sm"]);
        if (whissle) ids.Add("whissle");
        if (telenow) ids.Add("telenow");
        if (askCodiReplicateYourVoic) ids.AddRange(["askcodi", "replicate", "replicate-assets", "yourvoic"]);
        if (cailosNvidiaJSON2Video) ids.AddRange(["cailos", "nvidia", "json2video", "json2video-assets"]);
        if (braveHumeAicc) ids.AddRange(["brave", "brave-assets", "humeai", "aicc", "aicc-media"]);
        if (chatQTGuardGradium) ids.AddRange(["chatqt", "predictionguard", "gradium"]);
        if (darkbloomAICreditsDataForSEO) ids.AddRange(["darkbloom", "aicredits", "aicredits-delivery", "dataforseo"]);
        if (deepbricksRegoloHedra) ids.AddRange(["deepbricks", "regoloai", "hedra", "hedra-assets"]);
        if (aionLabsHyperbolicAIBadgr) ids.AddRange(["aionlabs", "hyperbolic", "aibadgr"]);
        if (chainHubAkiAI302) ids.AddRange(["chainhub", "aki", "ai302", "ai302-assets"]);
        if (mammouthRespeecherLtx) ids.AddRange(["mammouth", "respeecher", "ltx", "ltx-delivery"]);
        if (clodViduVoiceAI) ids.AddRange(["clod", "vidu", "vidu-assets", "voiceai"]);
        if (apiPieCanRouterClaudible) ids.AddRange(["apipie", "apipie-media", "canrouter", "canrouter-media", "claudible"]);
        if (embyAIAIsaDepaza) ids.AddRange(["embyai", "aisa", "aisa-assets", "depaza"]);
        if (caRouterDatabricksDeepInfra) ids.AddRange(["carouter", "databricks", "deepinfra", "deepinfra-assets"]);
        if (concentrateClauddyAzerion) ids.AddRange(["concentrate", "clauddy", "clauddy-images", "azerion", "azerion-delivery"]);
        if (allternitAmntApertis) ids.AddRange(["allternit", "amnt", "amnt-delivery", "apertis", "apertis-delivery"]);
        if (antbaseARKLabsApiAirforce) ids.AddRange(["antbase", "arklabs", "arklabs-assets", "apiairforce", "apiairforce-assets"]);
        if (tierUpToAPIsVolink) ids.AddRange(["tierup", "toapis", "volink"]);
        foreach (var id in ids)
            builder.Services.AddHttpClient(id).ConfigurePrimaryHttpMessageHandler(
                () => new Handler(requests, upstream ?? Reply));
        configure?.Invoke(builder.Services);
        configureHost?.Invoke(builder);
        foreach (var id in additionalHttpClients ?? [])
            builder.Services.AddHttpClient(id).ConfigurePrimaryHttpMessageHandler(() => new Handler(requests, upstream ?? Reply));
        var app = builder.Build();
        if (authorization is not null)
        {
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapGroup("").RequireAuthorization(authorization).MapStreaikGateway();
        }
        else app.MapStreaikGateway();
        configureApp?.Invoke(app);
        await app.StartAsync();
        return new FixtureHost(app, requests, fixtureProviderSettings && headerAuth && authorization is null);
    }

    // Existing protocol fixtures send their usual endpoint settings explicitly on the client wire.
    // Tests of the HeaderAuth contract itself opt out and supply their own headers.
    private sealed class ProviderSettingsFixture(IConfiguration config) : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Add("cloudflare", "AccountId", "abcdef0123456789abcdef0123456789");
            Add("byteplus", "Region", "ap-southeast");
            Add("speechmatics", "Region", "eu1");
            Add("amazonbedrock", "Region", "eu-west-1");
            Add("databricks", "Workspace", config["Providers:databricks:Endpoint"] ?? "fixture-workspace");
            Add("flexai", "Region", config["Providers:flexai:Region"] ?? "US");
            Add("gladia", "Region", config["Providers:gladia:Region"] ?? "eu");
            Add("watsonx", "Region", "us-south");
            Add("dust", "WorkspaceId", "work");
            Add("agenticworkforceme", "TenantId", "tenant");
            Add("alibaba", "Region", "ap-southeast-1");
            Add("requesty", "Region", "eu");
            Add("assemblyai", "Region", "us");
            Add("gradium", "Region", "eu");
            return base.SendAsync(request, ct);

            void Add(string provider, string field, string value)
            {
                var name = $"X-{provider}-{field}";
                if (request.Headers.Contains($"X-{provider}-Key") && !request.Headers.Contains(name))
                    request.Headers.Add(name, value);
            }
        }
    }

    public Task<HttpResponseMessage> PostAsync(string path, string body, params (string Name, string Value)[] headers)
        => SendAsync(path, body, headers);

    public Task<HttpResponseMessage> GetAsync(string path, params (string Name, string Value)[] headers)
        => SendAsync(path, null, headers);

    public async Task<HttpResponseMessage> PostFormAsync(string path, MultipartFormDataContent content, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return await Client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> SendAsync(string path, string? body, (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return await Client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }

    internal sealed record UpstreamRequest(string Host, string Path, JsonNode? Body, IReadOnlyDictionary<string, string> Headers)
    {
        public bool Stream => Headers.GetValueOrDefault("Accept") == "text/event-stream";
        public string? RawBody { get; init; }
        public string? ContentType { get; init; }
        public long? ContentLength { get; init; }
        public string Method { get; init; } = "GET";
    }

    private sealed class Handler(ConcurrentQueue<UpstreamRequest> requests, Func<UpstreamRequest, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // Capture before reading, since ReadAsStringAsync itself buffers the content.
            var contentLength = request.Content?.Headers.ContentLength;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var record = new UpstreamRequest(request.RequestUri!.Host, request.RequestUri.PathAndQuery,
                request.Content?.Headers.ContentType?.MediaType == "application/json" ? JsonNode.Parse(body!) : null,
                request.Headers.ToDictionary(pair => pair.Key, pair => string.Join(",", pair.Value), StringComparer.OrdinalIgnoreCase))
                { RawBody = body, ContentLength = contentLength, ContentType = request.Content?.Headers.ContentType?.ToString(), Method = request.Method.Method };
            requests.Enqueue(record);
            return reply(record);
        }
    }

    public static HttpResponseMessage Json(string payload, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Sse(params string[] data) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(data.Select(value => $"data: {value}\n\n")), Encoding.UTF8, "text/event-stream")
    };

    private const string ResponsesText = """
        {"id":"resp_1","object":"response","model":"upstream-revision","status":"completed","created_at":1700000000,"usage":{"input_tokens":8,"output_tokens":3,"total_tokens":11},"output":[{"type":"message","id":"msg_r","role":"assistant","status":"completed","phase":"final_answer","content":[{"type":"output_text","text":"hello","annotations":[],"future_content":4}]}],"future_response":true}
        """;
    private const string MessagesText = """
        {"type":"message","id":"msg_1","model":"upstream-revision","role":"assistant","content":[{"type":"text","text":"hello","future_content":4}],"stop_reason":"end_turn","usage":{"input_tokens":6,"cache_read_input_tokens":2,"output_tokens":3},"future_response":true}
        """;

    public static HttpResponseMessage Reply(UpstreamRequest request) => request.Path switch
    {
        "/v1/models" => Json("""{"data":[{"id":"vendor/Model","owned_by":"fixture"}]}"""),
        "/v1/models?limit=1000&lifecycle%5B%5D=active" => Json("""{"data":[{"id":"vendor/Model","display_name":"Claude Fixture","lifecycle":"active"},{"id":"deprecated","lifecycle":"deprecated"}],"has_more":true,"last_id":"with space"}"""),
        "/v1/models?limit=1000&lifecycle%5B%5D=active&after_id=with%20space" => Json("""{"data":[{"id":"second","display_name":"Claude Second","lifecycle":"active"},{"id":"retired","lifecycle":"retired"}],"has_more":false}"""),
        "/v1/agents?limit=100" => Json("""{"data":[],"next_page":null}"""),
        "/v1/agents?order=desc&limit=100" => Json("""{"data":[],"has_more":false}"""),
        "/v1/chat/completions" when request.Stream => Sse("""
            {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"upstream-revision","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}],"future_response":true}
            """, "[DONE]"),
        "/v1/chat/completions" => Json("""
            {"id":"chat_1","object":"chat.completion","created":1,"model":"upstream-revision","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"future_response":true}
            """),
        "/v1/messages" when request.Stream => Sse(MessageStart,
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":"","future_content":4}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hello"}}""",
            """{"type":"content_block_stop","index":0}""", MessageDelta, MessageStop),
        "/v1/messages" => Json(MessagesText),
        "/v1/responses" when request.Stream => Sse(
            $$"""{"type":"response.created","sequence_number":0,"response":{{ResponsesText}}}""",
            """{"type":"response.output_text.delta","sequence_number":1,"item_id":"msg_r","content_index":0,"output_index":0,"delta":"hello","future_response":true}""",
            """{"type":"response.output_text.done","sequence_number":2,"item_id":"msg_r","content_index":0,"output_index":0,"text":"hello"}""",
            $$"""{"type":"response.completed","sequence_number":3,"response":{{ResponsesText}}}"""),
        "/v1/responses" => Json(ResponsesText),
        _ => throw new InvalidOperationException($"Unexpected fixture request: {request.Path}")
    };

    internal const string MessageStart = """{"type":"message_start","message":{"type":"message","id":"msg_1","model":"upstream-revision","role":"assistant","content":[],"usage":{"input_tokens":6,"cache_read_input_tokens":2,"output_tokens":0}}}""";
    internal const string MessageDelta = """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}""";
    internal const string MessageStop = """{"type":"message_stop"}""";
}
