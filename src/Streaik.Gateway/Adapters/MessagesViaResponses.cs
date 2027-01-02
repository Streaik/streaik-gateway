using System.Text.Json;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.AgentDiscuss;
using Streaik.Providers.CamelAI;
using Streaik.Providers.Dowse;
using Streaik.Providers.ClicheFactory;
using Streaik.Providers.Twigg;
using Streaik.Providers.WebCrawlerAPI;
using Streaik.Providers.WebsearchAPI;
using Streaik.Providers.Exa;
using Streaik.Providers.Hyperresearch;
using Streaik.Providers.Mireye;
using Streaik.Providers.Octagon;
using Streaik.Providers.SproutsData;
using Streaik.Providers.Upivia;
using Streaik.Providers.YouCom;
using Streaik.Providers.Yutori;
using Streaik.Providers.WrenAI;
using Streaik.Providers.TeamDay;
using Streaik.Providers.WAYSCloud;
using Streaik.Responses;
using Streaik.Providers.TinyFish;
using Streaik.Providers.VibeKit;
using Streaik.Responses.Streaming;

namespace Streaik.Gateway;

internal static partial class ProtocolAdapters
{
    public static async Task MessagesViaResponsesAsync(GatewayCall call, MessagesRequest request, IResponsesProvider provider)
    {
        var vlmFiles = call.ProviderId == Streaik.Providers.VLMRun.VLMRunProvider.Id;
        var providerId = call.ProviderId is "dataforseo" or "mixlayer" or "allternit" or "amnt" or SpaceXSIProvider.Id or EuGPTProvider.Id or SubQProvider.Id or ClankieProvider.Id
            or CondenseChatProvider.Id or AgDevProvider.Id or Streaik.Providers.Blade.BladeProvider.Id or JigsawStackProvider.Id
            or Streaik.Providers.Vapi.VapiProvider.Id or Streaik.Providers.Synexa.SynexaProvider.Id or OctagonProvider.Id or PawaAIProvider.Id
             or Streaik.Providers.TigerCity.TigerCityProvider.Id or TrustedRouterProvider.Id or Streaik.Providers.ParallelAI.ParallelProvider.Id or DowseProvider.Id or ClicheFactoryProvider.Id
            || PortedAgent(call.ProviderId) || IsWebTaskProvider(call.ProviderId) ? call.ProviderId : null;
        var nativeOptions = providerId == BrowserUseProvider.Id ? TakeBrowserUseOptions(request.AdditionalProperties)
            : providerId is SpawnlabsProvider.Id or SandBaseProvider.Id ? TakeChatOptions(call, providerId, request.AdditionalProperties)
            : PortedAgent(providerId) || providerId is Streaik.Providers.Blade.BladeProvider.Id or JigsawStackProvider.Id or Streaik.Providers.Vapi.VapiProvider.Id
                or Streaik.Providers.Synexa.SynexaProvider.Id or OctagonProvider.Id or PawaAIProvider.Id
                or Streaik.Providers.TigerCity.TigerCityProvider.Id
                ? TakeAgentOptions(request.AdditionalProperties, providerId!)
            : providerId is TrustedRouterProvider.Id or Streaik.Providers.ParallelAI.ParallelProvider.Id or DowseProvider.Id or ClicheFactoryProvider.Id || IsWebTaskProvider(providerId) ? TakeChatOptions(call, providerId, request.AdditionalProperties)
            : providerId is not null ? TakeScopedOptions(request.AdditionalProperties, providerId) : null;
        var dowseFiles = providerId == DowseProvider.Id && DowseProvider.IsDocumentModel(call.NativeModel);
        var native = ToResponses(request, agent: HostedAgentResponse(providerId), receiptPrefix: AgentReceiptPrefix(providerId),
            agentFiles: providerId is Agent37Provider.Id or AgentSkyProvider.Id or BrowserUseProvider.Id or CamelAIProvider.Id or Streaik.Providers.BaguetteBot.BaguetteBotProvider.Id or "agentcontainer" or "ellipsis"
                or Streaik.Providers.Cursor.CursorProvider.Id or Streaik.Providers.DevicAI.DevicAIProvider.Id or Streaik.Providers.Jenova.JenovaProvider.Id
                or Streaik.Providers.Runtype.RuntypeProvider.Id or PawaAIProvider.Id or Streaik.Providers.NaceAI.NaceAIProvider.Id or EverrunsProvider.Id or SciSpaceProvider.Id or RushProvider.Id
                || vlmFiles || dowseFiles || providerId is TwiggProvider.Id or ClicheFactoryProvider.Id || IsWebTaskProvider(providerId) || providerId == WriterProvider.Id && WriterProvider.IsAgent(call.NativeModel)
                || providerId is Streaik.Providers.EasyAgent.EasyAgentProvider.Id or Streaik.Providers.HCompany.HCompanyProvider.Id or M8tesProvider.Id,
            groupUserText: providerId is MireyeProvider.Id or Streaik.Providers.Valyu.ValyuProvider.Id or DowseProvider.Id, vlmFiles: vlmFiles, dowseFiles: dowseFiles,
            webUrls: IsWebTaskProvider(providerId), structuredOutput: providerId is Streaik.Providers.Tavily.TavilyProvider.Id or Streaik.Providers.Tako.TakoProvider.Id or TwiggProvider.Id or ClicheFactoryProvider.Id or TinyFishProvider.Id or Streaik.Providers.HCompany.HCompanyProvider.Id or M8tesProvider.Id,
            documentFiles: providerId is ClicheFactoryProvider.Id or M8tesProvider.Id);
        // Messages requires max_tokens even for agents whose generation limits are configured upstream.
        if (providerId is ParelProvider.Id or Streaik.Providers.Jenova.JenovaProvider.Id or M8tesProvider.Id) native.MaxOutputTokens = null;
        native.AdditionalProperties = nativeOptions;
        if (request.Stream == true)
            await call.WriteMessagesStreamAsync(MessageUpdates(provider.StreamResponseAsync(native, call.Headers, call.Ct), providerId, showAgentTools: true));
        else
        {
            var response = await provider.CreateResponseAsync(native, call.Headers, call.Ct);
            var result = ToMessages(response, agent: HostedAgentResponse(providerId), showAgentTools: true,
                approvalNotice: SessionApprovalNotice(providerId), scispace: providerId == SciSpaceProvider.Id);
            if (providerId is not null) result.Metadata = ResponseBridgeMetadata(response, providerId);
            await call.WriteAsync(result);
        }
    }

    internal static bool IsWebTaskProvider(string? provider) => provider is WebCrawlerAPIProvider.Id or WebsearchAPIProvider.Id
        or Streaik.Providers.Tavily.TavilyProvider.Id or Streaik.Providers.Tako.TakoProvider.Id or TinyFishProvider.Id or Streaik.Providers.ScrapeLLM.ScrapeLLMProvider.Id;

    private static Dictionary<string, JsonElement>? TakeScopedOptions(Dictionary<string, JsonElement>? properties, string provider)
        => properties?.Remove(provider, out var options) == true ? new() { [provider] = options } : null;

    private static Dictionary<string, JsonElement>? TakeBrowserUseOptions(Dictionary<string, JsonElement>? properties)
    {
        if (properties is null || properties.Count == 0) return null;
        var options = new Dictionary<string, JsonElement>(properties, StringComparer.Ordinal);
        properties.Clear();
        return options;
    }

