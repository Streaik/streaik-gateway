using System.Security.Claims;
using System.Text.Json;
using Streaik.Gateway;
using Streaik.Gateway.AzureAuth;
using Streaik.Providers.AgentDiscuss;
using Streaik.Providers.Blink;
using Streaik.Providers.CamelAI;
using Streaik.Providers;
using Streaik.Providers.Aditya;
using Streaik.Providers.Anymize;
using Streaik.Providers.Kataleptic;
using Streaik.Providers.MemoryRouter;
using Streaik.Providers.ModelMax;
using Streaik.Providers.RaxAI;
using Streaik.Providers.InferexAI;
using Streaik.Providers.Lingvanex;
using Streaik.Providers.Nextbit;
using Streaik.Providers.Interfaze;
using Streaik.Providers.PrunaAI;
using Streaik.Providers.ParallelAI;
using Streaik.Providers.Poolside;
using Streaik.Providers.RelaxAI;
using Streaik.Providers.Alibaba;
using Streaik.Providers.Cursor;
using Streaik.Providers.DevicAI;
using Streaik.Providers.TextSynth;
using Streaik.Providers.GMICloud;
using Streaik.Providers.Gnani;
using Streaik.Providers.MaritacaAI;
using Streaik.Providers.YouCom;
using Streaik.Providers.Yutori;
using Streaik.Providers.Thaura;
using Streaik.Providers.Valyu;
using Streaik.Providers.VLMRun;
using Streaik.Providers.Dowse;
using Streaik.Providers.ClicheFactory;
using Streaik.Providers.Twigg;
using Streaik.Providers.UncensoredChat;
using Streaik.Providers.WebCrawlerAPI;
using Streaik.Providers.WebsearchAPI;
using Streaik.Providers.Exa;
using Streaik.Providers.Mireye;
using Streaik.Providers.Fikra;
using Streaik.Providers.Keyplex;
using Streaik.Providers.Hyperresearch;
using Streaik.Providers.SproutsData;
using Streaik.Providers.FlyMyAI;
using Streaik.Providers.PyAI;
using Streaik.Providers.FrontiereAI;
using Streaik.Providers.Porten;
using Streaik.Providers.SippulseAI;
using Streaik.Providers.Synexa;
using Streaik.Providers.TeamDay;
using Streaik.Providers.Thalam;
using Streaik.Providers.WAYSCloud;
using Streaik.Providers.JassieAI;
using Streaik.Providers.Krutrim;
using Streaik.Providers.Lyceum;
using Streaik.Providers.Melious;
using Streaik.Providers.MonsterGaming;
using Streaik.Providers.TigerCity;
using Streaik.Providers.TokenFlux;
using Streaik.Providers.VIABLELab;
using Streaik.Providers.Keln;
using Streaik.Providers.DecisionNode;
using Streaik.Providers.DecisionsAPI;
using Streaik.Providers.SystemOne;
using Streaik.Providers.SystemOneModels;
using Streaik.Providers.EvalMatch;
using Streaik.Providers.Veralens;
using Streaik.Providers.Nolgia;
using Streaik.Providers.SurplusIntelligence;
using Streaik.Providers.Buildprint;
using Streaik.Providers.Renderful;
using Streaik.Providers.Runtimo;
using Streaik.Providers.MIAPI;
using Streaik.Providers.OpusCode;
using Streaik.Providers.Sennoric;
using Streaik.Providers.Ainvented;
using Streaik.Providers.Octen;
using Streaik.Providers.BaguetteBot;
using Streaik.Providers.ClawLite;
using Streaik.Providers.AIRouter;
using Streaik.Providers.DocsRouter;
using Streaik.Providers.Nodion;
using Streaik.Providers.Occludra;
using Streaik.Providers.OCRSkill;
using Streaik.Providers.OpenOCR;
using Streaik.Providers.OCRRouter;
using Streaik.Providers.SimplyParse;
using Streaik.Providers.PDFluent;
using Streaik.Providers.VidmanAI;
using Streaik.Providers.TheParserCompany;
using Streaik.Providers.PennyOCR;
using Streaik.Providers.ModelScope;
using Streaik.Providers.AIHubMix;
using Streaik.Providers.BotVerse;
using Streaik.Providers.ByteIT;
using Streaik.Providers.EvoLinkAI;
using Streaik.Providers.Blackbox;
using Streaik.Providers.ElectronHub;
using Streaik.Providers.HostYourAI;
using Streaik.Providers.Sovinfra;
using Streaik.Providers.Tapas;
using Streaik.Providers.UncloseAI;
using Streaik.Providers.LelapaAI;
using Streaik.Providers.MLJunction;
using Streaik.Providers.Sutra;
using Streaik.Providers.Boundless;
using Streaik.Providers.HCompany;
using Streaik.Providers.ScrapeLLM;
using Streaik.Providers.ShuttleAI;
using Streaik.Providers.AgentCommons;
using Streaik.Providers.EasyAgent;
using Streaik.Providers.Incord;
using Streaik.Providers.Blade;
using Streaik.Providers.ClawHub;
using Streaik.Providers.Fal;
using Streaik.Providers.Runware;
using Streaik.Providers.TerminalSkills;
using Streaik.Providers.EmpirioLabsAI;
using Streaik.Providers.EUrouter;
using Streaik.Providers.Auriko;
using Streaik.Providers.BeastLabAI;
using Streaik.Providers.EdenAI;
using Streaik.Providers.Assisters;
using Streaik.Providers.AbacusAI;
using Streaik.Providers.ChainGPT;
using Streaik.Providers.APIpie;
using Streaik.Providers.CanRouter;
using Streaik.Providers.Claudible;
using Streaik.Providers.CARouter;
using Streaik.Providers.InferenceClub;
using Streaik.Providers.LightOn;
using Streaik.Providers.LovelyRouter;
using Streaik.Providers.Databricks;
using Streaik.Providers.DeepInfra;
using Streaik.Providers.LTX;
using Streaik.Providers.Infomaniak;
using Streaik.Providers.Kilo;
using Streaik.Providers.LectoAI;
using Streaik.Providers.Mammouth;
using Streaik.Providers.Respeecher;
using Streaik.Providers.Abliteration;
using Streaik.Providers.OVHcloud;
using Streaik.Providers.TEAI;
using Streaik.Providers.WavenAI;
using Streaik.Providers.AIMagicx;
using Streaik.Providers.Speechmatics;
using Streaik.Providers.BreadTTS;
using Streaik.Providers.Hoppou;
using Streaik.Providers.NeuronAI;
using Streaik.Providers.Aderra;
using Streaik.Providers.FOTOhub;
using Streaik.Providers.GebAI;
using Streaik.Providers.Mibyan;
using Streaik.Providers.AudioPodAI;
using Streaik.Providers.BroadRouter;
using Streaik.Providers.Ditfa;
using Streaik.Providers.Speko;
using Streaik.Providers.Anthropic;
using Streaik.Providers.AtlasCloud;
using Streaik.Providers.BlackForestLabs;
using Streaik.Providers.Quantanova;
using Streaik.Providers.Radient;
using Streaik.Providers.ScalixWorld;
using Streaik.Providers.SimpleLLM;
using Streaik.Providers.Softref;
using Streaik.Providers.Tilde;
using Streaik.Providers.GoogleTranslate;
using Streaik.Providers.ReGraph;
using Streaik.Providers.Runtype;
using Streaik.Providers.Qiniu;
using Streaik.Providers.Flatseek;
using Streaik.Providers.KalpaLabs;
using Streaik.Providers.LevantoLabs;
using Streaik.Providers.GeekAI;
using Streaik.Providers.MumeAI;
using Streaik.Providers.SailResearch;
using Streaik.Providers.Helicone;
using Streaik.Providers.Routeway;
using Streaik.Providers.Requesty;
using Streaik.Providers.GrooveDev;
using Streaik.Providers.JouleCloud;
using Streaik.Providers.KissAPI;
using Streaik.Providers.OfoxAI;
using Streaik.Providers.Tavily;
using Streaik.Providers.Tako;
using Streaik.Providers.GeneralCompute;
using Streaik.Providers.Swarms;
using Streaik.Providers.Telnyx;
using Streaik.Providers.TrueFoundry;
using Streaik.Providers.GreenPT;
using Streaik.Providers.Inferel;
using Streaik.Providers.GateRouter;
using Streaik.Providers.IonRouter;
using Streaik.Providers.MachineFi;
using Streaik.Providers.Lara;
using Streaik.Providers.Linkup;
using Streaik.Providers.LuminoAI;
using Streaik.Providers.Nodebyt;
using Streaik.Providers.HarnessRouter;
using Streaik.Providers.LLMStats;
using Streaik.Providers.Osiris;
using Streaik.Providers.OrqRouter;
using Streaik.Providers.TensorX;
using Streaik.Providers.JuiceFactory;
using Streaik.Providers.PaperInstruments;
using Streaik.Providers.Upivia;
using Streaik.Providers.CanopyWave;
using Streaik.Providers.Daglo;
using Streaik.Providers.Fortytwo;
using Streaik.Providers.GooseAI;
using Streaik.Providers.HiNow;
using Streaik.Providers.Deepdub;
using Streaik.Providers.Deepgram;
using Streaik.Providers.ShunyaLabs;
using Streaik.Providers.Trelis;
using Streaik.Providers.Mistral;
using Streaik.Providers.Fireworks;
using Streaik.Providers.Gladia;
using Streaik.Providers.ImageRouter;
using Streaik.Providers.Impossibl;
using Streaik.Providers.MiroMind;
using Streaik.Providers.RedPill;
using Streaik.Providers.Jina;
using Streaik.Providers.OpenAI;
using Streaik.Providers.OpenRouter;
using Streaik.Providers.OrqAgentRuntime;
using Streaik.Providers.VoyageAI;
using Streaik.Providers.Sluis;
using Streaik.Providers.StrikeAI;
using Streaik.Providers.TencentHunyuan;
using Streaik.Providers.ZeroEntropy;
using Streaik.Providers.Zoom;
using Streaik.Providers.Zyphra;
using Streaik.Providers.AI21;
using Streaik.Providers.RekaAI;
using Streaik.Providers.SunoAPI;
using Streaik.Providers.Nabrah;
using Streaik.Providers.Simplismart;
using Streaik.Providers.Situra;
using Streaik.Providers.SovereignEG;
using Streaik.Providers.Loynd;
using Streaik.Providers.Nataris;
using Streaik.Providers.NaceAI;
using Streaik.Providers.NEARAI;
using Streaik.Providers.NetMind;
using Streaik.Providers.Noiz;
using Streaik.Providers.NousResearch;
using Streaik.Providers.Tinfoil;
using Streaik.Providers.Waslo;
using Streaik.Providers.WrenAI;
using Streaik.Providers.KhayaAI;
using Streaik.Providers.Navana;
using Streaik.Providers.MayaResearch;
using Streaik.Providers.XVoice;
using Streaik.Providers.ZyloAPI;
using Streaik.Providers.LangbasePipe;
using Streaik.Providers.ReByteModels;
using Streaik.Providers.RewindAI;
using Streaik.Providers.Haimaker;
using Streaik.Providers.Munito;
using Streaik.Providers.PaxaLabs;
using Streaik.Providers.Perceptron;
using Streaik.Providers.Infermatic;
using Streaik.Providers.Finora;
using Streaik.Providers.ILMU;
using Streaik.Providers.Inceptron;
using Streaik.Providers.Vapi;
using Streaik.Providers.WaveSpeed;
using Streaik.Providers.TinyFish;
using Streaik.Providers.VibeKit;
using Streaik.Providers.Viktor;
using Streaik.Providers.ZeroG;
using Streaik.Providers.SandAI;
using Streaik.Providers.Jenova;
using Streaik.Providers.ModelSync;
using Streaik.Providers.OnlyPixAI;
using Streaik.Providers.HorayAI;
using Streaik.Providers.MatterAI;
using Streaik.Providers.Octagon;
using Streaik.Providers.Lightcone;
using Streaik.Providers.Hanzo;
using Streaik.Providers.MeshAPI;
using Streaik.Providers.Secrypt;
using Streaik.Providers.SenseNova;
using Streaik.Telemetry;
using Streaik.Telemetry.SqlServer;
using Streaik.Vercel.Security;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration["Providers:evalmatch:AllowKeylessModelListing"] ??= "false";
builder.Configuration["Providers:olaverselab:AllowKeylessModelListing"] ??= "false";
builder.Configuration["Providers:aurora:AllowKeylessModelListing"] ??= "false";
builder.Configuration["Providers:launchables:AllowKeylessModelListing"] ??= "false";
builder.Configuration["Providers:via:AllowKeylessModelListing"] ??= "false";
builder.Configuration["Providers:morse:AllowKeylessModelListing"] ??= "false";

builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(230);
    o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(230);
    o.Limits.MaxRequestBodySize = null;
});

var azureAd = builder.Configuration.GetSection("AzureAd");
var hasClientSecret = !string.IsNullOrWhiteSpace(azureAd["ClientSecret"]);
var enableCopilot = builder.Configuration.GetValue<bool?>("Providers:copilot:Enabled") ?? hasClientSecret;
if (enableCopilot && !hasClientSecret)
    throw new InvalidOperationException("Microsoft 365 Copilot requires a server-side AzureAd:ClientSecret.");

EntraGatewayAuth.Add(builder.Services, azureAd, enableCopilot);

builder.Services.AddStreaikSqlUsageTelemetry<EntraUsageUserIdResolver>(
    builder.Configuration.GetConnectionString(SqlUsageTelemetry.ConnectionStringName));
if (builder.Configuration["Gateway:ApprovalSigningKey"] is { } secret && !string.IsNullOrWhiteSpace(secret))
{
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<ToolApprovalSigner>(services =>
    {
        var user = services.GetRequiredService<IHttpContextAccessor>().HttpContext?.User;
        var subject = user?.FindFirst(ClaimTypes.NameIdentifier) ?? user?.FindFirst("sub");
        // A missing authenticated subject must never fall back to a host-wide approval.
        return user?.Identity?.IsAuthenticated == true && subject is not null && !string.IsNullOrWhiteSpace(subject.Value)
            ? new ToolApprovalSigner(secret, JsonSerializer.Serialize(new[] { subject.Issuer, subject.Value })) : null!;
    });
}
builder.Services.AddEcho().AddOpenAI().AddAnthropic().AddImageRouter().AddDeepgram().AddGladia().AddOpenRouter().AddFireworks()
    .AddQualquerModelo().AddOmnara().AddFourHz()
    .AddOrbitali().AddVUILabs().AddAquaVoice()
    .AddAIAND().AddQevron().AddKittenML()
    .AddCloudRaker().AddTessera().AddASRGE().AddReson8().AddReturnZero().AddPhonic()
    .AddDeepSeek().AddGroq().AddTogether().AddCerebras().AddLogits().AddGoogle().AddSpaceXSI().AddAssemblyAI()
    .AddPlamo().AddInterfaze().AddPrunaAI()
    .AddAgentPhone().AddDeepL().AddInworld().AddNapster().AddNiaVoice().AddOpperAI().AddPalabraAI().AddSpeakAI().AddXpectrum()
    .AddCanopyWave().AddDaglo().AddVoyageAI().AddSluis().AddZyphra().AddZeroEntropy()
    .AddFortytwo().AddGooseAI().AddHiNow()
    .AddAI21().AddRekaAI().AddSunoAPI()
    .AddMoonshot().AddJina().AddBlackForestLabs().AddChutes().AddPinecone().AddRecraft()
    .AddMiniMax().AddScaleway().AddMorph().AddOptidata().AddLegionEdge()
    .AddSkytells().AddTegeurinAI().AddLahja()
    .AddArliAI().AddCartesia().AddCeleris().AddBaseten().AddCohere().AddBria().AddShunyaLabs().AddTrelis()
    .AddCencori().AddDecart().AddElevenLabs().AddEvomLabs().AddZeligate()
    .AddSonnaLabs().AddVatisTech().AddSuperAgentsLabs()
    .AddFluence().AddMeetWave().AddSawtakArabi()
    .AddTsubasa().AddLunaRoute().AddRucherio()
    .AddNebius().AddNomic().AddIdeogram().AddMistral()
    .AddTetrate().AddUpstage().AddTypecast()
    .AddLuxia().AddAlphaEdge().AddNamu()
    .AddHuggingFace().AddMixedbread().AddSegmind()
    .AddAkashML().AddArceeAI().AddAsyncAI()
    .AddNscale().AddDigitalOcean().AddSpeechify()
    .AddCloudRift().AddCoralBricks().AddAudixa()
    .AddAgentics().AddAgenticWorkforceME().AddDust().AddPlungeAI().AddMusher()
    .AddCrusoe().AddAtlasCloud().AddDeepdub()
    .AddDoubleword().AddBananaPeel().AddCreora()
    .AddBespokeLabs()
    .AddArkRoute().AddBergetAI().AddAstica()
    .AddFlexAI().AddGrunden().AddHelmcode().AddLLM4Agents().AddNimblesite()
    .AddAntbase().AddARKLabs().AddApiAirforce()
    .AddBastionGPT().AddTensorBlock().AddUnrealSpeech().AddAichixia().AddIsaacus()
    .AddSimular().AddSonilo().AddWaveTranscribe()
    .AddAbliteration().AddAIMagicx().AddSpeechmatics().AddBreadTTS().AddMoses().AddReadAloudAI().AddSonexLabs().AddHoppouAI().AddNeuronAI().AddSpero().AddMobilerun()
    .AddNextbit().AddLingvanex().AddInferexAI()
    .AddDandolo().AddBineric().AddAstria()
    .AddAndyAPI().AddARWriter().AddCortecs()
    .AddASIOne().AddRime().AddStabilityAI()
    .AddAvian().AddFishAudio().AddLumaAI()
    .AddAugure().AddCognitivessAI().AddAIHorde()
    .AddTikHubAI().AddWellSaid().AddYollomi()
    .AddCommonstack().AddLeonardo().AddNeuphonic()
    .AddBaseAPI().AddByteSpace().AddCAMBAI()
    .AddAIBramha().AddReve().AddAddisAI().AddAmanai().AddMansa()
    .AddAntimatter().AddMurfAI().AddPicsart()
    .AddInceptionLabs().AddRaven().AddResembleAI()
    .AddAivara().AddApekey().AddDeAPI()
    .AddAthena().AddConnect0().AddCrazyrouter()
    .AddCline().AddEpho().AddAgen()
    .AddAskARC().AddAgnesAI().AddSoniox()
    .AddAnyRouter().AddAether().AddRunway()
    .AddAmbient().AddAllToken().AddCirrascale()
    .AddWafer().AddSpeechactors().AddVanceAI().AddVakyam().AddHasab().AddWhissle().AddTelenow().AddHamsa().AddAudome().AddRaya()
    .AddSuisseSpeech().AddAirCapsAI().AddFastInfra().AddMurmel()
    .AddBuildprint().AddRenderful().AddRuntimo()
    .AddLLM7().AddJigsawStack().AddCodebase()
    .AddAskCodi().AddReplicate().AddYourVoic()
    .AddClod().AddVidu().AddVoiceAI()
    .AddVidModel().AddOpenInfer().AddHetaf()
    .AddAPIpie().AddCanRouter().AddClaudible()
    .AddEmbyAI().AddAIsa().AddDepaza()
    .AddCARouter().AddDatabricks().AddDeepInfra()
    .AddModelRush().AddEldrim().AddTrustRoute()
    .AddWaibee().AddShisaAI().AddWayMore()
    .AddButlerCompute().AddGeluAI().AddGPUtw()
    .AddPowerspring().AddHopscotchLabs().AddHackrouter()
    .AddWebvines().AddVia().AddMorse()
    .AddNRouter().AddLowRouter().AddAurora()
    .AddAPIyi().AddChainGPT().AddAbacusAI()
    .AddCailos().AddNvidia().AddJSON2Video()
    .AddBrave().AddHumeAI().AddAICC()
    .AddChatQT().AddPredictionGuard().AddGradium()
    .AddDarkbloom().AddAICredits().AddDataForSEO()
    .AddConcentrate().AddClauddy().AddAzerion()
    .AddDeepbricks().AddRegoloAI().AddHedra()
    .AddAionLabs().AddHyperbolic().AddAIBadgr()
    .AddChainHub().AddAKI().AddAI302()
    .AddMammouth().AddRespeecher().AddLTX()
    .AddKilo().AddLectoAI().AddInfomaniak()
    .AddAPIPod().AddBytePlus().AddSmallestAI()
    .AddDocketRouter().AddQuiverAI().AddVerbatik()
    .AddStellarBase().AddMenaVoice().AddBotnoi()
    .AddAPIPASS().AddEntrim().AddAlphaNeural()
    .AddOpenference().AddOPInference().AddParel()
    .AddBaidu().AddNagaAI().AddSambaNova()
    .AddAINative().AddCloudFerro().AddAppNZ().AddZai().AddAnymize().AddKataleptic().AddAditya()
    .AddEdgee().AddEAGM().AddBytez()
    .AddBazaarLink().AddKugelAudio().AddUVoiceAI()
    .AddBrainiall().AddIONOS().AddNarakeet()
    .AddAiApiWorld().AddCaseDev().AddCometAPI()
    .AddDedalusLabs().AddAssisters().AddAIHubMix()
    .AddBotVerse().AddByteIT().AddEvoLinkAI()
    .AddAIRouter().AddDocsRouter().AddModelScope().AddOpenOCR().AddPennyOCR().AddVeralens()
    .AddOCRRouter().AddTheParserCompany().AddSimplyParse().AddEvalMatch()
    .AddPDFluent().AddVidmanAI()
    .AddNeevCloud().AddVOXO().AddSoynade()
    .AddNodion().AddOCRSkill().AddOccludra()
    .AddDuudlaga().AddSiemaAI().AddVoiceLab()
    .AddSference().AddLLMKiwi().AddHostinUz()
    .AddEvidenceMD().AddEvroc().AddEverypixelLabs()
    .AddFal().AddRunware().AddTerminalSkills()
    .AddFoureverland().AddGetGoAPI().AddFreedomGPT()
    .AddAgentAIGateway().AddClankie().AddCallMissed()
    .AddAgencyOSX()
    .AddClawLite().AddAinvented().AddBaguetteBot().AddOcten()
    .AddBlade().AddAgentCommons().AddClawHub()
    .AddEasyAgent().AddIncord()
    .AddAmp().AddAmpersand().AddAgentSky().AddPreAPI().AddBrowserUse().AddStorkAI().AddPlori().AddEverruns().AddAuthoric().AddRush().AddT0().AddLatentStack().AddCloudeCodes().AddSciSpace().AddIntron().AddNaive()
    .AddInferway().AddXpander()
    .AddNurion().AddDb60().AddNoirdoc()
    .AddLinkeAI().AddProto().AddHindsight()
    .AddOlaverseLab().AddAlemPlus().AddAvernic()
    .AddFabryka().AddFaurInfer()
    .AddAgentDiscuss().AddCamelAI().AddBlink()
    .AddTinfoil().AddWaveSpeed().AddWaslo()
    .AddViktor().AddVibeKit().AddTinyFish()
    .AddUnbound().AddNetMind().AddNaceAI()
    .AddZeroG().AddSandAI()
    .AddJenova().AddModelSync().AddOnlyPixAI()
    .AddHaimaker().AddInfermatic().AddVapi()
    .AddRetellAI().AddRendergrid().AddCuddler()
    .AddFinora().AddInceptron().AddILMU()
    .AddOpenCodeGo().AddStepFun().AddHeyGen()
    .AddTextSynth().AddYouCom().AddYutori().AddHyperresearch().AddSproutsData().AddFlyMyAI().AddPyAI()
    .AddThaura().AddValyu().AddVLMRun()
    .AddDowse().AddExa().AddPerplexity().AddFikra().AddKeyplex().AddTwigg().AddClicheFactory()
    .AddUncensoredChat().AddWebCrawlerAPI().AddWebsearchAPI()
    .AddMaritacaAI().AddGnani().AddGMICloud()
    .AddVikasit().AddPuter().AddPiAPI()
    .AddKeln().AddNolgia().AddSurplusIntelligence().AddDecisionNode().AddDecisionsApi()
    .AddSystemOne().AddSystemOneModels().AddLaunchables().AddPlotWeaver()
    .AddLayaAI().AddFreedomSpeech().AddHALX()
    .AddEevo().AddVoicesAz().AddGenZiAI()
    .AddSuprsonic().AddTTSai().AddVoizum()
    .AddFiveDock().AddGlio().AddLiteRouter()
    .AddHicap().AddMixlayer().AddVogent()
    .AddKraftonAI().AddMsingiAI().AddSTTAI()
    .AddAllternit().AddAmnt().AddApertis()
    .AddSolheim().AddTrueOpen().AddEZOLabs()
    .AddAderra().AddSpeko().AddDitfa().AddAxForge().AddExperientialLabs()
    .AddInferencePortAI().AddCantoGen().AddS2Speech()
    .AddFOTOhub().AddMibyan().AddGebAI()
    .AddBroadRouter().AddAudioPodAI(builder.Configuration.GetValue<bool>("Providers:audiopodai:AllowPrivateClones"))
    .AddDeProcess().AddMihuAI().AddBairLab().AddDjelia()
    .AddTarka().AddAthanLab().AddAishaAI()
    .AddTranscrevo().AddLearnya().AddNeuroBlock()
    .AddDeepScript().AddAlbastar().AddVoicefinder()
    .AddDataVault().AddShihab().AddSmAI()
    .AddConway().AddCoze().AddEliza()
    .AddLLMStats().AddOsiris().AddHarnessRouter()
    .AddOmneity().AddNeuralRing().AddLogfare()
    .AddZyloAPI().AddXVoice().AddWrenAI()
    .AddKhayaAI().AddNavana().AddMayaResearch()
    .AddReByteModels().AddLangbasePipe().AddRewindAI()
    .AddKimrel().AddSovrGPT().AddNavyAI()
    .AddUltraSafe().AddXALEN().AddWAI()
    .AddZeabur().AddZenMux().AddZenlayer()
    .AddTheRouterAI().AddVenice().AddVultr().AddLyravox().AddInferenceAPIs().AddZeta().AddLynxTts().AddSpeechall().AddAltare()
    .AddAgDev().AddBlockRun()
    .AddHorayAI().AddMatterAI().AddOctagon()
    .AddAuriko().AddBeastLabAI().AddEdenAI()
    .AddAmazonBedrock().AddAgentContainer().AddEllipsis()
    .AddQuantanova().AddTilde().AddSoftref()
    .AddJuiceFactory().AddPaperInstruments().AddUpivia()
    .AddEmberCloud().AddEuGPT().AddAIgateway()
    .AddStandardCompute().AddSamtal().AddMintRouter()
    .AddVerda().AddVocalStack().AddZebracat()
    .AddTencentHunyuan().AddStrikeAI().AddZoom()
    .AddWAYSCloud().AddTeamDay().AddThalam()
    .AddCircuitNotion().AddTwelveLabs().AddAIML()
    .AddCreeksideCompute().AddEuqai()
    .AddTierUp().AddToAPIs().AddVolink()
    .AddBlackbox().AddElectronHub().AddHostYourAI()
    .AddSovinfra().AddUncloseAI().AddTapas()
    .AddSutra().AddMLJunction().AddLelapaAI()
    .AddBoundless().AddEUrouter().AddEmpirioLabsAI()
    .AddLongCat().AddLoynd().AddSubQ().AddTTSReader()
    .AddKrutrim().AddFrontiereAI().AddJassieAI()
    .AddTigerCity().AddTokenFlux().AddVIABLELab()
    .AddPorten().AddSippulseAI().AddSynexa()
    .AddTEAI().AddWavenAI().AddOVHcloud()
    .AddGWDG().AddInfercom().AddSunbirdAI()
    .AddNEARAI().AddNoiz().AddNousResearch()
    .AddFriendli().AddFeatherless().AddGetimg()
    .AddCommandCode().AddCortex().AddDecisionModels()
    .AddWriter().AddSarvam().AddNLPCloud()
    .AddOyu().AddCicora().AddBodhanAI()
    .AddAgent37().AddSEALION()
    .AddAlibaba().AddDevicAI().AddCursor()
    .AddPerceptron().AddPaxaLabs().AddMunito()
    .AddNabrah().AddNataris().AddVoraCompute().AddVoiceMaker().AddEverlit().AddTabbly().AddOpenSpeech().AddVoicely().AddCastReader()
    .AddGiggy().AddModulate()
    .AddSimplismart().AddSitura().AddSovereignEG()
    .AddWiseRouter().AddXpersona().AddXiaomiMIMO()
    .AddLightcone().AddSenseNova().AddSecrypt()
    .AddMeshAPI().AddHanzo().AddM8tes()
    .AddGoogleTranslate().AddReGraph().AddRuntype()
    .AddRunAPI().AddPublicAI().AddQiniu()
    .AddSarashina().AddNileAI().AddRunaii()
    .AddParticle().AddLutheos().AddSundayPyjamas()
    .AddMemoryRouter().AddRaxAI().AddModelMax()
    .AddFred().AddGPTProto().AddFastRouter()
    .AddIndieRouter().AddKeiInference()
    .AddGateRouter().AddIonRouter().AddMachineFi()
    .AddLara().AddLinkup().AddLuminoAI()
    .AddShengsuanyun().AddOrqAgentRuntime()
    .AddNodebyt().AddTensorX().AddOrqRouter()
    .AddHeabsy().AddPicklyone().AddMireye()
    .AddMangoBoost().AddTokenSpend().AddHush()
    .AddFlatseek().AddKalpaLabs().AddLevantoLabs()
    .AddParalonCloud().AddRampRouter().AddPawaAI()
    .AddScalixWorld().AddRadient().AddSimpleLLM()
    .AddLumecoder().AddParasail().AddLumenfall()
    .AddMiroMind().AddRedPill().AddImpossibl()
    .AddGeekAI().AddSailResearch().AddMumeAI()
    .AddHetzner().AddLucidQuery().AddMonica()
    .AddHelicone().AddRouteway().AddRequesty()
    .AddSUFY().AddTrustedRouter().AddVivgrid()
    .AddTiarina().AddMaxlayer().AddKiosapi()
    .AddTheOldAPI().AddSynthetic().AddTokenLab()
    .AddSkypoolToken().AddStreamLake().AddSudoRouter()
    .AddSargalay().AddLogicosLLMHub().AddNanoGPT()
    .AddPrimeIntellect().AddRadiance().AddRoutePlex()
    .AddNRPNautilus().AddOmniaKey().AddOpenLimits()
    .AddMonsterGaming().AddMelious().AddLyceum()
    .AddOndeInference().AddOlgu().AddPindo()
    .AddTokenHub().AddUniAPI().AddToken360()
    .AddFounden().AddJouleCloud().AddGrooveDev()
    .AddLovelyRouter().AddLightOn().AddInferenceClub()
    .AddPoe().AddOpenCodeConsole().AddVercel()
    .AddLexiCo().AddMia21().AddLibertAI()
    .AddPoolside().AddRelaxAI().AddParallel()
    .AddSUMMA().AddHatzAI().AddNexosAI()
    .AddNeuralwatt().AddPixserp().AddOpenAdapter()
    .AddMIAPI().AddOpusCode().AddSennoric()
    .AddKissAPI().AddOfoxAI().AddTavily().AddTako()
    .AddGeneralCompute().AddGreenPT().AddInferel()
    .AddSwarms().AddTelnyx().AddTrueFoundry()
    .AddHCompany().AddScrapeLLM().AddShuttleAI()
    .AddPyrois().AddSpawnlabs().AddSandBase()
    .AddStreaikReferences().AddStreaikPublicHostedTools();
