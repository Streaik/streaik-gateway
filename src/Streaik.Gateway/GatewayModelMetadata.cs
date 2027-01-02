using System.Text.RegularExpressions;
using Streaik.OpenAI.Models;
using Streaik.Providers;
using Streaik.Providers.OpenAI;

namespace Streaik.Gateway;

internal static partial class GatewayModelMetadata
{
    internal static void Normalize(Model model, string provider)
    {
        // Use the model name segment, not the provider or publisher namespace.
        var name = (provider == OpenAIProvider.Id && OpenAIVoiceModels.Alias(model.Id) is { } alias
            ? alias.Model : model.Id[(model.Id.LastIndexOf('/') + 1)..]).ToLowerInvariant();
        var type = model.Type?.Trim().ToLowerInvariant();
        var managedAgent = provider is "openai" or "anthropic" or "omnara" or MoonshotProvider.Id && model.Id.StartsWith("agent/", StringComparison.Ordinal);
        // Providers assign tags locally. Enforce the public vocabulary on every listing.
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in model.Tags ?? [])
        {
            var tag = raw?.Trim().ToLowerInvariant();
            if (IsRealtime(tag)) tags.Add("realtime");
            else if (tag is "agent" or "voice" or "translate" or "video" || tag == "steering" && managedAgent) tags.Add(tag);
        }