    private static bool PortedAgent(string? provider) => provider is AgentDiscussProvider.Id or CamelAIProvider.Id or Agent37Provider.Id or AthenaProvider.Id or Connect0Provider.Id or AgencyOSXProvider.Id or EphoProvider.Id or AgenProvider.Id
         or FoundenProvider.Id or Streaik.Providers.HCompany.HCompanyProvider.Id or Streaik.Providers.HarnessRouter.HarnessRouterProvider.Id
        or Streaik.Providers.AI21.AI21Provider.Id or Streaik.Providers.Ainvented.AinventedProvider.Id or Streaik.Providers.BaguetteBot.BaguetteBotProvider.Id
        or Streaik.Providers.AgentCommons.AgentCommonsProvider.Id or AmpersandProvider.Id or AgentSkyProvider.Id or WriterProvider.Id or BrowserUseProvider.Id or PloriProvider.Id
        or Streaik.Providers.EasyAgent.EasyAgentProvider.Id
        or AgenticsRegistration.Id or AgenticWorkforceMERegistration.Id or DustRegistration.Id or AmpProvider.Id or OmnaraProvider.Id or EverrunsProvider.Id or T0Provider.Id or PlungeAIProvider.Id
        or RetellAIProvider.Id or AuthoricProvider.Id or RushProvider.Id or LatentStackProvider.Id or CloudeCodesProvider.Id or SciSpaceProvider.Id or NimblesiteProvider.Id or NaiveProvider.Id or MobilerunProvider.Id or SimularProvider.Id or TwiggProvider.Id
        or Streaik.Providers.Cursor.CursorProvider.Id or Streaik.Providers.DevicAI.DevicAIProvider.Id
        or Streaik.Providers.Buildprint.BuildprintProvider.Id or CodebaseProvider.Id or HeyGenProvider.Id or YouComProvider.Id or YutoriProvider.Id or "agentcontainer" or "ellipsis"
        or ExaProvider.Id or MireyeProvider.Id
        or Streaik.Providers.SippulseAI.SippulseAIProvider.Id or WrenAIProvider.Id or ParelProvider.Id or Streaik.Providers.Jenova.JenovaProvider.Id
        or Streaik.Providers.Softref.SoftrefProvider.Id or UpiviaProvider.Id or TeamDayProvider.Id or WAYSCloudProvider.Id
        or Streaik.Providers.Octen.OctenProvider.Id or HyperresearchProvider.Id or SproutsDataProvider.Id or Streaik.Providers.Nolgia.NolgiaProvider.Id
        or Streaik.Providers.Valyu.ValyuProvider.Id or Streaik.Providers.VLMRun.VLMRunProvider.Id or SpawnlabsProvider.Id or SandBaseProvider.Id
        or Streaik.Providers.Runtype.RuntypeProvider.Id or SundayPyjamasProvider.Id or Streaik.Providers.NaceAI.NaceAIProvider.Id or KiosapiProvider.Id or VibeKitProvider.Id or M8tesProvider.Id;

    private static string? AgentReceiptPrefix(string? provider) => provider switch
    {
        Connect0Provider.Id => "connect0-run-",
        AgencyOSXProvider.Id => AgencyOSXProvider.ReceiptPrefix,
        FoundenProvider.Id => FoundenProvider.ReceiptPrefix,
        Streaik.Providers.HarnessRouter.HarnessRouterProvider.Id => Streaik.Providers.HarnessRouter.HarnessRouterProvider.ReceiptPrefix,
        Streaik.Providers.HCompany.HCompanyProvider.Id => Streaik.Providers.HCompany.HCompanyProvider.ReceiptPrefix,
        EphoProvider.Id => EphoProvider.ReceiptPrefix,
        Streaik.Providers.Runtype.RuntypeProvider.Id => Streaik.Providers.Runtype.RuntypeProvider.ReceiptPrefix,
        AgenProvider.Id => AgenProvider.ReceiptPrefix,
        Agent37Provider.Id => Agent37Provider.ReceiptPrefix,
        KiosapiProvider.Id => KiosapiProvider.ReceiptPrefix,
        VibeKitProvider.Id => VibeKitProvider.ReceiptPrefix,
        M8tesProvider.Id => M8tesProvider.ReceiptPrefix,
        "agentcontainer" => "agentcontainer-",
        "ellipsis" => "ellipsis-create-session-",
        Streaik.Providers.AgentCommons.AgentCommonsProvider.Id => Streaik.Providers.AgentCommons.AgentCommonsProvider.ReceiptPrefix,
        Streaik.Providers.EasyAgent.EasyAgentProvider.Id => Streaik.Providers.EasyAgent.EasyAgentProvider.ReceiptPrefix,
        Streaik.Providers.SippulseAI.SippulseAIProvider.Id => Streaik.Providers.SippulseAI.SippulseAIProvider.ReceiptPrefix,
        Streaik.Providers.Softref.SoftrefProvider.Id => Streaik.Providers.Softref.SoftrefProvider.ReceiptPrefix,
        Streaik.Providers.Ainvented.AinventedProvider.Id => Streaik.Providers.Ainvented.AinventedProvider.ReceiptPrefix,
        AmpersandProvider.Id => AmpersandProvider.ReceiptPrefix,
        AgentSkyProvider.Id => AgentSkyProvider.ReceiptPrefix,
        Streaik.Providers.NaceAI.NaceAIProvider.Id => Streaik.Providers.NaceAI.NaceAIProvider.BrowserReceiptPrefix,
        ParelProvider.Id => ParelProvider.ReceiptPrefix,
        UpiviaProvider.Id => UpiviaProvider.ReceiptPrefix,
        TeamDayProvider.Id => TeamDayProvider.ReceiptPrefix,
        WAYSCloudProvider.Id => WAYSCloudProvider.ReceiptPrefix,
        HyperresearchProvider.Id => HyperresearchProvider.ReceiptPrefix,
        SpawnlabsProvider.Id => SpawnlabsProvider.ReceiptPrefix,
        SandBaseProvider.Id => SandBaseProvider.ReceiptPrefix,
        SproutsDataProvider.Id => SproutsDataProvider.ReceiptPrefix,
        HeyGenProvider.Id => HeyGenProvider.ReceiptPrefix,
        BrowserUseProvider.Id => BrowserUseProvider.ReceiptPrefix,
        PloriProvider.Id => PloriProvider.ReceiptPrefix,
        CodebaseProvider.Id => CodebaseProvider.ReceiptPrefix,
        Streaik.Providers.Octen.OctenProvider.Id => Streaik.Providers.Octen.OctenProvider.AgentReceiptPrefix,
        AgenticWorkforceMERegistration.Id => AgenticWorkforceMERegistration.ReceiptPrefix,
        DustRegistration.Id => DustRegistration.ReceiptPrefix,
        AmpProvider.Id => AmpProvider.ReceiptPrefix,
        EverrunsProvider.Id => EverrunsProvider.ReceiptPrefix,
        PlungeAIProvider.Id => PlungeAIAgents.ReceiptPrefix,
        AuthoricProvider.Id => AuthoricProvider.ReceiptPrefix,
        OmnaraProvider.Id => OmnaraProvider.ReceiptPrefix,
        RushProvider.Id => RushProvider.ReceiptPrefix,
        T0Provider.Id => T0Provider.ReceiptPrefix,
        LatentStackProvider.Id => LatentStackProvider.ReceiptPrefix,
        CloudeCodesProvider.Id => CloudeCodesProvider.ReceiptPrefix,
        RetellAIProvider.Id => RetellAIProvider.ReceiptPrefix,
        SciSpaceProvider.Id => SciSpaceProvider.ReceiptPrefix,
        NaiveProvider.Id => NaiveProvider.ReceiptPrefix,
        MobilerunProvider.Id => MobilerunProvider.ReceiptPrefix,
        SimularProvider.Id => SimularProvider.ReceiptPrefix,
        NimblesiteProvider.Id => NimblesiteProvider.ReceiptPrefix,
        TwiggProvider.Id => TwiggProvider.ReceiptPrefix,
        Streaik.Providers.Cursor.CursorProvider.Id => Streaik.Providers.Cursor.CursorProvider.ReceiptPrefix,
        Streaik.Providers.DevicAI.DevicAIProvider.Id => Streaik.Providers.DevicAI.DevicAIProvider.ReceiptPrefix,
        Streaik.Providers.Buildprint.BuildprintProvider.Id => Streaik.Providers.Buildprint.BuildprintProvider.ReceiptPrefix,
        Streaik.Providers.Nolgia.NolgiaProvider.Id => Streaik.Providers.Nolgia.NolgiaProvider.ReceiptPrefix,
        SundayPyjamasProvider.Id => SundayPyjamasProvider.ReceiptPrefix,
        _ => null
    };

