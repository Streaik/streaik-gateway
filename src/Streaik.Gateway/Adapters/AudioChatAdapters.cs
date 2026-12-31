using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Providers;
using Streaik.Providers.BreadTTS;
using Streaik.Providers.FOTOhub;
using Streaik.Providers.ILMU;
using Streaik.Providers.Nabrah;
using Streaik.Providers.Simplismart;
using Streaik.Providers.OVHcloud;
using Streaik.Providers.WavenAI;
using Streaik.Responses;
using Streaik.Responses.Output;
using Streaik.Responses.Streaming;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private static bool HasTranscriptionFile(ResponseRequest request) => request.Input?.Items?.OfType<ResponseInputMessage>()
        .LastOrDefault(x => x.Role == ResponseRole.User)?.Content?.Parts?.OfType<InputFilePart>().Any() == true;

    private static Task FOTOhubAudioChatAsync(GatewayCall call, ChatRequest request)
    {
        var user = request.Messages.LastOrDefault(x => x.Role == Role.user);
        if (user is null || user.Parts.Any(p => p is not TextUIPart)) throw new ContractException("Use a text prompt for audio generation.", 422);
        var prompt = string.Join('\n', user.Parts.OfType<TextUIPart>().Select(p => p.Text));
        Need(prompt, "prompt");
        return call.WriteVercelStreamAsync(Parts());

        async IAsyncEnumerable<UIMessagePart> Parts()
        {
            var provider = (FOTOhubProvider)call.Require<IModelListingProvider>();
            var (metadata, content) = await provider.GenerateAudioAsync(call.NativeModel, prompt, request.ProviderMetadata, call.Headers, call.Ct);
            yield return new StartStepUIPart();
            foreach (var part in MediaResult("audio_generation", "Generate audio", new { model = call.NativeModel }, [content], metadata)) yield return part;
            yield return new FinishUIPart { FinishReason = "tool-calls", MessageMetadata = new()
                { Model = call.Model, Timestamp = DateTimeOffset.UtcNow, Usage = new(), ProviderMetadata = metadata } };
        }
    }

    private static async Task<bool> TryChatAudioAsync(GatewayCall call, ChatCompletionOptions request)
    {
        var route = call.Get<IChatAudioRoutingProvider>();
        var speech = call.CatalogModelType == "speech" || route?.IsSpeechModel(call.NativeModel) == true;
        var transcription = call.CatalogModelType == "transcription" || route?.IsTranscriptionModel(call.NativeModel) == true || GoogleTranscription(call);
        if (!transcription && route is ZetaProvider zeta && request.Messages.LastOrDefault(x => x.Role == "user")?.Content.Parts
            ?.OfType<ChatMessageInputAudioPart>().Any() == true)
            transcription = await zeta.IsDiscoveredTranscriptionAsync(call.NativeModel, call.Ct);
        if (!speech && !transcription) return false;
        // MiMo's native speech turns put the script in the final assistant message.
        if (speech && call.ProviderId == XiaomiMIMOProvider.Id && request.Messages.LastOrDefault()?.Role == "assistant") return false;
        if (request.Tools?.Any() == true || request.ResponseFormat is not null
            || request.AdditionalProperties?.TryGetValue("n", out var choices) == true
                && (choices.ValueKind != JsonValueKind.Number || !choices.TryGetInt32(out var count) || count != 1))
            throw new ContractException("Audio chat turns do not support tools, structured output, or multiple choices.", 422);
        var user = request.Messages.LastOrDefault(message => message.Role == "user")
            ?? throw new ContractException("An audio chat turn requires a user message.");
        var id = $"chatcmpl_{Guid.NewGuid():N}";
        var audioId = $"audio_{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (route is FOTOhubProvider or FreedomSpeechProvider && transcription && user.Content.Parts?.OfType<ChatMessageInputAudioPart>().Any() == true) speech = false;
        if (speech)
        {
            var parts = user.Content.Parts;
            if (parts?.Any(part => part is not ChatMessageTextPart) == true)
                throw new ContractException("Speech turns require text input only.", 422);
            var format = request.Audio?.Format;
            var nativeSpeechOptions = HttpSpeechProvider(call) || route is CompatibleInferenceProvider or INativeAudioSpeechProvider or AddisAIProvider || call.ProviderId is ProtoProvider.Id or LinkeAIProvider.Id or TheRouterAIProvider.Id or VeniceProvider.Id or VultrProvider.Id or "casedev" or "cometapi" or "azerion" or "nagaai" or "synexa" or TTSReaderProvider.Id or LogfareProvider.Id
                or EverypixelLabsProvider.Id or KugelAudioProvider.Id or UVoiceAIProvider.Id or WavenAIProvider.Id or OVHcloudProvider.Id or SarvamProvider.Id or NLPCloudProvider.Id or "xvoice"
                or Streaik.Providers.Noiz.NoizProvider.Id or XiaomiMIMOProvider.Id or NabrahProvider.Id or ILMUProvider.Id
                or SamtalProvider.Id or VogentProvider.Id or BreadTTSProvider.Id or SonexLabsRegistration.Id or StorkAIProvider.Id or VoiceMakerProvider.Id or Streaik.Providers.SurplusIntelligence.SurplusIntelligenceProvider.Id
                or Streaik.Providers.RewindAI.RewindAIProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id or Streaik.Providers.NetMind.NetMindProvider.Id or VivgridProvider.Id or Token360Provider.Id or Streaik.Providers.JouleCloud.JouleCloudProvider.Id
                 or Streaik.Providers.InferenceClub.InferenceClubProvider.Id or Streaik.Providers.Radient.RadientProvider.Id;
            var speechRequest = new AudioSpeechRequest { Model = call.NativeModel,
                Input = user.Content.Text ?? string.Concat((parts ?? []).OfType<ChatMessageTextPart>().Select(part => part.Text)),
                Voice = nativeSpeechOptions || call.ProviderId is "deepdub" or "speechmatics" or "bineric" or "rime" or "fishaudio" or "neuphonic" or "murfai" or "deapi" or "soniox" or "runway" or "speechactors" or "yourvoic" or "gradium" or "aicredits" or "vidu" or "voiceai" or "smallestai" ? request.Audio?.Voice switch
                {
                    ChatCompletionBuiltInVoice voice => voice.Name,
                    ChatCompletionCustomVoice voice => voice.Id,
                    _ => null
                } : null,
                ResponseFormat = format == "pcm16" && !(call.ProviderId == "audixa" && request.Stream == true) ? "pcm" : format,
                AdditionalProperties = nativeSpeechOptions || call.ProviderId is "astica" or "unrealspeech" or "speechmatics" or "bineric" or "rime" or "stabilityai" or "fishaudio" or "neuphonic" or "murfai" or "deapi" or "soniox" or "runway" or "speechactors" or "yourvoic" or "gradium" or "aicredits" or "respeecher" or "vidu" or "voiceai" or "aibadgr" or "smallestai"
                    ? MergeAudioOptions(call, request, request.Audio?.AdditionalProperties)
                    : request.Audio?.AdditionalProperties };
            if (request.Stream == true && call.Get<IStreamingSpeechEventsProvider>() is { } events
                && (call.ProviderId == "murfai" ? call.NativeModel.Split('/')[0] is "falcon-2.1" or "falcon-2"
                    : route is AddisAIProvider ? format is null or "mp3"
                    : route is OlaverseLabProvider ? format is null or "mp3" or "wav"
                    : call.ProviderId is "deepdub" or "astica" or "speechmatics" or "rime" or "fishaudio" or "humeai" or "gradium" or SarvamProvider.Id or "xvoice" || format is (null or "pcm16" or "pcm" or "raw")
                        || call.ProviderId == Streaik.Providers.InferexAI.InferexAIProvider.Id && format == "mulaw"))
                await call.WriteChatStreamAsync(SpeechStream(events, speechRequest));
            else
            {
                var (encoded, mediaType, providerMetadata) = await ReadInlineSpeechAsync(call, speechRequest,
                    stream: request.Stream == true && (call.ProviderId is "casedev" or SamtalProvider.Id
                        || call.ProviderId == SonexLabsRegistration.Id && format is null or "wav"));
                var metadata = new Dictionary<string, JsonElement> { ["mime_type"] = JsonSerializer.SerializeToElement(mediaType) };
                if (request.Stream == true)
                    await call.WriteChatStreamAsync(BufferedStream(new() { Role = "assistant", Audio = new() { Id = audioId, Data = encoded,
                        Transcript = speechRequest.Input, AdditionalProperties = metadata } }, providerMetadata));
                else await Write(new() { Audio = new() { Id = audioId, Data = encoded, Transcript = speechRequest.Input,
                    ExpiresAt = created, AdditionalProperties = metadata } }, providerMetadata);
            }
        }
        else
        {
            var parts = user.Content.Parts;
            if (parts?.OfType<ChatMessageInputAudioPart>().ToArray() is not [{ InputAudio: { } audio }]
                || parts.Any(part => part is not (ChatMessageInputAudioPart or ChatMessageTextPart)))
                throw new ContractException("Transcription turns require one input_audio part.", 422);
            if (route is FOTOhubProvider)
            {
                var transcript = await TranscribeInlineAsync(call, audio.Data, null, null, request.AdditionalProperties);
                if (request.Stream == true) await call.WriteChatStreamAsync(BufferedStream(new() { Role = "assistant", Content = transcript.Text }, transcript.ProviderMetadata));
                else await Write(new() { Content = transcript.Text }, transcript.ProviderMetadata);
                return true;
            }
            var thaura = call.ProviderId == Streaik.Providers.Thaura.ThauraProvider.Id;
            var inputType = (thaura ? ChatAttachments.ThauraAudioMediaType(audio.Format) : ChatAttachments.ChatAudioMediaType(audio.Format))
                ?? throw new ContractException(thaura ? "Unsupported Thaura input audio format." : "Use wav or mp3 input audio.", 422);
            var (bytes, mediaType) = ReadAudio(audio.Data, inputType);
            using var input = new MemoryStream(bytes, writable: false);
            var options = HttpFileTranscriptionProvider(call) || route is CompatibleInferenceProvider or AddisAIProvider || call.ProviderId is TheRouterAIProvider.Id or VeniceProvider.Id or VultrProvider.Id or "bergetai" or "speechmatics" or "bineric" or "fishaudio" or "deapi" or "soniox" or "yourvoic" or "gradium" or "aicredits" or "aibadgr" or "smallestai" or "casedev" or "nagaai" or "sambanova" or "synexa" or EverypixelLabsProvider.Id or EvrocProvider.Id or WavenAIProvider.Id or OVHcloudProvider.Id or SarvamProvider.Id or NLPCloudProvider.Id
                or "xvoice" or Streaik.Providers.Noiz.NoizProvider.Id or Streaik.Providers.NEARAI.NEARAIProvider.Id or XiaomiMIMOProvider.Id or ILMUProvider.Id or BreadTTSProvider.Id or SonexLabsRegistration.Id or SimplismartProvider.Id or VoiceMakerProvider.Id
                or Streaik.Providers.RewindAI.RewindAIProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id or Streaik.Providers.InferenceClub.InferenceClubProvider.Id
                 or Streaik.Providers.Hoppou.HoppouProvider.Id or Streaik.Providers.NeuronAI.NeuronAIProvider.Id or VivgridProvider.Id or Token360Provider.Id or Streaik.Providers.JouleCloud.JouleCloudProvider.Id
                 or Streaik.Providers.Radient.RadientProvider.Id or LogfareProvider.Id or GPUtwProvider.Id or ProtoProvider.Id
                ? MergeAudioOptions(call, request, audio.AdditionalProperties) : audio.AdditionalProperties;
            if (request.Stream == true && call.Get<ITranscriptionProvider>() is XiaomiMIMOProvider mimo)
            {
                await call.WriteChatStreamAsync(MiMoTranscript(mimo, input, mediaType, options ?? new()));
                return true;
            }
            var result = await call.Require<ITranscriptionProvider>().TranscribeAsync(call.NativeModel, input, mediaType, $"audio.{audio.Format}",
                null, options, call.Headers, call.Ct);
            if (route is AquaVoiceProvider) call.ObserveUsage(result.Usage, GatewayPricing.Cost(result.ProviderMetadata));
            else if (NativeAudioUsage(call) || route is GPUtwProvider or FreedomSpeechProvider or ProtoProvider or TranscrevoProvider or WaveTranscribeProvider) ObserveBatchAudio(call, result);
            if (request.Stream == true) await call.WriteChatStreamAsync(BufferedStream(new() { Role = "assistant", Content = result.Text }, result.ProviderMetadata));
            else await Write(new() { Content = result.Text }, result.ProviderMetadata);
        }
        return true;

        Task Write(ChatCompletionResponseMessage message, Dictionary<string, JsonElement>? metadata) => call.WriteAsync(new ChatCompletion
        {
            Id = id, Created = created, MetadataExtensions = metadata,
            Choices = [new ChatCompletionChoice { FinishReason = "stop", Message = message }]
        });

        ChatCompletionUpdate Chunk(ChatCompletionDelta delta, bool done = false, Dictionary<string, JsonElement>? metadata = null) => new()
        {
            Id = id, Created = created, Choices = [new() { Delta = delta, FinishReason = done ? "stop" : null }],
            AdditionalProperties = metadata is null ? null : new() { ["metadata"] = JsonSerializer.SerializeToElement(metadata) }
        };

        async IAsyncEnumerable<ChatCompletionUpdate> BufferedStream(ChatCompletionDelta delta, Dictionary<string, JsonElement>? metadata)
        {
            await Task.CompletedTask;
            yield return Chunk(delta);
            yield return Chunk(new(), done: true, metadata);
        }

        async IAsyncEnumerable<ChatCompletionUpdate> MiMoTranscript(XiaomiMIMOProvider provider, Stream input, string mediaType,
            IReadOnlyDictionary<string, JsonElement> options)
        {
            await foreach (var part in provider.StreamUploadAsync(call.NativeModel, input, mediaType, null, options, call.Headers, call.Ct))
            {
                if (part is TranscriptionStreamStartPart) yield return Chunk(new() { Role = "assistant" });
                else if (part is TranscriptionDeltaPart delta) yield return Chunk(new() { Content = delta.Delta }, metadata: delta.ProviderMetadata);
                else if (part is TranscriptionFinishPart finish) yield return Chunk(new(), done: true, finish.ProviderMetadata);
            }
        }

        async IAsyncEnumerable<ChatCompletionUpdate> SpeechStream(IStreamingSpeechEventsProvider provider, AudioSpeechRequest audio)
        {
            audio.StreamFormat = "sse";
            await foreach (var part in provider.StreamSpeechAsync(audio, call.Headers, call.Ct).WithCancellation(call.Ct))
            {
                switch (part)
                {
                    case SpeechStreamStartPart:
                        yield return Chunk(new() { Role = "assistant", Audio = new() { Id = audioId, Transcript = audio.Input } });
                        break;
                    case SpeechAudioPart { Audio.Length: > 0 } data:
                        yield return Chunk(new() { Audio = new() { Data = data.Audio } }, metadata: data.ProviderMetadata);
                        break;
                    case SpeechAudioPart { ProviderMetadata: { } metadata }:
                        yield return Chunk(new(), metadata: metadata);
                        break;
                    case SpeechFinishPart finish:
                        yield return Chunk(new(), done: true, finish.ProviderMetadata);
                        break;
                    case SpeechErrorPart when call.ProviderId == "xvoice":
                        throw new IOException("xVoice speech stream failed.");
                }
            }
        }
    }

    private static Dictionary<string, JsonElement>? MergeAudioOptions(GatewayCall call, ChatCompletionOptions request,
        Dictionary<string, JsonElement>? audio)
    {
        var result = SelectedOptions(call, request.AdditionalProperties);
        if (result is null) return audio;
        foreach (var (name, value) in audio ?? []) result[name] = value;
        return result;
    }

    private static async Task<bool> TryVercelAudioChatAsync(GatewayCall call, ChatRequest request)
    {
        var route = call.Get<IChatAudioRoutingProvider>();
        var googleOptions = call.ProviderId == "google" ? request.ProviderMetadata?.GetValueOrDefault("google") : null;
        var lyria = call.ProviderId == "google" && GoogleModelIds.IsLyria(call.NativeModel);
        var speech = call.CatalogModelType == "speech" || route?.IsSpeechModel(call.NativeModel) == true
            || lyria || call.ProviderId == "google" && GoogleModelIds.IsSpeech(call.NativeModel) && googleOptions is { } google
                && GoogleGeminiProvider.HasSingleChatFormat(google, "audio");
        var transcription = call.CatalogModelType == "transcription" || route?.IsTranscriptionModel(call.NativeModel) == true || GoogleTranscription(call);
        if (!transcription && route is ZetaProvider zeta
            && request.Messages.LastOrDefault(message => message.Role == Role.user)?.Parts.OfType<FileUIPart>()
                .Any(file => file.Url?.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase) == true) == true)
            transcription = await zeta.IsDiscoveredTranscriptionAsync(call.NativeModel, call.Ct);
        if (!transcription && call.ProviderId == InfercomProvider.Id && call.Get<IModelListingProvider>() is { } infercom
            && request.Messages.LastOrDefault(message => message.Role == Role.user)?.Parts.OfType<FileUIPart>()
                .Any(file => file.Url?.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase) == true) == true)
        {
            await foreach (var model in infercom.ListModelsAsync(call.Ct).WithCancellation(call.Ct))
            {
                if (model.Id != call.NativeModel) continue;
                transcription = model.Type == "transcription";
                break;
            }
        }
        var edgeSpeak = call.ProviderId == "edgespeak";
        if (edgeSpeak && call.Get<IModelListingProvider>() is { } listing)
        {
            // EdgeSpeak deployments define their own model IDs. Do not guess modalities from model names.
            var model = call.NativeModel;
            var slash = model.LastIndexOf('/');
            var voiceShortcut = slash > 0 && (model[(slash + 1)..].StartsWith("builtin:", StringComparison.Ordinal)
                || model[(slash + 1)..].StartsWith("user:", StringComparison.Ordinal));
            await foreach (var entry in listing.ListModelsAsync(call.Ct))
            {
                if (entry.Id != model && !(voiceShortcut && entry.Type == "speech" && entry.Id == model[..slash])) continue;
                speech = entry.Type == "speech";
                transcription = entry.Type == "transcription";
                break;
            }
        }
        if (!speech && !transcription) return false;
        if (request.Tools?.Any() == true || request.ResponseFormat is not null)
            throw new ContractException("Audio chat turns do not support tools or structured output.", 422);
        var user = request.Messages.LastOrDefault(message => message.Role == Role.user)
            ?? throw new ContractException("An audio chat turn requires a user message.");
        if (lyria && request.Messages.Count(message => message.Role == Role.user || message.Role == Role.assistant) != 1)
            throw new ContractException("Lyria music generation is single-turn.", 422);
        if (route is FOTOhubProvider or FreedomSpeechProvider && transcription && user.Parts.OfType<FileUIPart>().Any()) speech = false;
        if (speech)
        {
            if (user.Parts.Any(part => part is not TextUIPart)) throw new ContractException("Speech turns require text input only.", 422);
            await call.WriteVercelStreamAsync(SpeechParts(string.Concat(user.Parts.OfType<TextUIPart>().Select(part => part.Text))));
        }
        else
        {
            if (user.Parts.OfType<FileUIPart>().ToArray() is not [{ } file] || (file.Url?.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase) != true
                    && !(call.ProviderId is CloudRakerProvider.Id or TesseraProvider.Id or MeetWaveProvider.Id or FluenceProvider.Id or CicoraProvider.Id or STTAIProvider.Id or "khayaai" or Streaik.Providers.PlotWeaverProvider.Id or MurmelProvider.Id or Streaik.Providers.AudioPodAI.AudioPodAIProvider.Id or FreedomSpeechProvider.Id or VoizumProvider.Id or TTSaiProvider.Id && file.Url?.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase) == true)
                    && !(call.ProviderId == SperoProvider.Id && file.Url?.StartsWith("data:video/mp4;base64,", StringComparison.OrdinalIgnoreCase) == true)
                    && !(route is CloudRakerProvider or FOTOhubProvider or MeetWaveProvider or RucherioProvider && file.Url is not null && ChatAttachments.IsLink(file.Url))
                    && !(call.ProviderId is VoiceMakerProvider.Id or ShihabProvider.Id or BytezProvider.Id && file.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true && file.Url is { } url && ChatAttachments.IsLink(url)))
                || user.Parts.Any(part => part is not (FileUIPart or TextUIPart)))
                throw new ContractException("Transcription turns require one inline audio file.", 422);
            if (edgeSpeak || call.ProviderId is "xvoice" or XiaomiMIMOProvider.Id)
            {
                await call.WriteVercelStreamAsync(StreamingTranscriptParts(file));
                return true;
            }
            var result = await TranscribeInlineAsync(call, file.Url, file.MediaType, file.Filename, request.ProviderMetadata);
            await call.WriteVercelStreamAsync(TranscriptParts(result));
        }
        return true;

        async IAsyncEnumerable<UIMessagePart> SpeechParts(string input)
        {
            if (edgeSpeak)
            {
                var nativeOptions = SpeechOptions(call, request.ProviderMetadata) ?? new();
                var native = new AudioSpeechRequest { Model = call.NativeModel, Input = input, StreamFormat = "sse", AdditionalProperties = nativeOptions };
                using var buffer = new MemoryStream();
                Dictionary<string, JsonElement>? finishedMetadata = null;
                await foreach (var part in call.Require<IStreamingSpeechEventsProvider>().StreamSpeechAsync(native, call.Headers, call.Ct))
                {
                    if (part is SpeechStreamStartPart) yield return new StartStepUIPart();
                    else if (part is SpeechAudioPart chunk)
                    {
                        if (chunk.Audio.Length > MaxMediaBytes * 4L / 3 + 8) throw new IOException("Audio output is too large.");
                        var bytes = Convert.FromBase64String(chunk.Audio);
                        if (buffer.Length + bytes.Length > MaxMediaBytes) throw new IOException("Audio output is too large.");
                        buffer.Write(bytes);
                    }
                    else if (part is SpeechFinishPart done) finishedMetadata = done.ProviderMetadata;
                }
                yield return new FileUIPart { MediaType = "audio/wav", Url = $"data:audio/wav;base64,{Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length)}" };
                yield return Finish(finishedMetadata);
                yield break;
            }
            var (audio, mediaType, metadata) = await ReadInlineSpeechAsync(call, new() { Model = call.NativeModel, Input = input,
                AdditionalProperties = route is CompatibleInferenceProvider ? SelectedOptions(call, request.ProviderMetadata, "model", "input", "stream_format", "stream")
                    : SpeechOptions(call, request.ProviderMetadata) }, stream: call.ProviderId is "casedev" or SamtalProvider.Id,
                googleChatOptions: call.ProviderId == "google" ? googleOptions ?? default(JsonElement) : null);
            yield return new StartStepUIPart();
            if (HttpSpeechProvider(call) || route is CompatibleInferenceProvider or INativeAudioSpeechProvider or AddisAIProvider || call.ProviderId is SonexLabsRegistration.Id or PawaAIProvider.Id or StorkAIProvider.Id or VoiceMakerProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id or Streaik.Providers.NetMind.NetMindProvider.Id
                or Streaik.Providers.Requesty.RequestyProvider.Id or Streaik.Providers.JouleCloud.JouleCloudProvider.Id or FastRouterProvider.Id or SudoRouterProvider.Id or SarashinaProvider.Id or CuddlerProvider.Id or TrueOpenProvider.Id)
            {
                foreach (var part in MediaResult("synthesize_speech", "Synthesize speech", new { text = input },
                    [new { type = "audio", mimeType = mediaType, data = audio }], metadata)) yield return part;
            }
            else yield return new FileUIPart { MediaType = mediaType, Url = $"data:{mediaType};base64,{audio}" };
            yield return Finish(metadata);
        }

        async IAsyncEnumerable<UIMessagePart> TranscriptParts(TranscriptionResponse result)
        {
            await Task.CompletedTask;
            const string id = "transcript";
            yield return new StartStepUIPart();
            if (HttpFileTranscriptionProvider(call) || route is CompatibleInferenceProvider or IRawAudioTranscriptionProvider or AddisAIProvider or ZetaProvider || call.ProviderId is SonexLabsRegistration.Id or PawaAIProvider.Id or VoiceMakerProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id
                or Streaik.Providers.Requesty.RequestyProvider.Id or FastRouterProvider.Id or SudoRouterProvider.Id or BytezProvider.Id)
            {
                foreach (var part in MediaResult("transcribe_audio", "Transcribe audio", new { model = call.NativeModel },
                    [new { type = "text", text = result.Text }], result.ProviderMetadata)) yield return part;
            }
            yield return new TextStartUIMessageStreamPart { Id = id };
            yield return new TextDeltaUIMessageStreamPart { Id = id, Delta = result.Text };
            yield return new TextEndUIMessageStreamPart { Id = id };
            yield return Finish(result.ProviderMetadata);
        }

        async IAsyncEnumerable<UIMessagePart> StreamingTranscriptParts(FileUIPart file)
        {
            var (bytes, mediaType) = ReadAudio(file.Url, file.MediaType);
            var native = new StreamingTranscriptionRequest { Model = call.NativeModel, Audio = Convert.ToBase64String(bytes),
                InputAudioFormat = new() { Type = mediaType }, ProviderOptions = request.ProviderMetadata };
            const string id = "transcript";
            var hasDelta = false;
            await foreach (var part in call.Require<IStreamingTranscriptionProvider>().StreamTranscriptionAsync(native, call.Headers, call.Ct))
            {
                if (part is TranscriptionStreamStartPart)
                {
                    yield return new StartStepUIPart();
                    yield return new TextStartUIMessageStreamPart { Id = id };
                }
                else if (part is TranscriptionDeltaPart delta)
                {
                    hasDelta = true;
                    yield return new TextDeltaUIMessageStreamPart { Id = id, Delta = delta.Delta };
                }
                else if (part is TranscriptionFinishPart finish)
                {
                    if (!hasDelta) yield return new TextDeltaUIMessageStreamPart { Id = id, Delta = finish.Text };
                    yield return new TextEndUIMessageStreamPart { Id = id };
                    yield return Finish(finish.ProviderMetadata);
                }
                else if (part is TranscriptionErrorPart && call.ProviderId == "xvoice") throw new IOException("xVoice transcription stream failed.");
            }
        }

        FinishUIPart Finish(Dictionary<string, JsonElement>? metadata) => new() { FinishReason = "stop", MessageMetadata = new()
            { Model = call.Model, Timestamp = DateTimeOffset.UtcNow, Usage = new(), ProviderMetadata = metadata } };
    }

    internal static IEnumerable<UIMessagePart> MediaResult(string name, string title, object input, IEnumerable<object> content,
        Dictionary<string, JsonElement>? metadata)
    {
        var id = $"media_{Guid.NewGuid():N}";
        yield return new ToolCallPart { ToolCallId = id, ToolName = name, Title = title, Input = input, ProviderExecuted = true, Dynamic = true,
            ToolMetadata = new() { [HostedToolActivity.UiMetadataKey] = JsonSerializer.SerializeToElement(true) } };
        yield return new ToolOutputAvailablePart { ToolCallId = id, Output = new { content, _meta = metadata }, ProviderExecuted = true, Dynamic = true };
    }

    private static bool UseSpeechFileAdapter(GatewayCall call) => call.CatalogModelType == "speech"
        || call.ProviderId == TesseraProvider.Id && call.Get<IChatAudioRoutingProvider>()?.IsSpeechModel(call.NativeModel) == true
        || HttpSpeechProvider(call) && call.Get<IChatAudioRoutingProvider>()?.IsSpeechModel(call.NativeModel) == true
        || call.ProviderId == SarashinaProvider.Id && call.Get<IChatAudioRoutingProvider>()?.IsSpeechModel(call.NativeModel) == true
        || call.Get<IChatAudioRoutingProvider>() is { } native && native is INativeAudioSpeechProvider && native.IsSpeechModel(call.NativeModel)
        || call.ProviderId is "typecast" or "async" or "audixa" or "deepdub" or "astica" or "unrealspeech" or "speechmatics" or "bineric" or "rime" or "stabilityai" or "fishaudio" or "wellsaid" or "neuphonic" or "murfai" or "resembleai" or "soniox" or "runway" or "mistral" or "yourvoic" or "humeai" or "gradium" or "aicredits" or "vidu" or "voiceai" or "aibadgr" or "apipie" or "smallestai" or "verbatik" or "narakeet" or "nagaai" or "arklabs" or TTSReaderProvider.Id
        or "synexa" or ElizaProvider.Id or EverypixelLabsProvider.Id or KugelAudioProvider.Id or UVoiceAIProvider.Id or WavenAIProvider.Id or OVHcloudProvider.Id or SarvamProvider.Id or NLPCloudProvider.Id or Streaik.Providers.Blink.BlinkProvider.Id or AgenticsRegistration.Id or Streaik.Providers.Gnani.GnaniProvider.Id or Streaik.Providers.PaxaLabs.PaxaLabsProvider.Id
        or Streaik.Providers.Noiz.NoizProvider.Id or XiaomiMIMOProvider.Id or NabrahProvider.Id or Streaik.Providers.Thalam.ThalamProvider.Id or ILMUProvider.Id or VogentProvider.Id or BreadTTSProvider.Id or SonexLabsRegistration.Id or PawaAIProvider.Id or StorkAIProvider.Id or VoiceMakerProvider.Id or EvomLabsRegistration.Id or ZeligateRegistration.Id or ModelsLabProvider.Id
        && call.Get<IChatAudioRoutingProvider>()?.IsSpeechModel(call.NativeModel) == true;

    private static bool GoogleTranscription(GatewayCall call) => call.ProviderId == "google"
        && (GoogleModelIds.IsBatchTranscription(call.NativeModel) || GoogleGeminiProvider.IsLiveTranscriptionModel(call.NativeModel));

    private static bool UseTranscriptionFileAdapter(GatewayCall call) => GoogleTranscription(call) || call.CatalogModelType == "transcription"
        || HttpFileTranscriptionProvider(call) && call.Get<IChatAudioRoutingProvider>()?.IsTranscriptionModel(call.NativeModel) == true
        || call.Get<IChatAudioRoutingProvider>() is { } native && native is IRawAudioTranscriptionProvider && native.IsTranscriptionModel(call.NativeModel)
        || call.ProviderId is "bergetai" or "speechmatics" or "bineric" or "fishaudio" or "addisai" or "resembleai" or "soniox" or "mistral" or "yourvoic" or "gradium" or "aicredits" or "regoloai" or "aibadgr" or "apipie" or "smallestai" or "cortecs" or "nagaai" or "sambanova" or "arklabs" or "electronhub" or TogetherProvider.Id
        or "synexa" or ElizaProvider.Id or EverypixelLabsProvider.Id or ZaiProvider.Id or WavenAIProvider.Id or OVHcloudProvider.Id or SarvamProvider.Id or NLPCloudProvider.Id or ScalewayProvider.Id or AgenticsRegistration.Id or Streaik.Providers.Gnani.GnaniProvider.Id or Streaik.Providers.Munito.MunitoProvider.Id
        or Streaik.Providers.Noiz.NoizProvider.Id or Streaik.Providers.NEARAI.NEARAIProvider.Id or XiaomiMIMOProvider.Id or NabrahProvider.Id or Streaik.Providers.WAYSCloud.WAYSCloudProvider.Id or ILMUProvider.Id or BreadTTSProvider.Id or SonexLabsRegistration.Id or SimplismartProvider.Id or PawaAIProvider.Id or VoiceMakerProvider.Id or EvomLabsRegistration.Id
        && call.Get<IChatAudioRoutingProvider>()?.IsTranscriptionModel(call.NativeModel) == true;

    private static async Task TranscriptionViaResponsesAsync(GatewayCall call, ResponseRequest request)
    {
        if (request.Tools?.Count > 0 || request.Reasoning is not null || request.Text is not null)
            throw new ContractException("Transcription Responses do not support tools, reasoning, or structured output.", 422);
        var parts = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(x => x.Role == ResponseRole.User)?.Content?.Parts;
        if (parts?.OfType<InputFilePart>().ToArray() is not [var file]
            || parts.Any(part => part is not (InputTextPart or InputFilePart)))
            throw new ContractException("Transcription Responses require one inline audio file.", 422);
        var data = file.FileData ?? (call.ProviderId is NLPCloudProvider.Id or VoiceMakerProvider.Id or BotnoiProvider.Id or FOTOhubProvider.Id ? file.FileUrl : null)
            ?? throw new ContractException("Transcription Responses require an audio file.", 422);
        var transcript = await TranscribeInlineAsync(call, data, null, file.Filename, request.AdditionalProperties);
        await ProtocolAdapters.WriteTranscriptAsync(call, transcript, request.Stream == true, responses: true);
    }

    private static async Task TranscriptionViaMessagesAsync(GatewayCall call, MessagesRequest request)
    {
        if (request.Tools?.Count > 0 || request.Thinking is not null || request.OutputConfig is not null)
            throw new ContractException("Transcription Messages do not support tools, thinking, or structured output.", 422);
        var parts = request.Messages?.LastOrDefault(x => x.Role == "user")?.Content.Blocks;
        if (parts?.Where(part => part.Type == "document").ToArray() is not [{ Source: { } source } file]
            || parts.Any(part => part.Type is not ("text" or "document")))
            throw new ContractException("Transcription Messages require one inline audio document.", 422);
        var data = source.Data ?? (call.ProviderId is NLPCloudProvider.Id or VoiceMakerProvider.Id or BotnoiProvider.Id or FOTOhubProvider.Id ? source.Url : null)
            ?? throw new ContractException("Transcription Messages require an audio document.", 422);
        var transcript = await TranscribeInlineAsync(call, data, source.MediaType, file.Title, request.AdditionalProperties);
        await ProtocolAdapters.WriteTranscriptAsync(call, transcript, request.Stream == true, responses: false);
    }

    private static async Task<TranscriptionResponse> TranscribeInlineAsync(GatewayCall call, string data, string? mediaType,
        string? filename, Dictionary<string, JsonElement>? extensions)
    {
        var options = SelectedOptions(call, extensions, "model", "file", "stream");
        if (call.Get<ITranscriptionProvider>() is CloudRakerProvider cloud && ChatAttachments.IsLink(data))
            return await cloud.TranscribeUrlAsync(data, filename, options, call.Headers, call.Ct);
        if (call.Get<ITranscriptionProvider>() is BytezProvider bytez && ChatAttachments.IsLink(data))
            return await bytez.TranscribeUrlAsync(call.NativeModel, data, options, call.Headers, call.Ct);
        if (call.Get<ITranscriptionProvider>() is ShihabProvider shihab && ChatAttachments.IsLink(data))
        {
            var linked = await shihab.TranscribeUrlAsync(call.NativeModel, data, null, options, call.Headers, call.Ct);
            ObserveBatchAudio(call, linked);
            return linked;
        }
        if (call.Get<ITranscriptionProvider>() is FOTOhubProvider foto)
            return await foto.TranscribeUrlAsync(call.NativeModel, data, null, options, call.Headers, call.Ct);
        if (call.ProviderId == NLPCloudProvider.Id && call.Get<ITranscriptionProvider>() is NLPCloudProvider nlp && ChatAttachments.IsLink(data))
            return await nlp.TranscribeUrlAsync(call.NativeModel, data, null, options, call.Headers, call.Ct);
        if (call.Get<ITranscriptionProvider>() is VoiceMakerProvider maker && ChatAttachments.IsLink(data))
            return await maker.TranscribeUrlAsync(call.NativeModel, data, null, options, call.Headers, call.Ct);
        if (call.Get<ITranscriptionProvider>() is BotnoiProvider botnoi && ChatAttachments.IsLink(data))
            return await botnoi.TranscribeUrlAsync(call.NativeModel, data, null, options, call.Ct);
        var cheaperLink = call.ProviderId == CheaperInferenceProvider.Id && ChatAttachments.IsLink(data);
        var hostedLink = call.ProviderId is MeetWaveProvider.Id or RucherioProvider.Id && ChatAttachments.IsLink(data);
        if (hostedLink) (options ??= new())["audio_url"] = JsonSerializer.SerializeToElement(data);
        if (cheaperLink) (options ??= new()).TryAdd("file_url", JsonSerializer.SerializeToElement(data));
        var (bytes, mime) = cheaperLink || hostedLink ? (Array.Empty<byte>(), mediaType ?? "audio/wav")
            : ReadAudio(data, mediaType, allowVideo: call.ProviderId is CloudRakerProvider.Id or TesseraProvider.Id or MeetWaveProvider.Id or FluenceProvider.Id or CicoraProvider.Id or STTAIProvider.Id or DeepScriptProvider.Id or AlphaEdgeProvider.Id or NLPCloudProvider.Id or "khayaai" or Streaik.Providers.PlotWeaverProvider.Id or SperoProvider.Id or AirCapsAIProvider.Id or SuisseSpeechProvider.Id or MurmelProvider.Id or Streaik.Providers.AudioPodAI.AudioPodAIProvider.Id or FreedomSpeechProvider.Id or VoizumProvider.Id or TTSaiProvider.Id);
        using var audio = new MemoryStream(bytes, writable: false);
        var result = await call.Require<ITranscriptionProvider>().TranscribeAsync(call.NativeModel, audio, mime, filename ?? "audio",
            null, options, call.Headers, call.Ct);
        if (call.ProviderId == CheaperInferenceProvider.Id)
            call.ObserveUsage(new { input_audio_bytes = cheaperLink ? (int?)null : bytes.Length, audio_seconds = result.DurationInSeconds,
                output_characters = result.Text.Length }, GatewayPricing.Cost(result.ProviderMetadata));
        else if (call.ProviderId == AquaVoiceProvider.Id) call.ObserveUsage(result.Usage, GatewayPricing.Cost(result.ProviderMetadata));
        else if (UsesBatchAudioMeter(call)) ObserveBatchAudio(call, result);
        return result;
    }

    private static async Task SpeechViaResponsesAsync(GatewayCall call, ResponseRequest request)
    {
        if (request.Tools?.Any() == true || request.Reasoning is not null || request.Text is not null)
            throw new ContractException("Speech Responses require text input without tools, reasoning, or structured output.", 422);
        var content = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(x => x.Role == ResponseRole.User)?.Content;
        if (content?.Parts?.Any(part => part is not InputTextPart) == true)
            throw new ContractException("Speech turns require text input only.", 422);
        var text = request.Input?.Text ?? content?.Text ?? string.Concat((content?.Parts ?? []).OfType<InputTextPart>().Select(x => x.Text));
        var (audio, mime, metadata) = await ReadInlineSpeechAsync(call, new() { Model = call.NativeModel, Input = text,
            AdditionalProperties = call.ProviderId is TTSReaderProvider.Id or WavenAIProvider.Id or OVHcloudProvider.Id or VogentProvider.Id ? SpeechOptions(call, request.AdditionalProperties) : request.AdditionalProperties });
        var id = $"resp_{Guid.NewGuid():N}";
        var itemId = $"msg_{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var file = new InputFilePart { Filename = SpeechFileName(mime), FileData = $"data:{mime};base64,{audio}",
            AdditionalProperties = new() { ["media_type"] = JsonSerializer.SerializeToElement(mime) } }.ToOutputContent();
        ResponseOutputMessage Item(bool done) => new() { Id = itemId, Role = ResponseRole.Assistant, Status = done ? "completed" : "in_progress",
            Content = done ? [file] : [] };
        ResponseResult Result(bool done) => new() { Id = id, CreatedAt = created, Status = done ? "completed" : "in_progress",
            Output = done ? [Item(true)] : [], Metadata = done ? metadata?.ToDictionary(x => x.Key, x => (object?)x.Value) : null };
        if (request.Stream == true) await call.WriteResponsesStreamAsync(Parts());
        else await call.WriteAsync(Result(true));

        async IAsyncEnumerable<ResponseStreamPart> Parts()
        {
            await Task.CompletedTask;
            yield return new ResponseCreated { SequenceNumber = 0, Response = Result(false) };
            yield return new ResponseOutputItemAdded { SequenceNumber = 1, OutputIndex = 0, Item = StreamItem(false) };
            yield return new ResponseOutputItemDone { SequenceNumber = 2, OutputIndex = 0, Item = StreamItem(true) };
            yield return new ResponseCompleted { SequenceNumber = 3, Response = Result(true) };
        }

        ResponseStreamItem StreamItem(bool done) => JsonSerializer.SerializeToElement(Item(done), ResponseJson.Default)
            .Deserialize<ResponseStreamItem>(ResponseJson.Default)!;
    }

    private static async Task SpeechViaMessagesAsync(GatewayCall call, MessagesRequest request)
    {
        if (request.Tools?.Count > 0 || request.Thinking is not null || request.OutputConfig is not null)
            throw new ContractException("Speech Messages require text input without tools, thinking, or structured output.", 422);
        var content = (request.Messages?.LastOrDefault(x => x.Role == "user")
            ?? throw new ContractException("A speech turn requires a user message.")).Content;
        if (content.IsRaw || content.Blocks?.Any(part => part.Type != "text") == true)
            throw new ContractException("Speech turns require text input only.", 422);
        var text = content.Text ?? string.Concat((content.Blocks ?? []).Select(x => x.Text));
        var (audio, mime, metadata) = await ReadInlineSpeechAsync(call, new() { Model = call.NativeModel, Input = text,
            AdditionalProperties = call.ProviderId is TTSReaderProvider.Id or WavenAIProvider.Id or OVHcloudProvider.Id or VogentProvider.Id ? SpeechOptions(call, request.AdditionalProperties) : request.AdditionalProperties });
        var id = $"msg_{Guid.NewGuid():N}";
        // Match the legacy attachment representation rather than introducing a Messages audio block type.
        var file = new MessageContentBlock { Type = "document", Title = SpeechFileName(mime),
            Source = new() { Type = "text", Data = $"data:{mime};base64,{audio}", MediaType = mime } };
        MessagesResponse Result(bool done) => new() { Id = id, Type = "message", Role = "assistant",
            Content = done ? [file] : [], StopReason = done ? "end_turn" : null, Metadata = done ? metadata : null };
        if (request.Stream == true) await call.WriteMessagesStreamAsync(Parts());
        else await call.WriteAsync(Result(true));

        async IAsyncEnumerable<MessageStreamPart> Parts()
        {
            await Task.CompletedTask;
            yield return new() { Type = "message_start", Message = Result(false) };
            yield return new() { Type = "content_block_start", Index = 0, ContentBlock = file };
            yield return new() { Type = "content_block_stop", Index = 0 };
            yield return new() { Type = "message_delta", Delta = new() { StopReason = "end_turn" } };
            yield return new() { Type = "message_stop", Metadata = metadata };
        }
    }

    private static string SpeechFileName(string mime) => $"speech.{(mime is "audio/mpeg" or "audio/mp3" ? "mp3" : "wav")}";

    private static async Task<(string Base64, string MediaType, Dictionary<string, JsonElement>? Metadata)> ReadInlineSpeechAsync(GatewayCall call,
        AudioSpeechRequest request, bool stream = false, JsonElement? googleChatOptions = null)
    {
        if (googleChatOptions is not null) Need(request.Input, "input");
        if (call.ProviderId is "mayaresearch" or "navana" && request.ResponseFormat is null) request.ResponseFormat = "wav";
        using var upstream = googleChatOptions is { } options && call.Get<ISpeechProvider>() is GoogleGeminiProvider google
            ? await google.SpeakChatAsync(request, options, call.Ct) : await SpeakAsync(call, request, stream);
        var mediaType = AudioType(upstream);
        await using var source = await upstream.Content.ReadAsStreamAsync(call.Ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (await source.ReadAsync(chunk, call.Ct) is > 0 and var size)
        {
            if (buffer.Length + size > MaxMediaBytes) throw new IOException("Audio output is too large.");
            buffer.Write(chunk, 0, size);
        }
        if (buffer.Length == 0) throw new IOException("The upstream returned no audio.");
        ObserveDeliveredSpeech(call, upstream, request.Input);
        if (call.ProviderId == "khayaai" && mediaType == "audio/mp3") mediaType = "audio/mpeg";
        var metadata = (upstream as SpeechProviderResponse)?.ProviderMetadata;
        if (call.ProviderId is VUILabsProvider.Id or ShihabProvider.Id or SmAIProvider.Id or InferencePortAIProvider.Id or SawtakArabiProvider.Id or FluenceProvider.Id)
            call.ObserveUsage((upstream as SpeechProviderResponse)?.Usage, GatewayPricing.Cost(metadata));
        else if (NativeAudioUsage(call) || call.ProviderId is LinkeAIProvider.Id or AthanLabProvider.Id or AishaAIProvider.Id or AlbastarProvider.Id or VoicefinderProvider.Id or VoicesAzProvider.Id) call.ObserveUsage((upstream as SpeechProviderResponse)?.Usage);
        else if (call.ProviderId == CheaperInferenceProvider.Id)
            call.ObserveUsage(new { input_characters = request.Input.Length, output_audio_bytes = buffer.Length }, GatewayPricing.Cost(metadata));
        else if (call.ProviderId == GiggyProvider.Id) ObserveGiggySpeech(call, upstream);
        else if (call.ProviderId is FastRouterProvider.Id or MiniMaxProvider.Id or OlaverseLabProvider.Id or CuddlerProvider.Id or TrueOpenProvider.Id or GPUtwProvider.Id)
        {
            metadata = GatewayPricing.Speech(call, metadata, null);
            ObserveProviderSpeech(call, metadata);
        }
        else if (call.ProviderId == CastReaderProvider.Id) ObserveCastReaderSpeech(call, metadata);
        else if (SynchronousSpeechMeter(call)) ObserveSynchronousSpeech(call, metadata, buffer.Length);
        else if (call.ProviderId == LynxTtsProvider.Id) call.ObserveUsage(LynxTtsProvider.UsageForTelemetry(metadata));
        return (Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length), mediaType, metadata);
    }
}