        var openAiVoice = provider == "openai" && (OpenAiRealtime().IsMatch(name) || OpenAiLive().IsMatch(name));
        var openAiDualTranscription = provider == "openai" && name == "gpt-transcribe";
        if (IsRealtime(type) || openAiVoice || openAiDualTranscription || IsKnownLiveModel(provider, name)) tags.Add("realtime");
        if (provider == "openai" && OpenAiLiveVideo().IsMatch(name)) tags.Add("video");
        model.Tags = tags.Count > 0 ? tags.ToArray() : null;
        model.Type = (openAiVoice || openAiDualTranscription) ? (IsTranscription(name) ? "transcription" : "audio") : type switch
        {
            null or "" or "model" when provider == WebvinesProvider.Id => "model",
            null or "" or "model" => Infer(provider, name, tags.Contains("realtime")),
            "chat" or "text" or "llm" => "language",
            "embeddings" => "embedding",
            "rerank" => "reranking",
            "tts" or "text-to-speech" => "speech",
            "stt" or "asr" or "speech-to-text" => "transcription",
            "real-time" or "realtime" => "audio",
            _ => type,
        };
    }

    internal static bool HasRealtimeSpeechVariant(string provider, string model) =>
        provider == OpenAIProvider.Id && OpenAiRealtimeSpeech().IsMatch(OpenAIVoiceModels.Alias(model)?.Model ?? model);

    internal static bool IsQiniuVideoModel(string model)
    {
        var name = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return Video().IsMatch(name) || name.StartsWith("vidu", StringComparison.Ordinal);
    }

    private static bool IsRealtime(string? value) => value is "realtime" or "real-time";

    private static bool IsKnownLiveModel(string provider, string name) => provider switch
    {
        "google" => name.StartsWith("gemini-", StringComparison.Ordinal) &&
            (name.Contains("-live", StringComparison.Ordinal) || name.Contains("-native-audio", StringComparison.Ordinal)),
        SpaceXSIProvider.Id => name == SpaceXSIProvider.RealtimeModel,
        _ => false,
    };

    private static string Infer(string provider, string name, bool realtime)
    {
        if (IsTranscription(name) || (name.StartsWith("voxtral", StringComparison.Ordinal) && !Speech().IsMatch(name))) return "transcription";
        if (Speech().IsMatch(name)) return "speech";
        if (Reranking().IsMatch(name)) return "reranking";
        if (Embedding().IsMatch(name)) return "embedding";
        // Check video before image for image-to-video families.
        if (Video().IsMatch(name) || provider == "qiniu" && IsQiniuVideoModel(name)) return "video";
        if (Image().IsMatch(name)) return "image";
        if (realtime || Audio().IsMatch(name)) return "audio";
        if (Moderation().IsMatch(name)) return "moderation";
        if (provider == "openai")
            return OpenAiLanguage().IsMatch(name) && !OpenAiNonChat().IsMatch(name) ? "language" : "other";
        if (provider == "anthropic" && name.StartsWith("claude-", StringComparison.Ordinal)) return "language";
        if (provider == "google" && name.StartsWith("gemini-", StringComparison.Ordinal)) return "language";
        if (provider == SpaceXSIProvider.Id && name.StartsWith("grok-", StringComparison.Ordinal) && !SpaceXSINonChat().IsMatch(name)) return "language";
        // These adapters use chat-oriented listings; special-purpose IDs above still take precedence.
        return provider is "aiapiworld" or "ambient" or "andyapi" or "apiyi" or "arkroute" or "arwriter" or "askcodi" or "auriko" or "beastlabai" or "blockrun" or "hicap" or "mixlayer"
            or Streaik.Providers.TrueFoundry.TrueFoundryProvider.Id or Streaik.Providers.Nodebyt.NodebytProvider.Id
            or Streaik.Providers.TensorX.TensorXProvider.Id or Streaik.Providers.OrqRouter.OrqRouterProvider.Id
            or Streaik.Providers.TencentHunyuan.TencentHunyuanProvider.Id
            or Streaik.Providers.GeekAI.GeekAIProvider.Id or Streaik.Providers.SailResearch.SailResearchProvider.Id or Streaik.Providers.MumeAI.MumeAIProvider.Id
            or "casedev" or "cencori" or "cerebras" or "chutes" or "clauddy" or "clod" or "cloudrift" or "cometapi" or "cortecs" or "crusoe"
            or "deepseek" or "finora" or "foureverland" or "getgoapi" or "groq" or "huggingface" or "inceptron" or Streaik.Providers.Keyplex.KeyplexProvider.Id
            or LibertAIProvider.Id or "llm7" or "lutheos" or "nebius" or "particle" or "plamo" or "publicai" or "qiniu" or "runapi"
            or "sealion" or "situra" or "sovereigneg" or "tensorblock" or FiveDockProvider.Id or LiteRouterProvider.Id or MintRouterProvider.Id or CloudflareProvider.Id or OPInferenceProvider.Id
            or SUFYProvider.Id or TrustedRouterProvider.Id or VivgridProvider.Id or TiarinaProvider.Id
            or Streaik.Providers.RewindAI.RewindAIProvider.Id or Streaik.Providers.JouleCloud.JouleCloudProvider.Id ? "language" : "other";
    }

    private static bool IsTranscription(string name) => Transcription().IsMatch(name);

    [GeneratedRegex("^gpt-(?:4o-)?realtime(?:-|$)")]
    private static partial Regex OpenAiRealtime();
    [GeneratedRegex(@"^gpt-realtime(?:-(?:2\.1(?:-mini)?|2|1\.5))?(?:-[0-9]{4}-[0-9]{2}-[0-9]{2})?$")]
    private static partial Regex OpenAiRealtimeSpeech();
    [GeneratedRegex("^gpt-live(?:-|$)")]
    private static partial Regex OpenAiLive();
    [GeneratedRegex(@"^gpt-live-1\.2(?:-\d{4}-\d{2}-\d{2})?$")]
    private static partial Regex OpenAiLiveVideo();
    [GeneratedRegex("^(?:gpt-(?:3\\.5|4o|[4-9](?:\\.\\d+)?)|o[1-9])(?:-|$)")]
    private static partial Regex OpenAiLanguage();
    [GeneratedRegex("(?:^|[-_.])(?:search|vision)(?:[-_.]|$)")]
    private static partial Regex OpenAiNonChat();
    [GeneratedRegex("(?:^|[-_.])(?:voice|imagine)(?:[-_.]|$)")]
    private static partial Regex SpaceXSINonChat();
    [GeneratedRegex("(?:^|[-_.])(?:whisper|transcribe|transcription|stt|asr|speech-to-text)(?:[-_.]|$)")]
    private static partial Regex Transcription();
    [GeneratedRegex("(?:^|[-_.])(?:tts|text-to-speech|cartesia|orpheus|kokoro|chatterbox)(?:[-_.]|$)")]
    private static partial Regex Speech();
    [GeneratedRegex("(?:^|[-_.])rerank(?:er|ing)?(?:[-_.]|$)")]
    private static partial Regex Reranking();
    [GeneratedRegex("(?:^|[-_.])embed(?:ding|dings)?(?:[-_.]|$)|^bge-(?:m3|multilingual|en-icl)(?:[-_.]|$)")]
    private static partial Regex Embedding();
    [GeneratedRegex("(?:^|[-_.])(?:video|sora|seedance|veo|wan[23]?|kling|pixverse|runway|hailuo|[tir]2v)(?:[0-9]*[-_.]|$)")]
    private static partial Regex Video();
    [GeneratedRegex("(?:^|[-_.])(?:image|flux|stable-diffusion|sdxl|dall-e|dalle|imagen|ideogram|seedream|recraft|upscaler?)(?:[0-9]*[-_.]|$)")]
    private static partial Regex Image();
    [GeneratedRegex("(?:^|[-_.])audio(?:[-_.]|$)")]
    private static partial Regex Audio();
    [GeneratedRegex("(?:^|[-_.])moderation(?:[-_.]|$)")]
    private static partial Regex Moderation();
}