    internal static bool IsPortedSessionReceipt(string? provider, string? name, string? id)
        => id is not null && provider switch
        {
            PloriProvider.Id => name == PloriProvider.SessionTool && id.StartsWith(PloriProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.EasyAgent.EasyAgentProvider.Id => name == Streaik.Providers.EasyAgent.EasyAgentProvider.SessionTool
                && id.StartsWith(Streaik.Providers.EasyAgent.EasyAgentProvider.ReceiptPrefix, StringComparison.Ordinal),
            AmpProvider.Id => name == AmpProvider.SessionTool && id.StartsWith(AmpProvider.ReceiptPrefix, StringComparison.Ordinal),
            EverrunsProvider.Id => name == EverrunsProvider.SessionTool && id.StartsWith(EverrunsProvider.ReceiptPrefix, StringComparison.Ordinal),
            VibeKitProvider.Id => name == VibeKitProvider.TaskTool && id.StartsWith(VibeKitProvider.ReceiptPrefix, StringComparison.Ordinal),
            M8tesProvider.Id => name == M8tesProvider.SessionTool && id.StartsWith(M8tesProvider.ReceiptPrefix, StringComparison.Ordinal),
            AudomeProvider.Id => name == AudomeAgent.SessionTool && id.StartsWith(AudomeAgent.ReceiptPrefix, StringComparison.Ordinal),
            PlungeAIProvider.Id => name == PlungeAIAgents.SessionTool && id.StartsWith(PlungeAIAgents.ReceiptPrefix, StringComparison.Ordinal),
            AuthoricProvider.Id => name == AuthoricProvider.SessionTool && id.StartsWith(AuthoricProvider.ReceiptPrefix, StringComparison.Ordinal),
            OmnaraProvider.Id => name == OmnaraProvider.SessionTool && id.StartsWith(OmnaraProvider.ReceiptPrefix, StringComparison.Ordinal),
            RushProvider.Id => name == RushProvider.SessionTool && id.StartsWith(RushProvider.ReceiptPrefix, StringComparison.Ordinal),
            T0Provider.Id => name == T0Provider.SessionTool && id.StartsWith(T0Provider.ReceiptPrefix, StringComparison.Ordinal),
            LatentStackProvider.Id => name == LatentStackProvider.SessionTool && id.StartsWith(LatentStackProvider.ReceiptPrefix, StringComparison.Ordinal),
            CloudeCodesProvider.Id => name == CloudeCodesProvider.SessionTool && id.StartsWith(CloudeCodesProvider.ReceiptPrefix, StringComparison.Ordinal),
            RetellAIProvider.Id => name == RetellAIProvider.SessionTool && id.StartsWith(RetellAIProvider.ReceiptPrefix, StringComparison.Ordinal),
            SciSpaceProvider.Id => name == SciSpaceProvider.SessionTool && id.StartsWith(SciSpaceProvider.ReceiptPrefix, StringComparison.Ordinal),
            NaiveProvider.Id => name == NaiveProvider.SessionTool && id.StartsWith(NaiveProvider.ReceiptPrefix, StringComparison.Ordinal),
            MobilerunProvider.Id => name == MobilerunProvider.SessionTool && id.StartsWith(MobilerunProvider.ReceiptPrefix, StringComparison.Ordinal),
            SimularProvider.Id => name == SimularProvider.SessionTool && id.StartsWith(SimularProvider.ReceiptPrefix, StringComparison.Ordinal),
            NimblesiteProvider.Id => name == NimblesiteProvider.SessionTool && id.StartsWith(NimblesiteProvider.ReceiptPrefix, StringComparison.Ordinal),
            TwiggProvider.Id => name == TwiggProvider.SessionTool && id.StartsWith(TwiggProvider.ReceiptPrefix, StringComparison.Ordinal),
            FoundenProvider.Id => name == FoundenProvider.ReceiptTool && id.StartsWith(FoundenProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.HarnessRouter.HarnessRouterProvider.Id => name == Streaik.Providers.HarnessRouter.HarnessRouterProvider.SessionTool
                && id.StartsWith(Streaik.Providers.HarnessRouter.HarnessRouterProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.HCompany.HCompanyProvider.Id => name == Streaik.Providers.HCompany.HCompanyProvider.SessionTool
                && id.StartsWith(Streaik.Providers.HCompany.HCompanyProvider.ReceiptPrefix, StringComparison.Ordinal),
            KiosapiProvider.Id => name == KiosapiProvider.ReceiptTool && id.StartsWith(KiosapiProvider.ReceiptPrefix, StringComparison.Ordinal),
            TeamDayProvider.Id => name == TeamDayProvider.SessionTool && id.StartsWith(TeamDayProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.Runtype.RuntypeProvider.Id => name == Streaik.Providers.Runtype.RuntypeProvider.ReceiptTool
                && id.StartsWith(Streaik.Providers.Runtype.RuntypeProvider.ReceiptPrefix, StringComparison.Ordinal),
            WAYSCloudProvider.Id => name == WAYSCloudProvider.SessionTool && id.StartsWith(WAYSCloudProvider.ReceiptPrefix, StringComparison.Ordinal),
            HyperresearchProvider.Id => name == HyperresearchProvider.RunTool && id.StartsWith(HyperresearchProvider.ReceiptPrefix, StringComparison.Ordinal),
            SpawnlabsProvider.Id => name == SpawnlabsProvider.SessionTool && id.StartsWith(SpawnlabsProvider.ReceiptPrefix, StringComparison.Ordinal),
            SandBaseProvider.Id => name == SandBaseProvider.SessionTool && id.StartsWith(SandBaseProvider.ReceiptPrefix, StringComparison.Ordinal),
            SproutsDataProvider.Id => name == SproutsDataProvider.RunTool && id.StartsWith(SproutsDataProvider.ReceiptPrefix, StringComparison.Ordinal),
            SundayPyjamasProvider.Id => name == SundayPyjamasProvider.SessionTool && id.StartsWith(SundayPyjamasProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.NaceAI.NaceAIProvider.Id => name == Streaik.Providers.NaceAI.NaceAIProvider.BrowserTool
                && id.StartsWith(Streaik.Providers.NaceAI.NaceAIProvider.BrowserReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.Nolgia.NolgiaProvider.Id => name == Streaik.Providers.Nolgia.NolgiaProvider.SessionTool
                && id.StartsWith(Streaik.Providers.Nolgia.NolgiaProvider.ReceiptPrefix, StringComparison.Ordinal),
            Streaik.Providers.Octen.OctenProvider.Id => name == Streaik.Providers.Octen.OctenProvider.AgentReceipt
                && id.StartsWith(Streaik.Providers.Octen.OctenProvider.AgentReceiptPrefix, StringComparison.Ordinal),
            _ => false
        };

    private static Dictionary<string, JsonElement>? TakeAgentOptions(Dictionary<string, JsonElement>? properties, string provider)
    {
        var selected = TakeScopedOptions(properties, provider);
        if (provider is WrenAIProvider.Id or ParelProvider.Id or Streaik.Providers.Jenova.JenovaProvider.Id or UpiviaProvider.Id or OctagonProvider.Id or Streaik.Providers.Nolgia.NolgiaProvider.Id or MireyeProvider.Id or Streaik.Providers.NaceAI.NaceAIProvider.Id or KiosapiProvider.Id or FoundenProvider.Id or Streaik.Providers.HCompany.HCompanyProvider.Id
            or Streaik.Providers.HarnessRouter.HarnessRouterProvider.Id or M8tesProvider.Id
            && properties?.Remove("providerMetadata", out var replay) == true)
        {
            if (replay.ValueKind != JsonValueKind.Object) throw new ContractException("providerMetadata must be an object.");
            if (replay.TryGetProperty(provider, out var nativeReplay))
                (selected ??= new())["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [provider] = nativeReplay });
        }
        if (properties?.Remove("providerOptions", out var envelope) == true)
        {
            if (envelope.ValueKind != JsonValueKind.Object) throw new ContractException("providerOptions must be an object.");
            if (envelope.TryGetProperty(provider, out var native))
                (selected ??= new())["providerOptions"] = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [provider] = native });
        }
        return selected;
    }

    internal static bool HostedAgentResponse(string? provider)
        => provider is "allternit" or "amnt" or AgDevProvider.Id or Streaik.Providers.TigerCity.TigerCityProvider.Id or TinyFishProvider.Id
            or Streaik.Providers.Tavily.TavilyProvider.Id or ClicheFactoryProvider.Id || PortedAgent(provider);

    private static (string Provider, string Tool)? ProtectedAgentSession(string? prefix) => prefix switch
    {
        AmpProvider.ReceiptPrefix => (AmpProvider.Id, AmpProvider.SessionTool),
        Streaik.Providers.HarnessRouter.HarnessRouterProvider.ReceiptPrefix => (Streaik.Providers.HarnessRouter.HarnessRouterProvider.Id,
            Streaik.Providers.HarnessRouter.HarnessRouterProvider.SessionTool),
        EverrunsProvider.ReceiptPrefix => (EverrunsProvider.Id, EverrunsProvider.SessionTool),
        VibeKitProvider.ReceiptPrefix => (VibeKitProvider.Id, VibeKitProvider.TaskTool),
        M8tesProvider.ReceiptPrefix => (M8tesProvider.Id, M8tesProvider.SessionTool),
        AudomeAgent.ReceiptPrefix => (AudomeProvider.Id, AudomeAgent.SessionTool),
        PlungeAIAgents.ReceiptPrefix => (PlungeAIProvider.Id, PlungeAIAgents.SessionTool),
        Streaik.Providers.EasyAgent.EasyAgentProvider.ReceiptPrefix => (Streaik.Providers.EasyAgent.EasyAgentProvider.Id, Streaik.Providers.EasyAgent.EasyAgentProvider.SessionTool),
        AuthoricProvider.ReceiptPrefix => (AuthoricProvider.Id, AuthoricProvider.SessionTool),
        OmnaraProvider.ReceiptPrefix => (OmnaraProvider.Id, OmnaraProvider.SessionTool),
        RushProvider.ReceiptPrefix => (RushProvider.Id, RushProvider.SessionTool),
        T0Provider.ReceiptPrefix => (T0Provider.Id, T0Provider.SessionTool),
        LatentStackProvider.ReceiptPrefix => (LatentStackProvider.Id, LatentStackProvider.SessionTool),
        CloudeCodesProvider.ReceiptPrefix => (CloudeCodesProvider.Id, CloudeCodesProvider.SessionTool),
        RetellAIProvider.ReceiptPrefix => (RetellAIProvider.Id, RetellAIProvider.SessionTool),
        SciSpaceProvider.ReceiptPrefix => (SciSpaceProvider.Id, SciSpaceProvider.SessionTool),
        NaiveProvider.ReceiptPrefix => (NaiveProvider.Id, NaiveProvider.SessionTool),
        MobilerunProvider.ReceiptPrefix => (MobilerunProvider.Id, MobilerunProvider.SessionTool),
        SimularProvider.ReceiptPrefix => (SimularProvider.Id, SimularProvider.SessionTool),
        NimblesiteProvider.ReceiptPrefix => (NimblesiteProvider.Id, NimblesiteProvider.SessionTool),
        TwiggProvider.ReceiptPrefix => (TwiggProvider.Id, TwiggProvider.SessionTool),
        _ => null
    };

    private static string? SessionApprovalNotice(string? provider) => provider switch
    {
        AmpProvider.Id => AmpProvider.ApprovalNotice,
        EverrunsProvider.Id => EverrunsProvider.ApprovalNotice,
        OmnaraProvider.Id => "Omnara is waiting for tool approval. Continue this session using /v1/responses or /api/chat.",
        PlungeAIProvider.Id => PlungeAIAgents.ApprovalNotice,
        LatentStackProvider.Id => LatentStackProvider.ApprovalNotice,
        NaiveProvider.Id => "Naive is waiting for tool approval. Use Responses or API Chat to decide the pending call.",
        MobilerunProvider.Id => "Mobilerun is waiting for approval. Use Responses or API Chat to decide the pending call.",
        SimularProvider.Id => "Simular is waiting for approval. Use Responses or API Chat to decide the pending call.",
        M8tesProvider.Id => "M8tes is waiting for approval. Use Responses or API Chat to decide the pending call.",
        _ => null
    };

    private static ResponseRequest ToResponses(MessagesRequest request, bool agent = false, string? receiptPrefix = null, bool agentFiles = false,
        bool groupUserText = false, bool vlmFiles = false, bool dowseFiles = false, bool webUrls = false, bool structuredOutput = false, bool documentFiles = false)
    {
        if (request.StopSequences?.Count > 0 || request.TopK is not null
            || request.Container is not null || request.CacheControl is not null || request.InferenceGeo is not null || request.Speed is not null
            || request.ContextManagement is not null || request.Compaction is not null || request.Diagnostics is not null
            || request.ServiceTier is not null || request.Metadata is not null || request.AdditionalProperties?.Count > 0)
            throw new ContractException("This Messages option has no Responses translation.");
        var input = new List<ResponseInputItem>();
        foreach (var message in request.Messages)
        {
            var role = message.Role switch { "user" => ResponseRole.User, "assistant" => ResponseRole.Assistant,
                _ => throw new ContractException("Unsupported Messages role.") };
            if (message.AdditionalProperties?.Count > 0) throw new ContractException("This Messages turn has no Responses translation.");
            if (message.Content.Text is { } text) input.Add(ResponseTextMessage(role, text));
            else if (message.Content.Blocks is { } blocks)
            {
                if (receiptPrefix == TwiggProvider.ReceiptPrefix && role == ResponseRole.User)
                {
                    var parts = new List<ResponseContentPart>();
                    foreach (var block in blocks)
                    {
                        if (block is { Type: "tool_result", ToolUseId: { } callId, Content: { } result })
                        {
                            Flush();
                            input.Add(new ResponseFunctionCallOutputItem { CallId = callId, Output = result.Text ?? "",
                                StructuredOutput = result.Blocks is { } output ? JsonSerializer.SerializeToElement(
                                    output.Select(TwiggInput).ToArray(), ResponseJson.Default) : null,
                                Status = block.IsError == true ? "failed" : null });
                        }
                        else parts.Add(TwiggInput(block));
                    }
                    Flush();
                    continue;

                    void Flush()
                    {
                        if (parts.Count == 0) return;
                        input.Add(new ResponseInputMessage { Role = role, Content = new ResponseMessageContent(parts.ToArray()) });
                        parts.Clear();
                    }
                }
                if (agentFiles && role == ResponseRole.User)
                {
                    var parts = blocks.Select<MessageContentBlock, ResponseContentPart>(block => block switch
                    {
                        { Type: "text", CacheControl: null, AdditionalProperties: null, Citations: null or { Count: 0 } } => new InputTextPart(block.Text ?? ""),
                        { Type: "image", CacheControl: null, AdditionalProperties: null, Source: { Type: "base64", Data: { Length: > 0 } image } imageSource }
                            when receiptPrefix is Streaik.Providers.EasyAgent.EasyAgentProvider.ReceiptPrefix or RushProvider.ReceiptPrefix or Streaik.Providers.HCompany.HCompanyProvider.ReceiptPrefix => new InputImagePart
                            { ImageUrl = image.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? image : $"data:{imageSource.MediaType};base64,{image}" },
                        { Type: "image", CacheControl: null, AdditionalProperties: null, Source: { Type: "url", Url: { Length: > 0 } imageUrl } }
                            when receiptPrefix == Streaik.Providers.EasyAgent.EasyAgentProvider.ReceiptPrefix => new InputImagePart { ImageUrl = imageUrl },
                        _ when IsAudioDocument(block) => ResponseAudio(block.Source!),
                        { Type: "document" or "image", CacheControl: null, AdditionalProperties: null, Source: { Type: "base64", Data: { Length: > 0 } data } source }
                            when documentFiles || vlmFiles || dowseFiles && block.Type == "document" || receiptPrefix is Agent37Provider.ReceiptPrefix or AgentSkyProvider.ReceiptPrefix or BrowserUseProvider.ReceiptPrefix or "agentcontainer-" or "ellipsis-create-session-" or Streaik.Providers.NaceAI.NaceAIProvider.BrowserReceiptPrefix or EverrunsProvider.ReceiptPrefix or SciSpaceProvider.ReceiptPrefix or RushProvider.ReceiptPrefix => new InputFilePart { Filename = block.Title,
                                FileData = !data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && source.MediaType is { Length: > 0 } mime
                                    ? $"data:{mime};base64,{data}" : data },
                        { Type: "document" or "image", CacheControl: null, AdditionalProperties: null, Source: { Type: "url", Url: { Length: > 0 } url } }
                            when webUrls || vlmFiles || dowseFiles && block.Type == "document" || receiptPrefix is AgentSkyProvider.ReceiptPrefix or "agentcontainer-" or Streaik.Providers.NaceAI.NaceAIProvider.BrowserReceiptPrefix or EverrunsProvider.ReceiptPrefix or SciSpaceProvider.ReceiptPrefix or RushProvider.ReceiptPrefix => block.Type == "image" ? new InputImagePart { ImageUrl = url }
                                : new InputFilePart { FileUrl = url, Filename = block.Title },
                        { Type: "document", Source: { Type: "file", FileId: { Length: > 0 } id } } when vlmFiles || receiptPrefix == RushProvider.ReceiptPrefix => new InputFilePart { FileId = id },
                        { Type: "document" or "image", Title: { Length: > 0 } title, CacheControl: null, AdditionalProperties: null,
                            Source: { Type: "base64", Data: { Length: > 0 } data } } => new InputFilePart { FileData = data, Filename = title },
                        _ => throw new ContractException(receiptPrefix == Agent37Provider.ReceiptPrefix
                            ? "Agent37 accepts text and inline base64 attachments." : "This agent accepts text and named inline files.", 422)
                    }).ToList();
                    input.Add(new ResponseInputMessage { Role = role, Content = new ResponseMessageContent(parts) });
                    continue;
                }
                if ((groupUserText || receiptPrefix is (AgencyOSXProvider.ReceiptPrefix or FoundenProvider.ReceiptPrefix or EphoProvider.ReceiptPrefix or AgenProvider.ReceiptPrefix or ParelProvider.ReceiptPrefix
                    or Streaik.Providers.Softref.SoftrefProvider.ReceiptPrefix or UpiviaProvider.ReceiptPrefix or HyperresearchProvider.ReceiptPrefix
                    or SpawnlabsProvider.ReceiptPrefix or SandBaseProvider.ReceiptPrefix
                    or SproutsDataProvider.ReceiptPrefix or PloriProvider.ReceiptPrefix or Streaik.Providers.Nolgia.NolgiaProvider.ReceiptPrefix or AmpProvider.ReceiptPrefix or OmnaraProvider.ReceiptPrefix or EverrunsProvider.ReceiptPrefix or T0Provider.ReceiptPrefix
                    or AuthoricProvider.ReceiptPrefix or LatentStackProvider.ReceiptPrefix or CloudeCodesProvider.ReceiptPrefix or RetellAIProvider.ReceiptPrefix or NimblesiteProvider.ReceiptPrefix)) && role == ResponseRole.User
                    && blocks.Count > 0 && blocks.All(b => b is { Type: "text", CacheControl: null, AdditionalProperties: null, Citations: null or { Count: 0 } }))
                {
                    input.Add(ResponseTextMessage(role, string.Join('\n', blocks.Select(b => b.Text))));
                    continue;
                }
                List<ResponseContentPart>? audioTurn = role == ResponseRole.User && blocks.Any(IsAudioDocument) ? [] : null;
                foreach (var block in blocks)
                {
                    if (role == ResponseRole.Assistant && (block.Type is "thinking" or "redacted_thinking")) continue;
                    if (receiptPrefix is not null && role == ResponseRole.Assistant && block is
                        { Type: "mcp_tool_result", ToolUseId: { } receipt, Content.Text: { } result, IsError: not true }
                        && receipt.StartsWith(receiptPrefix, StringComparison.Ordinal))
                    {
                        if (ProtectedAgentSession(receiptPrefix) is { } session)
                        {
                            input.Add(new ResponseMcpCallItem { Id = receipt, Name = session.Tool,
                                ServerLabel = session.Provider, Status = "completed", Arguments = "{}", Output = JsonSerializer.Deserialize<JsonElement>(result) });
                        }
                        else input.Add(new ResponseFunctionCallOutputItem { CallId = receipt, Output = result });
                        continue;
                    }
                    if (agent && role == ResponseRole.Assistant && block.Type is "mcp_tool_use" or "mcp_tool_result") continue;
                    if (receiptPrefix == TwiggProvider.ReceiptPrefix && role == ResponseRole.Assistant) continue;
                    if (receiptPrefix == SciSpaceProvider.ReceiptPrefix && role == ResponseRole.Assistant && block.Type == "text") continue;
                    if (block.CacheControl is not null || block.AdditionalProperties?.Count > 0)
                        throw new ContractException("This Messages block has no Responses translation.");
                    if (audioTurn is not null)
                    {
                        if (IsAudioDocument(block)) { audioTurn.Add(ResponseAudio(block.Source!)); continue; }
                        if (block is { Type: "text", Citations: null or { Count: 0 } })
                        { audioTurn.Add(new InputTextPart(block.Text ?? "")); continue; }
                        FlushAudioTurn();
                    }
                    input.Add(block switch
                    {
                        { Type: "text", Citations: null or { Count: 0 } } => ResponseTextMessage(role, block.Text ?? ""),
                        { Type: "tool_use", Id: { } id, Name: { } name } when role == ResponseRole.Assistant => new ResponseFunctionCallItem
                            { CallId = id, Name = name, Arguments = block.Input?.GetRawText() ?? "{}" },
                        { Type: "tool_result", ToolUseId: { } id, Content.Text: { } output }
                            when role == ResponseRole.User && receiptPrefix == NimblesiteProvider.ReceiptPrefix =>
                            NimblesiteToolResult(id, output, block.IsError == true),
                        { Type: "tool_result", ToolUseId: { } id, Content.Text: { } output, IsError: not true } when role == ResponseRole.User =>
                            new ResponseFunctionCallOutputItem { CallId = id, Output = output },
                        { Type: "tool_result", ToolUseId: { } id, Content.Text: { } output, IsError: true }
                            when role == ResponseRole.User && receiptPrefix == AmpersandProvider.ReceiptPrefix =>
                            new ResponseFunctionCallOutputItem { CallId = id, Output = output, Status = "failed" },
                        _ => throw new ContractException("Only text and client function history can be translated to Responses.")
                    });
                }
                FlushAudioTurn();

                void FlushAudioTurn()
                {
                    if (audioTurn is not { Count: > 0 }) return;
                    input.Add(new ResponseInputMessage { Role = role, Content = new ResponseMessageContent(audioTurn) });
                    audioTurn.Clear();
                }
            }
            else throw new ContractException("Unsupported Messages content.");
        }
        var instructions = request.System?.Text;
        if (request.System?.Blocks is { } system)
            instructions = string.Join('\n', system.Select(b => b is { Type: "text", CacheControl: null, AdditionalProperties: null }
                ? b.Text : throw new ContractException("Unsupported Messages system content.")));
        var native = new ResponseRequest { Model = request.Model, Store = false, Input = new ResponseInput(input), Instructions = instructions,
            Stream = request.Stream, MaxOutputTokens = request.MaxTokens, Temperature = request.Temperature, TopP = request.TopP };
        if (structuredOutput && request.OutputConfig?.Format is { Type: "json_schema" } format
            && (receiptPrefix == TwiggProvider.ReceiptPrefix || request.Thinking is null && request.OutputConfig is { Effort: null, AdditionalProperties: null or { Count: 0 } }))
            native.Text = new { format };
        if ((native.Text is null || receiptPrefix == TwiggProvider.ReceiptPrefix) && ReasoningBridge.FromMessages(request) is { } effort)
            native.Reasoning = new Reasoning { Effort = effort };
        if (request.ToolChoice?.Type != "none" || receiptPrefix == TwiggProvider.ReceiptPrefix) native.Tools = request.Tools?.Select(tool =>
        {
            if (tool.Type is not (null or "custom") || tool.Name is null || tool.InputSchema is null || tool.CacheControl is not null
                || tool.AllowedCallers is not null || tool.InputExamples is not null || tool.AdditionalProperties?.Count > 0)
                throw new ContractException("Only client function tools can be translated to Responses.");
            return ResponseFunction(tool.Name, tool.Description, tool.InputSchema, tool.Strict, tool.DeferLoading,
                omitDefaultStrict: receiptPrefix == TwiggProvider.ReceiptPrefix);
        }).ToList();
        if (request.ToolChoice is { } choice)
        {
            native.ToolChoice = choice.Type switch { "none" => "none", "auto" => "auto", "any" => "required",
                "tool" => new { type = "function", name = choice.Name }, _ => throw new ContractException("Unsupported Messages tool_choice.") };
            if (choice.DisableParallelToolUse.HasValue) native.ParallelToolCalls = !choice.DisableParallelToolUse.Value;
        }
        return native;
    }

    private static bool IsAudioDocument(MessageContentBlock block) => block is
        { Type: "document", CacheControl: null, AdditionalProperties: null or { Count: 0 }, Citations: null or { Count: 0 },
            Source: { Type: "base64", MediaType: { } mime, Data.Length: > 0, AdditionalProperties: null or { Count: 0 } } }
        && ChatAttachments.IsAudio(mime);

    private static ResponseContentPart TwiggInput(MessageContentBlock block) => block switch
    {
        { Type: "text" } => new InputTextPart(block.Text ?? ""),
        { Type: "image" or "document", Source: { Type: "base64", Data: { Length: > 0 } data } source } => new InputFilePart
        {
            Filename = block.Title, FileData = !data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && source.MediaType is { Length: > 0 } mime
                ? $"data:{mime};base64,{data}" : data
        },
        _ => throw new ContractException("Twigg accepts text and inline media.", 422)
    };

    private static InputAudioPart ResponseAudio(MessageSource source) =>
        new() { AudioUrl = $"data:{source.MediaType};base64,{source.Data}" };

    internal static ResponseInputMessage ResponseTextMessage(ResponseRole role, string text) => new()
    { Role = role, Content = new ResponseMessageContent([role == ResponseRole.Assistant ? new OutputTextPart(text) : new InputTextPart(text)]) };

    internal static ResponseToolDefinition ResponseFunction(string name, string? description, JsonElement? schema, bool? strict = null,
        bool? deferLoading = null, bool omitDefaultStrict = false)
    {
        var fields = new Dictionary<string, JsonElement> { ["name"] = JsonSerializer.SerializeToElement(name),
            ["parameters"] = schema ?? JsonSerializer.SerializeToElement(new { type = "object" }) };
        if (strict is not null || !omitDefaultStrict) fields["strict"] = JsonSerializer.SerializeToElement(strict ?? false);
        if (description is not null) fields["description"] = JsonSerializer.SerializeToElement(description);
        if (deferLoading is { } deferred) fields["defer_loading"] = JsonSerializer.SerializeToElement(deferred);
        return new ResponseToolDefinition { Type = "function", Extra = fields };
    }

    private static ResponseFunctionCallOutputItem NimblesiteToolResult(string id, string output, bool failed)
    {
        JsonElement? structured = null;
        if (output.TrimStart().StartsWith('{') || output.TrimStart().StartsWith('['))
        {
            try { structured = JsonSerializer.Deserialize<JsonElement>(output); }
            catch (JsonException) { }
        }
        return new() { CallId = id, Output = output, StructuredOutput = structured, Status = failed ? "failed" : null };
    }

    private static MessagesResponse ToMessages(ResponseResult result, bool agent = false, bool showAgentTools = false, string? approvalNotice = null, bool scispace = false)
    {
        if (!scispace && (result.Status is "failed" or "cancelled" || result.Error is not null))
            throw new UpstreamStreamException(result.Error?.Message);
        var content = new List<MessageContentBlock>();
        foreach (var item in result.OutputItems)
        {
            switch (item)
            {
                case ResponseInputMessage message:
                    if (message.Content.Text is { } value) content.Add(new MessageContentBlock { Type = "text", Text = value });
                    foreach (var part in message.Content.Parts ?? [])
                        content.Add(part is OutputTextPart text ? new MessageContentBlock { Type = "text", Text = text.Text,
                            Citations = scispace ? text.Annotations?.Select(annotation => SciSpaceOutput.MessageCitation(JsonSerializer.SerializeToElement(annotation))).ToList()
                                : text.Annotations is { Length: > 0 } ? text.Annotations.Select(annotation => UrlMessageCitation(JsonSerializer.SerializeToElement(annotation))).OfType<MessageCitation>().ToList() : null }
                            : part is RefusalContentPart refusal ? new MessageContentBlock { Type = "text", Text = refusal.Refusal }
                            : throw new IOException("This Responses content cannot be represented as Messages."));
                    break;
                case ResponseFunctionCallItem function:
                    content.Add(new MessageContentBlock { Type = "tool_use", Id = function.CallId, Name = function.Name,
                        Input = MessagesHistory.ParseArguments(function.Arguments) }); break;
                case ResponseReasoningItem reasoning:
                    foreach (var part in reasoning.Summary.Where(part => part.Type == "summary_text" && !string.IsNullOrEmpty(part.Text)))
                        content.Add(new() { Type = "thinking", Thinking = part.Text, Signature = "" });
                    break;
                case ResponseMcpCallItem call when agent:
                    if (showAgentTools) content.AddRange(AgentToolBlocks(call));
                    break;
                case ResponseMcpApprovalRequestItem when approvalNotice is not null:
                    if (!content.Any(block => block.Text == approvalNotice)) content.Add(new() { Type = "text", Text = approvalNotice });
                    break;
                default: throw new IOException("This Responses output cannot be represented as Messages.");
            }
        }
        return new MessagesResponse { Id = result.Id, Model = result.Model, Type = "message", Role = "assistant", Content = content,
            StopReason = MessageStop(result, content.Any(x => x.Type == "tool_use")), Usage = MessageUsage(result.NormalizedUsage),
            Metadata = GatewayPricing.CostMetadata(GatewayPricing.Cost(result)) };
    }

    private static bool AwaitingInput(JsonElement metadata, string provider)
        => metadata.TryGetProperty(provider, out var native) && native.ValueKind == JsonValueKind.Object
            && native.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "input_required";

    private static string MessageStop(ResponseResult result, bool tools)
        => result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } native
            && native.TryGetProperty(TwiggProvider.Id, out var twigg) && MediaHttp.String(twigg, "stop_reason") is { } stop
            ? stop switch { "max_tokens" => "max_tokens", "tool_use" => "tool_use", "refusal" => "refusal", "aborted" => "pause_turn", "stop_sequence" => "stop_sequence", _ => "end_turn" }
            : SciSpaceOutput.Status(result) is "cancelled" or "failed" ? "pause_turn"
            : result.Status == "incomplete" && result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } metadata
            && (metadata.TryGetProperty(AmpProvider.Id, out var amp) && MediaHttp.String(amp, "status") == "tool_approval"
                || metadata.TryGetProperty(OmnaraProvider.Id, out var omnara) && MediaHttp.String(omnara, "status") is "tool_approval" or "user_input"
                || metadata.TryGetProperty(EverrunsProvider.Id, out var everruns) && MediaHttp.String(everruns, "status") is "tool_approval" or "user_input" or "requires_action"
                || metadata.TryGetProperty(LatentStackProvider.Id, out var latent) && MediaHttp.String(latent, "status") == "tool_approval"
                || metadata.TryGetProperty(PlungeAIProvider.Id, out var plunge) && MediaHttp.String(plunge, "status") is "needs_approval" or "needs_input"
                || metadata.TryGetProperty(M8tesProvider.Id, out var m8tes) && MediaHttp.String(m8tes, "status") is "paused" or "awaiting_approval"
                || metadata.TryGetProperty(AuthoricProvider.Id, out var authoric) && MediaHttp.String(authoric, "status") is "pending_approval" or "awaiting_approval" or "budget_paused" or "paused" or "running" or "waiting"
                || metadata.TryGetProperty(RushProvider.Id, out var rush) && MediaHttp.String(rush, "status") is not ("cancelled" or "interrupted"))
                ? (tools ? "tool_use" : "pause_turn")
            : result.Status == "incomplete" && result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } canceled
                && (canceled.TryGetProperty(AuthoricProvider.Id, out _) || canceled.TryGetProperty(RushProvider.Id, out _)) ? "end_turn"
            : result.Status == "incomplete" && result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } providerMetadata
            && (AwaitingInput(providerMetadata, CamelAIProvider.Id) || AwaitingInput(providerMetadata, WrenAIProvider.Id) || AwaitingInput(providerMetadata, UpiviaProvider.Id)
                || providerMetadata.TryGetProperty(PloriProvider.Id, out var plori) && MediaHttp.Property(plori, "pending").ValueKind == JsonValueKind.True) ? "pause_turn"
            : result.Status == "incomplete" ? (result.IncompleteDetails is { ValueKind: JsonValueKind.Object } details
            && details.TryGetProperty("reason", out var reason) && reason.GetString() == "content_filter" ? "refusal" : "max_tokens")
            : tools ? "tool_use" : "end_turn";

    internal static bool UpiviaAwaitingInput(ResponseResult result) => result.Status == "incomplete"
        && result.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } metadata
        && AwaitingInput(metadata, UpiviaProvider.Id);