if (builder.Configuration.GetValue<bool>("Providers:edgespeak:Enabled")) builder.Services.AddEdgeSpeak();
// CondenseChat receives the selected upstream provider credential as well as its own.
if (!string.IsNullOrWhiteSpace(builder.Configuration["Providers:cloudflare:AccountId"])) builder.Services.AddCloudflare();
if (!string.IsNullOrWhiteSpace(builder.Configuration["Providers:watsonx:Endpoint"])) builder.Services.AddWatsonX();
builder.Services.AddOllama().AddModelsLab();
if (!string.IsNullOrWhiteSpace(builder.Configuration["Providers:modal:Endpoint"])) builder.Services.AddModal();
if (builder.Configuration.GetValue<bool>("Providers:condensechat:Enabled")) builder.Services.AddCondenseChat();
if (builder.Configuration.GetValue<bool>("Providers:cheapgrok:Enabled")) builder.Services.AddCheapGrok();
if (builder.Configuration.GetValue<bool>("Providers:ecoia:Enabled")) builder.Services.AddEcoia();
if (builder.Configuration.GetValue<bool>("Providers:cheaperinference:Enabled")) builder.Services.AddCheaperInference();
await VaultProviderKeys.LoadAsync(builder);
AzureServices.Add(builder.Services, builder.Configuration.GetSection("AIServices:Azure"));

builder.Services.AddStreaikGatewayMcp(builder.Configuration);
var app = builder.Build();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.MapGroup("").RequireAuthorization(EntraGatewayAuth.Access).MapStreaikGateway();
app.MapStreaikGatewayMcp(EntraGatewayAuth.Access, advertiseEntraBearer: true);
await app.RunAsync();
