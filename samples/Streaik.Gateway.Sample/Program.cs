using Scalar.AspNetCore;
using Streaik.Gateway;
using Streaik.Gateway.Sample;
using Streaik.Providers;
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
using Streaik.Providers.APIpie;
using Streaik.Providers.CanRouter;
using Streaik.Providers.Claudible;
using Streaik.Providers.CARouter;
using Streaik.Providers.Databricks;
using Streaik.Providers.DeepInfra;
using Streaik.Providers.LTX;
using Streaik.Providers.Mammouth;
using Streaik.Providers.Respeecher;
using Streaik.Providers.Abliteration;
using Streaik.Providers.AIMagicx;
using Streaik.Providers.Speechmatics;
using Streaik.Providers.Anthropic;
using Streaik.Providers.AtlasCloud;
using Streaik.Providers.BlackForestLabs;
using Streaik.Providers.CanopyWave;
using Streaik.Providers.Daglo;
using Streaik.Providers.Deepdub;
using Streaik.Providers.Deepgram;
using Streaik.Providers.Mistral;
using Streaik.Providers.Fireworks;
using Streaik.Providers.Gladia;
using Streaik.Providers.ImageRouter;
using Streaik.Providers.Jina;
using Streaik.Providers.OpenAI;
using Streaik.Providers.OpenRouter;
using Streaik.Providers.VoyageAI;
using Streaik.Providers.Sluis;
using Streaik.Providers.ZeroEntropy;
using Streaik.Providers.Zyphra;
using Streaik.Vercel.Security;

var builder = WebApplication.CreateBuilder(args);


builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(230);
    o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(230);
    o.Limits.MaxRequestBodySize = null;
});

if (builder.Environment.IsDevelopment())
    builder.WebHost.ConfigureKestrel(options =>
        options.ListenLocalhost(5079));

builder.Services.AddEcho().AddOpenAI().AddAnthropic().AddImageRouter().AddDeepgram().AddGladia().AddOpenRouter().AddFireworks()
    .AddDeepSeek().AddGroq().AddTogether().AddCerebras().AddGoogle().AddSpaceXSI().AddAssemblyAI()
    .AddCanopyWave().AddDaglo().AddVoyageAI().AddSluis().AddZyphra().AddZeroEntropy()
    .AddMoonshot().AddJina().AddBlackForestLabs().AddChutes().AddPinecone().AddRecraft()
    .AddArliAI().AddCartesia().AddCeleris()
    .AddBaseten().AddCohere().AddBria()
    .AddCencori().AddDecart().AddElevenLabs()
    .AddNebius().AddNomic().AddIdeogram().AddMistral()
    .AddTetrate().AddUpstage().AddTypecast()
    .AddHuggingFace().AddMixedbread().AddSegmind()
    .AddAkashML().AddArceeAI().AddAsyncAI()
    .AddNscale().AddDigitalOcean().AddSpeechify()
    .AddCloudRift().AddCoralBricks().AddAudixa()
    .AddCrusoe().AddAtlasCloud().AddDeepdub()
    .AddDoubleword().AddBananaPeel().AddCreora()
    .AddAkumi().AddClarifai().AddBespokeLabs()
    .AddArkRoute().AddBergetAI().AddAstica()
    .AddAntbase().AddARKLabs().AddApiAirforce()
    .AddBastionGPT().AddTensorBlock().AddUnrealSpeech().AddAichixia().AddIsaacus()
    .AddAbliteration().AddAIMagicx().AddSpeechmatics()
    .AddDandolo().AddBineric().AddAstria()
    .AddAndyAPI().AddARWriter().AddCortecs()
    .AddASIOne().AddRime().AddStabilityAI()
    .AddAvian().AddFishAudio().AddLumaAI()
    .AddAugure().AddCognitivessAI().AddAIHorde()
    .AddTikHubAI().AddWellSaid().AddYollomi()
    .AddCommonstack().AddLeonardo().AddNeuphonic()
    .AddBaseAPI().AddByteSpace().AddCAMBAI()
    .AddAIBramha().AddReve().AddAddisAI()
    .AddAntimatter().AddMurfAI().AddPicsart()
    .AddInceptionLabs().AddRaven().AddResembleAI()
    .AddAivara().AddApekey().AddDeAPI()
    .AddAskARC().AddAgnesAI().AddSoniox()
    .AddAnyRouter().AddAether().AddRunway()
    .AddAmbient().AddAllToken().AddCirrascale()
    .AddWafer().AddSpeechactors().AddVanceAI()
    .AddAskCodi().AddReplicate().AddYourVoic()
    .AddClod().AddVidu().AddVoiceAI()
    .AddAPIpie().AddCanRouter().AddClaudible()
    .AddEmbyAI().AddAIsa().AddDepaza()
    .AddCARouter().AddDatabricks().AddDeepInfra()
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
    .AddAPIPod().AddBytePlus().AddSmallestAI()
    .AddDocketRouter().AddQuiverAI().AddVerbatik()
    .AddAPIPASS().AddEntrim().AddAlphaNeural()
    .AddBaidu().AddNagaAI().AddSambaNova()
    .AddEdgee().AddEAGM().AddBytez()
    .AddBrainiall().AddIONOS().AddNarakeet()
    .AddAiApiWorld().AddCaseDev().AddCometAPI()
    .AddDedalusLabs().AddAssisters().AddAIHubMix()
    .AddBotVerse().AddByteIT().AddEvoLinkAI()
    .AddAllternit().AddAmnt().AddApertis()
    .AddAuriko().AddBeastLabAI().AddEdenAI()
    .AddEmberCloud().AddEuGPT().AddAIgateway()
    .AddVerda().AddVocalStack().AddZebracat()
    .AddCircuitNotion().AddTwelveLabs().AddAIML()
    .AddCreeksideCompute().AddEuqai().AddLOVO()
    .AddBlackbox().AddElectronHub().AddHostYourAI()
    .AddStreaikHeaderAuth().AddStreaikReferences().AddStreaikPublicHostedTools();
if (builder.Configuration.GetValue<bool>("Providers:edgespeak:Enabled")) builder.Services.AddEdgeSpeak();
if (builder.Configuration.GetValue<bool>("Providers:cheapgrok:Enabled")) builder.Services.AddCheapGrok();
if (builder.Configuration.GetValue<bool>("Providers:ecoia:Enabled")) builder.Services.AddEcoia();
if (builder.Configuration.GetValue<bool>("Providers:cheaperinference:Enabled")) builder.Services.AddCheaperInference();
if (builder.Configuration["Gateway:ApprovalSigningKey"] is { } secret && !string.IsNullOrWhiteSpace(secret))
    builder.Services.AddSingleton(new ToolApprovalSigner(secret));

builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
           .AllowAnyHeader()
           .AllowAnyOrigin()
           .AllowAnyMethod()
            .WithExposedHeaders("WWW-Authenticate")));

builder.Services.AddOpenApi(GatewayOpenApi.Configure);
builder.Services.AddOpenApi(GatewayCapabilityOpenApi.DocumentName, GatewayCapabilityOpenApi.Configure);

builder.Services.AddStreaikGatewayMcp(builder.Configuration, headerAuth: true);
var app = builder.Build();
app.UseCors();
app.MapStreaikGateway();
app.MapStreaikGatewayMcp();
app.MapOpenApi();
app.MapScalarApiReference(options => options
    .AddDocument("v1", "By API family", isDefault: true)
    .AddDocument(GatewayCapabilityOpenApi.DocumentName, "By capability"));
app.Run();