    private static MessagesUsage MessageUsage(ResponseUsage? usage) => new()
    { InputTokens = usage?.InputTokens is { } input ? input - (usage.InputTokensDetails?.CachedTokens ?? 0) - (usage.InputTokensDetails?.CacheWriteTokens ?? 0) : null,
      OutputTokens = usage?.OutputTokens, CacheReadInputTokens = usage?.InputTokensDetails?.CachedTokens,
      CacheCreationInputTokens = usage?.InputTokensDetails?.CacheWriteTokens,
      OutputTokensDetails = usage?.OutputTokensDetails?.ReasoningTokens is { } reasoning ? new() { ThinkingTokens = reasoning } : null };

    private static Dictionary<string, JsonElement>? ResponseBridgeMetadata(ResponseResult response, string? provider, bool includeDownloads = false)
    {
        // Messages has no total_tokens field; keep the upstream total in the provider-scoped usage.
        var includeUsage = provider is "mixlayer" or SpaceXSIProvider.Id or TrustedRouterProvider.Id or HatzAIProvider.Id;
        var metadata = GatewayPricing.CostMetadata(GatewayPricing.Cost(response) ?? (includeUsage || provider == Streaik.Providers.Tako.TakoProvider.Id
            ? GatewayPricing.Reported(provider!, response.Usage) : null));
        if ((HostedAgentResponse(provider) || IsWebTaskProvider(provider) || provider is Streaik.Providers.Synexa.SynexaProvider.Id or OctagonProvider.Id or DowseProvider.Id or ClicheFactoryProvider.Id)
            && response.AdditionalProperties?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } scoped
            && scoped.TryGetProperty(provider!, out var raw))
        {
            if (includeDownloads && raw.ValueKind == JsonValueKind.Object)
            {
                var downloads = response.OutputItems.OfType<ResponseMcpCallItem>().Where(item => item.ServerLabel == provider
                    && (item.Name == GatewayFileArtifacts.ToolName || provider == SciSpaceProvider.Id && item.Name == SciSpaceProvider.ArtifactTool)
                    && item.Output is not null).Cast<ResponseInputItem>().ToArray();
                if (downloads.Length != 0)
                {
                    var fields = raw.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                    fields["downloads"] = JsonSerializer.SerializeToElement(downloads, ResponseJson.Default);
                    raw = JsonSerializer.SerializeToElement(fields);
                }
            }
            if (provider is RushProvider.Id or M8tesProvider.Id && includeDownloads && raw.ValueKind == JsonValueKind.Object)
            {
                var sessionTool = provider == M8tesProvider.Id ? M8tesProvider.SessionTool : RushProvider.SessionTool;
                var activities = response.OutputItems.OfType<ResponseMcpCallItem>().Where(item => item.ServerLabel == provider
                    && item.Name != sessionTool).Cast<ResponseInputItem>().ToArray();
                if (activities.Length != 0)
                {
                    var fields = raw.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                    fields["activities"] = JsonSerializer.SerializeToElement(activities, ResponseJson.Default);
                    raw = JsonSerializer.SerializeToElement(fields);
                }
            }
            (metadata ??= [])[provider!] = raw;
            return metadata;
        }
        if (provider is not null && (response.AdditionalProperties?.Count > 0 || response.Metadata?.Count > 0 || includeUsage && response.Usage is not null))
            (metadata ??= [])[provider] = includeUsage
                ? JsonSerializer.SerializeToElement(new { extensions = response.AdditionalProperties, metadata = response.Metadata, usage = response.Usage })
                : JsonSerializer.SerializeToElement(new { extensions = response.AdditionalProperties, metadata = response.Metadata });
        return metadata;
    }

    private static MessageCitation? UrlMessageCitation(JsonElement annotation)
    {
        if (!ChatAttachments.IsLink(MediaHttp.String(annotation, "url"))) return null;
        var raw = MediaHttp.Property(annotation, "raw");
        return new() { Type = "web_search_result_location", Url = MediaHttp.String(annotation, "url"), Title = MediaHttp.String(annotation, "title"),
            CitedText = MediaHttp.String(raw, "quote") ?? MediaHttp.String(raw, "text") ?? MediaHttp.String(raw, "snippet") ?? "",
            AdditionalProperties = new() { ["raw"] = annotation } };
    }

    internal static IEnumerable<MessageContentBlock> AgentToolBlocks(ResponseMcpCallItem call)
    {
        yield return new() { Type = "mcp_tool_use", Id = call.Id, Name = call.Name, ServerName = call.ServerLabel,
            Input = MessagesHistory.ParseArguments(call.Arguments ?? "{}") };
        if ((call.Error ?? call.Output) is { } value)
            yield return new() { Type = "mcp_tool_result", ToolUseId = call.Id, IsError = call.Error is not null,
                Content = new MessagesContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()),
                AdditionalProperties = call.AdditionalProperties };
    }

    private static async IAsyncEnumerable<MessageStreamPart> MessageUpdates(IAsyncEnumerable<ResponseStreamPart> source, string? provider = null,
        bool showAgentTools = false, bool includeDownloads = false)
    {
        var blocks = new Dictionary<(string Item, int Content), int>();
        var closed = new HashSet<int>();
        var sentAnnotations = new HashSet<(int Block, int Annotation)>();
        var argumentDeltas = new HashSet<int>();
        var summaries = new Dictionary<(string Item, int Summary), int>();
        var toolCalls = false;
        var started = false;
        var projected = 0;
        int NextIndex() => blocks.Count + summaries.Count + projected;
        const int tool = -1;
        MessageStreamPart Start(int i, MessageContentBlock block) => new() { Type = "content_block_start", Index = i, ContentBlock = block };
        MessageStreamPart Delta(int i, MessageStreamDelta delta) => new() { Type = "content_block_delta", Index = i, Delta = delta };
        MessageStreamPart End(int i) => new() { Type = "content_block_stop", Index = i };
        MessageStreamPart? Citation(int block, int index, JsonElement raw)
        {
            if (closed.Contains(block) || sentAnnotations.Contains((block, index))) return null;
            var citation = provider == SciSpaceProvider.Id ? SciSpaceOutput.MessageCitation(raw) : UrlMessageCitation(raw);
            if (citation is null) return null;
            sentAnnotations.Add((block, index));
            return Delta(block, new() { Type = "citations_delta", Citation = citation });
        }
        await foreach (var ev in source)
        {
            switch (ev)
            {
                case ResponseCreated evt when !started:
                    started = true;
                    yield return new MessageStreamPart { Type = "message_start", Message = new MessagesResponse
                    { Id = evt.Response.Id, Role = "assistant", Type = "message", Usage = MessageUsage(evt.Response.NormalizedUsage) } };
                    break;
                case ResponseInProgress progress when provider is SciSpaceProvider.Id or NaiveProvider.Id or MobilerunProvider.Id or SimularProvider.Id or DowseProvider.Id or WebCrawlerAPIProvider.Id or TinyFishProvider.Id or VibeKitProvider.Id && progress.Response is { } current:
                    yield return new MessageStreamPart { Type = "message_delta", Delta = new(), Metadata = ResponseBridgeMetadata(current, provider) };
                    break;
                case ResponseOutputItemAdded { Item: { Type: "function_call", Id: { } id } item }:
                    var functionIndex = NextIndex();
                    blocks.Add((id, tool), functionIndex);
                    toolCalls = true;
                    yield return Start(functionIndex, new MessageContentBlock { Type = "tool_use", Id = item.CallId, Name = item.Name,
                        Input = JsonSerializer.SerializeToElement(new { }) }); break;
                case ResponseOutputItemAdded { Item.Type: "mcp_call" } when HostedAgentResponse(provider): break;
                case ResponseOutputItemAdded { Item.Type: "mcp_approval_request" } or ResponseOutputItemDone { Item.Type: "mcp_approval_request" }
                    when SessionApprovalNotice(provider) is not null: break;
                case ResponseOutputItemDone { Item: { Type: "mcp_call" } agentItem }
                    when HostedAgentResponse(provider) && (showAgentTools || ProtectedAgentSession(AgentReceiptPrefix(provider)) is not null):
                    var agentCall = JsonSerializer.SerializeToElement(agentItem, ResponseJson.Default).Deserialize<ResponseInputItem>(ResponseJson.Default) as ResponseMcpCallItem
                        ?? throw new IOException("Invalid provider-executed agent tool event.");
                    if (!showAgentTools && !IsPortedSessionReceipt(provider, agentCall.Name, agentCall.Id)) break;
                    foreach (var block in AgentToolBlocks(agentCall))
                    {
                        var i = NextIndex();
                        projected++;
                        yield return Start(i, block);
                        yield return End(i);
                    }
                    break;
                case ResponseOutputItemAdded { Item.Type: not ("message" or "reasoning") }:
                    throw new IOException("Unsupported Responses output item for Messages.");
                case ResponseReasoningSummaryTextDelta thought when !string.IsNullOrEmpty(thought.Delta):
                    var summaryKey = (thought.ItemId, thought.SummaryIndex);
                    if (!summaries.TryGetValue(summaryKey, out var summary))
                    {
                        summary = NextIndex();
                        summaries.Add(summaryKey, summary);
                        yield return Start(summary, new() { Type = "thinking", Thinking = "", Signature = "" });
                    }
                    yield return Delta(summary, new() { Type = "thinking_delta", Thinking = thought.Delta }); break;
                case ResponseReasoningSummaryTextDone thought:
                    var doneKey = (thought.ItemId, thought.SummaryIndex);
                    if (!summaries.TryGetValue(doneKey, out var doneSummary) && !string.IsNullOrEmpty(thought.Text))
                    {
                        doneSummary = NextIndex();
                        summaries.Add(doneKey, doneSummary);
                        yield return Start(doneSummary, new() { Type = "thinking", Thinking = thought.Text, Signature = "" });
                    }
                    if (summaries.ContainsKey(doneKey) && closed.Add(doneSummary)) yield return End(doneSummary);
                    break;
                case ResponseContentPartAdded { Part.Type: "output_text" or "refusal" } evt:
                    var textIndex = NextIndex();
                    if (blocks.TryAdd((evt.ItemId, evt.ContentIndex), textIndex))
                        yield return Start(textIndex, new MessageContentBlock { Type = "text", Text = evt.Part.Text ?? "" });
                    break;
                case ResponseOutputTextDelta evt:
                    var key = (evt.ItemId, evt.ContentIndex);
                    if (!blocks.TryGetValue(key, out var index))
                    {
                        index = NextIndex(); blocks.Add(key, index);
                        yield return Start(index, new MessageContentBlock { Type = "text", Text = "" });
                    }
                    yield return Delta(index, new MessageStreamDelta { Type = "text_delta", Text = evt.Delta }); break;
                case ResponseRefusalDelta evt when blocks.TryGetValue((evt.ItemId, evt.ContentIndex), out var i):
                    yield return Delta(i, new MessageStreamDelta { Type = "text_delta", Text = evt.Delta }); break;
                case ResponseFunctionCallArgumentsDelta evt when blocks.TryGetValue((evt.ItemId, tool), out var i):
                    argumentDeltas.Add(i);
                    yield return Delta(i, new MessageStreamDelta { Type = "input_json_delta", PartialJson = evt.Delta }); break;
                case ResponseFunctionCallArgumentsDone evt when blocks.TryGetValue((evt.ItemId, tool), out var i) && argumentDeltas.Add(i):
                    yield return Delta(i, new MessageStreamDelta { Type = "input_json_delta", PartialJson = evt.Arguments }); break;
                case ResponseOutputTextAnnotationAdded { Annotation: { } annotation } evt when blocks.TryGetValue((evt.ItemId, evt.ContentIndex), out var i):
                    if (Citation(i, evt.AnnotationIndex, JsonSerializer.SerializeToElement(annotation)) is { } added) yield return added;
                    break;
                case ResponseContentPartDone evt when blocks.TryGetValue((evt.ItemId, evt.ContentIndex), out var i) && !closed.Contains(i):
                    var annotationIndex = 0;
                    foreach (var entry in evt.Part.Annotations ?? [])
                        if (Citation(i, annotationIndex++, JsonSerializer.SerializeToElement(entry)) is { } update) yield return update;
                    closed.Add(i);
                    yield return End(i); break;
                case ResponseOutputItemDone { Item: { Type: "function_call", Id: { } id } done } when blocks.TryGetValue((id, tool), out var i) && closed.Add(i):
                    if (argumentDeltas.Add(i) && done.Arguments is { } arguments)
                        yield return Delta(i, new MessageStreamDelta { Type = "input_json_delta", PartialJson = arguments.ValueKind == JsonValueKind.String
                            ? arguments.GetString() : arguments.GetRawText() });
                    yield return End(i); break;
                case ResponseError error: throw new UpstreamStreamException(GatewayCall.ResponseErrorMessage(error));
                case ResponseFailed { Response: { } failed } when provider is DowseProvider.Id or WebCrawlerAPIProvider.Id or AuthoricProvider.Id or RushProvider.Id or TwiggProvider.Id or TinyFishProvider.Id or VibeKitProvider.Id:
                    yield return new MessageStreamPart { Type = "message_delta", Delta = new(), Metadata = ResponseBridgeMetadata(failed, provider) };
                    throw new UpstreamStreamException(failed.Error?.Message);
                case ResponseFailed failed when provider != SciSpaceProvider.Id: throw new UpstreamStreamException(failed.Response?.Error?.Message);
            }
            var result = ev switch { ResponseCompleted completed => completed.Response, ResponseIncompleteEvent incomplete => incomplete.Response,
                ResponseFailed failed when provider == SciSpaceProvider.Id => failed.Response, _ => null };
            if (result is null) continue;
            if (!started)
                yield return new MessageStreamPart { Type = "message_start", Message = new MessagesResponse { Id = result.Id, Type = "message", Role = "assistant" } };
            foreach (var message in result.OutputItems.OfType<ResponseInputMessage>())
            {
                var contentIndex = 0;
                foreach (var part in message.Content.Parts ?? [])
                {
                    var key = (message.Id ?? "", contentIndex++);
                    if (part is not OutputTextPart text || text.Annotations is not { Length: > 0 }) continue;
                    if (!blocks.TryGetValue(key, out var block))
                    {
                        block = NextIndex();
                        blocks[key] = block;
                        yield return Start(block, new() { Type = "text", Text = text.Text });
                    }
                    var index = 0;
                    foreach (var annotation in text.Annotations)
                        if (Citation(block, index++, JsonSerializer.SerializeToElement(annotation)) is { } update) yield return update;
                }
            }
            foreach (var i in blocks.Values.Concat(summaries.Values).Order()) if (closed.Add(i)) yield return End(i);
            if (SessionApprovalNotice(provider) is { } approvalNotice && result.OutputItems.OfType<ResponseMcpApprovalRequestItem>().Any())
            {
                var i = NextIndex();
                yield return new MessageStreamPart { Type = "content_block_start", Index = i,
                    ContentBlock = new MessageContentBlock { Type = "text", Text = approvalNotice } };
                yield return End(i);
            }
            yield return new MessageStreamPart { Type = "message_delta", Delta = new MessageStreamDelta { StopReason = MessageStop(result, toolCalls) },
                Usage = MessageUsage(result.NormalizedUsage) };
            yield return new MessageStreamPart { Type = "message_stop", Metadata = ResponseBridgeMetadata(result, provider, includeDownloads) };
            yield break;
        }
        throw new IOException("Responses ended without a terminal event.");
    }
}
