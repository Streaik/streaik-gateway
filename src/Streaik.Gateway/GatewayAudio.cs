using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Core.Models;
using Streaik.OpenAI.Models;
using Streaik.Providers;
using Streaik.Providers.FOTOhub;
using Streaik.Providers.BreadTTS;
using Streaik.Providers.OVHcloud;
using Streaik.Providers.WavenAI;
using Streaik.Providers.XVoice;
using Streaik.Providers.KhayaAI;
using Streaik.Providers.Navana;
using Streaik.Providers.MayaResearch;
using Streaik.Providers.RewindAI;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private static async Task NativeSpeechAsync(HttpContext context)
    {
        using var document = await ReadAsync<JsonDocument>(context, Web);
        var body = document.RootElement;
        if (MediaHttp.String(body, "model") is { } consoleModel && consoleModel.StartsWith(OpenCodeConsoleProvider.Id + "/", StringComparison.Ordinal))
        {
            var console = new GatewayCall(context, consoleModel);
            using var speech = await console.Require<INativeAudioSpeechProvider>().SpeakNativeAsync(console.NativeModel, body, console.Headers, console.Ct);
            if (speech.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                StartMediaStream(console);
                await foreach (var item in NativeHttp.ReadSseAsync<JsonElement>(speech, Web, _ => false, console.Ct))
                {
                    await GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(item, Web), null, console.Ct);
                    if (MediaHttp.String(item, "type") != "speech.audio.done") continue;
                    var usage = MediaHttp.Property(item, "usage");
                    console.ObserveUsage(usage, GatewayPricing.Reported(console.ProviderId, usage));
                    return;
                }
                throw new IOException("OpenCode ended the speech stream before its final event.");
            }
            await WriteRawAudioResponseAsync(context, speech, console.Ct);
            return;
        }
        if (MediaHttp.String(body, "model") is { } model && model.StartsWith(BreadTTSProvider.Id + "/", StringComparison.Ordinal))
        {
            var native = new GatewayCall(context, model);
            var provider = (BreadTTSProvider)native.Require<ISpeechProvider>();
            var sse = MediaHttp.String(body, "stream_format") == "sse";
            if (sse)
            {
                if (body.TryGetProperty("delivery", out var delivery) && (delivery.ValueKind != JsonValueKind.String || delivery.GetString() != "bytes"))
                    throw new ContractException("BreadTTS speech SSE requires bytes delivery.", 422);
                var fields = JsonNode.Parse(body.GetRawText())!.AsObject();
                fields["stream_format"] = "audio";
                body = JsonSerializer.SerializeToElement(fields, Web);
            }
            using var response = await provider.SpeakNativeAsync(native.NativeModel, body, native.Headers, native.Ct);
            if (sse)
            {
                _ = AudioType(response);
                ForwardBreadHeaders(context, response, nativeSpeech: true);
                StartMediaStream(native);
                await using var audio = await response.Content.ReadAsStreamAsync(native.Ct);
                var bytes = new byte[16384];
                while (await audio.ReadAsync(bytes, native.Ct) is > 0 and var length)
                    await GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(new AudioSpeechStreamDelta
                        { Audio = Convert.ToBase64String(bytes, 0, length) }, Web), null, native.Ct);
                await GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(new AudioSpeechStreamDone(), Web), null, native.Ct);
            }
            else await WriteBreadMediaAsync(context, response, native.Ct, nativeSpeech: true);
            return;
        }
        if (MediaHttp.String(body, "model")?.Split('/', 2)[0] is TarkaProvider.Id or KittenMLProvider.Id
            && MediaHttp.Property(body, "voice") is { ValueKind: JsonValueKind.Object } voice)
        {
            var fields = JsonObject.Create(body)!;
            fields["voice"] = MediaHttp.String(voice, "id") ?? throw new ContractException("A voice ID is required.");
            body = JsonSerializer.SerializeToElement(fields, Web);
        }
        var (request, structured) = ReadSpeech<AudioSpeechRequest>(body, "input");
        var call = new GatewayCall(context, request.Model);
        CheckStructuredSpeech(call, structured);
        if (structured && call.ProviderId == CicoraProvider.Id)
            (request.AdditionalProperties ??= new())["input"] = JsonSerializer.Deserialize<JsonElement>(request.Input);
        request.Model = call.NativeModel;
        if (call.ProviderId == LynxTtsProvider.Id && request.StreamFormat == "sse")
            throw new ContractException("LynxTTS returns a complete audio file.", 422);
        if (call.Get<ISpeechProvider>() is MihuAIProvider mihu)
        {
            Need(request.Input, "input");
            using var mihuSpeech = await mihu.SpeakNativeAsync(call.NativeModel, body, call.Headers, call.Ct);
            await WriteRawAudioResponseAsync(context, mihuSpeech, call.Ct, (mihuSpeech as SpeechProviderResponse)?.ResponseHeaders);
            return;
        }
        if (call.Get<INativeAudioSpeechProvider>() is { } nativeSpeech)
        {
            if (request.StreamFormat != "sse")
            {
                if (nativeSpeech is not (Streaik.Providers.NeuronAI.NeuronAIProvider or CastReaderProvider)) Need(request.Input, "input");
                using var response = await nativeSpeech.SpeakNativeAsync(call.NativeModel, body, call.Headers, call.Ct);
                var captured = nativeSpeech is Streaik.Providers.Hoppou.HoppouProvider or Streaik.Providers.NeuronAI.NeuronAIProvider
                    or Streaik.Providers.Aderra.AderraProvider or Streaik.Providers.Speko.SpekoProvider or CheaperInferenceProvider or SperoProvider or AudomeProvider or CastReaderProvider
                    ? (response as SpeechProviderResponse)?.ResponseHeaders : null;
                await WriteRawAudioResponseAsync(context, response, call.Ct, captured);
                if (nativeSpeech is FOTOhubProvider && response is SpeechProviderResponse fotoSpeech)
                    call.ObserveUsage(fotoSpeech.Usage, GatewayPricing.Cost(fotoSpeech.ProviderMetadata));
                if (call.ProviderId is CheaperInferenceProvider.Id or AudomeProvider.Id or HopscotchLabsProvider.Id or NRouterProvider.Id)
                    call.ObserveUsage(new { input_characters = request.Input.Length }, GatewayPricing.Cost((response as SpeechProviderResponse)?.ProviderMetadata));
                if (nativeSpeech is SperoProvider) ObserveSperoSpeech(call, response);
                if (nativeSpeech is GPUtwProvider) ObserveProviderSpeech(call, (response as SpeechProviderResponse)?.ProviderMetadata);
                if (nativeSpeech is CastReaderProvider) ObserveCastReaderSpeech(call, (response as SpeechProviderResponse)?.ProviderMetadata);
                return;
            }
            if (nativeSpeech is not IStreamingSpeechProvider)
                throw new ContractException("This provider does not support HTTP speech SSE.", 422);
        }
        // Evom Labs SSE is always PCM16; use the binary endpoint when the OpenAI-shaped request asks for a container.
        if (request.StreamFormat == "sse" && call.ProviderId == EvomLabsRegistration.Id && request.ResponseFormat is not ("pcm" or "pcm16" or "audio/pcm"))
        {
            using var audio = await SpeakAsync(call, request);
            _ = AudioType(audio);
            StartMediaStream(call);
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            await using var source = await audio.Content.ReadAsStreamAsync(call.Ct);
            var chunk = new byte[16384];
            while (await source.ReadAsync(chunk, call.Ct) is > 0 and var length)
                await GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(new AudioSpeechStreamDelta
                    { Audio = Convert.ToBase64String(chunk, 0, length) }, Web), null, call.Ct);
            await GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(new AudioSpeechStreamDone(), Web), null, call.Ct);
            return;
        }
        if (request.StreamFormat == "sse" && call.ProviderId != XVoiceProvider.Id && call.Get<IStreamingSpeechEventsProvider>() is { } events)
        {
            await foreach (var part in events.StreamSpeechAsync(request, call.Headers, call.Ct).WithCancellation(call.Ct))
            {
                if (part is SpeechStreamStartPart)
                {
                    StartMediaStream(call);
                    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                }
                else if (part is SpeechAudioPart { Audio.Length: > 0 } audio)
                    await GatewayCall.WriteFrameAsync(context.Response, SerializeSpeechEvent(new AudioSpeechStreamDelta { Audio = audio.Audio }, audio.ProviderMetadata),
                        call.ProviderId == SarashinaProvider.Id ? "speech.audio.delta" : null, call.Ct);
                else if (part is SpeechFinishPart finish)
                {
                    if (call.ProviderId == KittenMLProvider.Id && finish.ProviderMetadata?.GetValueOrDefault(call.ProviderId) is { ValueKind: JsonValueKind.Object } terminal)
                    {
                        await GatewayCall.WriteFrameAsync(context.Response, terminal.GetRawText(), null, call.Ct);
                        call.ObserveUsage(MediaHttp.NativeUsage(terminal));
                        continue;
                    }
                    if (call.ProviderId == MiniMaxProvider.Id)
                        finish.ProviderMetadata = GatewayPricing.Speech(call, finish.ProviderMetadata, null);
                    var done = new AudioSpeechStreamDone();
                    if (call.ProviderId == XiaomiMIMOProvider.Id) done.Usage = XiaomiMIMOProvider.OpenAISpeechUsage(finish.Usage);
                    else if (call.ProviderId is "edgespeak" or "aihubmix" or "hostyourai" or NoirdocProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id or Streaik.Providers.Requesty.RequestyProvider.Id or SarashinaProvider.Id
                        && finish.ProviderMetadata?.TryGetValue(call.ProviderId, out var native) == true
                        && native.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                        done.Usage = usage.Deserialize<AudioSpeechUsage>(Web);
                    await GatewayCall.WriteFrameAsync(context.Response, SerializeSpeechEvent(done, finish.ProviderMetadata),
                        call.ProviderId == SarashinaProvider.Id ? "speech.audio.done" : null, call.Ct);
                    if (call.ProviderId is MiniMaxProvider.Id or OlaverseLabProvider.Id) ObserveProviderSpeech(call, finish.ProviderMetadata);
                    else call.ObserveUsage(done.Usage, GatewayPricing.Cost(finish.ProviderMetadata));
                }
            }
            return;

            string SerializeSpeechEvent<T>(T frame, Dictionary<string, JsonElement>? metadata)
            {
                if (call.ProviderId == SarashinaProvider.Id && metadata?.GetValueOrDefault(SarashinaProvider.Id) is { ValueKind: JsonValueKind.Object } speech)
                    return speech.GetRawText();
                if (call.ProviderId is not (OlaverseLabProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id or Streaik.Providers.Requesty.RequestyProvider.Id or Token360Provider.Id
                        or NoirdocProvider.Id or Streaik.Providers.TrueFoundry.TrueFoundryProvider.Id or Streaik.Providers.TensorX.TensorXProvider.Id or Streaik.Providers.OrqRouter.OrqRouterProvider.Id)
                    || metadata?.GetValueOrDefault(call.ProviderId) is not { ValueKind: JsonValueKind.Object } raw)
                    return JsonSerializer.Serialize(frame, Web);
                var wire = JsonSerializer.SerializeToNode(frame, Web)!.AsObject();
                foreach (var field in raw.EnumerateObject())
                    if (!wire.ContainsKey(field.Name)) wire[field.Name] = MediaHttp.Copy(field.Value);
                return wire.ToJsonString(Web);
            }
        }
        if (request.StreamFormat == "sse" && call.Get<IStreamingSpeechProvider>() is { } streaming)
        {
            if (call.ProviderId is not (VoiceLabProvider.Id or SuperAgentsLabsProvider.Id or VOXOProvider.Id)) Need(request.Input, "input");
            using var binary = await streaming.SpeakStreamingAsync(request, call.Headers, call.Ct);
            if (binary.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                StartMediaStream(call);
                context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                await binary.Content.CopyToAsync(context.Response.Body, call.Ct);
                return;
            }
            _ = AudioType(binary);
            if (call.ProviderId == SonexLabsRegistration.Id) ForwardSonexSpeechHeaders(context, binary);
            if (call.ProviderId == RayaProvider.Id) ForwardMediaHeaders(context, RayaProvider.AudioHeaders(binary), includeDisposition: false);
            if (binary is SpeechProviderResponse { ResponseHeaders: { } captured } && call.ProviderId == Streaik.Providers.Hoppou.HoppouProvider.Id)
                ForwardMediaHeaders(context, captured, includeDisposition: false);
            if (HttpSpeechProvider(call) && binary is SpeechProviderResponse { ResponseHeaders: { } streamHeaders })
                ForwardMediaHeaders(context, streamHeaders, includeDisposition: false);
            if (call.ProviderId == ShihabProvider.Id && binary is SpeechProviderResponse shihab)
                call.ObserveUsage(shihab.Usage, GatewayPricing.Cost(shihab.ProviderMetadata));
            StartMediaStream(call);
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            await using var source = await binary.Content.ReadAsStreamAsync(call.Ct);
            var chunk = new byte[16384];
            long delivered = 0;
            while (await source.ReadAsync(chunk, call.Ct) is > 0 and var length)
            {
                delivered += length;
                ObserveDeliveredSpeech(call, binary, request.Input);
                await GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(new AudioSpeechStreamDelta
                    { Audio = Convert.ToBase64String(chunk, 0, length) }, Web), null, call.Ct);
            }
            if (call.ProviderId == PlotWeaverProvider.Id) PlotWeaverProvider.CompletePcm(binary, delivered);
            if (call.ProviderId == VUILabsProvider.Id && binary is SpeechProviderResponse completedLuna)
                call.ObserveUsage(completedLuna.Usage, GatewayPricing.Cost(completedLuna.ProviderMetadata));
            var terminal = (HttpSpeechProvider(call) || call.ProviderId is LLM4AgentsProvider.Id or FastRouterProvider.Id or SudoRouterProvider.Id or CuddlerProvider.Id or TrueOpenProvider.Id)
                && binary is SpeechProviderResponse { ProviderMetadata: { } metadata }
                ? JsonSerializer.Serialize(new { type = "speech.audio.done", providerMetadata = call.ProviderId == FastRouterProvider.Id
                    ? GatewayPricing.Speech(call, metadata, null) : metadata }, Web)
                : JsonSerializer.Serialize(new AudioSpeechStreamDone(), Web);
            await GatewayCall.WriteFrameAsync(context.Response, terminal, null, call.Ct);
            if (call.ProviderId == LLM4AgentsProvider.Id && GatewayPricing.Cost((binary as SpeechProviderResponse)?.ProviderMetadata) is { } cost)
                call.ObserveUsage(null, cost);
            if (call.ProviderId == SperoProvider.Id) ObserveSperoSpeech(call, binary);
            if (call.ProviderId == GiggyProvider.Id) ObserveGiggySpeech(call, binary);
            if (call.ProviderId is PlotWeaverProvider.Id or FastRouterProvider.Id or CuddlerProvider.Id or TrueOpenProvider.Id or GPUtwProvider.Id) ObserveProviderSpeech(call, (binary as SpeechProviderResponse)?.ProviderMetadata);
            return;
        }
        if (request.StreamFormat == "sse" && call.ProviderId == MurmelProvider.Id)
            throw new ContractException("Murmel synthesis is batch-only.", 422);
        var voicelyBinaryStream = call.ProviderId == VoicelyProvider.Id
            && (request.StreamFormat == "audio" || MediaHttp.Property(body, "stream").ValueKind == JsonValueKind.True);
        using var upstream = call.Get<ISpeechProvider>() switch
        {
            PlotWeaverProvider plot when request.StreamFormat == "audio" => await plot.SpeakStreamingAsync(request, call.Headers, call.Ct),
            SoynadeProvider soynade when request.StreamFormat == "audio" => await soynade.SpeakStreamingAsync(request, call.Headers, call.Ct),
            VUILabsProvider luna when request.StreamFormat == "audio" => await luna.SpeakStreamingAsync(request, call.Headers, call.Ct),
            SawtakArabiProvider sawtak when request.StreamFormat == "audio" => await sawtak.SpeakStreamingAsync(request, call.Headers, call.Ct),
            VoicelyProvider voicely when voicelyBinaryStream => await voicely.SpeakStreamingAsync(request, call.Headers, call.Ct),
            VakyamProvider vakyam when request.StreamFormat == "audio" => await vakyam.SpeakStreamingAsync(request, call.Headers, call.Ct),
            MsingiAIProvider msingi when request.StreamFormat == "audio" || MediaHttp.Property(body, "stream").ValueKind == JsonValueKind.True
                => await msingi.SpeakStreamingAsync(request, call.Headers, call.Ct),
            WavenAIProvider waven => await waven.SpeakOpenAIAsync(request, call.Headers, call.Ct),
            XVoiceProvider xvoice => await xvoice.SpeakNativeAsync(request, call.Headers, call.Ct),
            MayaResearchProvider maya => await maya.SpeakStreamingAsync(request, call.Headers, call.Ct),
            FastInfraProvider fastInfra when request.StreamFormat == "audio" => await fastInfra.SpeakStreamingAsync(request, call.Headers, call.Ct),
            _ => await SpeakAsync(call, request)
        };
        var type = upstream.Content.Headers.ContentType?.MediaType;
        if (call.ProviderId == SonexLabsRegistration.Id) ForwardSonexSpeechHeaders(context, upstream);
        if (call.ProviderId == RayaProvider.Id) ForwardMediaHeaders(context, RayaProvider.AudioHeaders(upstream), includeDisposition: false);
        if (call.ProviderId is EvomLabsRegistration.Id or ZeligateRegistration.Id)
            foreach (var header in new[] { "X-OriAgent-Format", "X-OriAgent-Sample-Rate", "X-OriAgent-Chars-Deducted", "x-zeli-voice" })
                if (upstream.Headers.TryGetValues(header, out var values)) context.Response.Headers[header] = string.Join(", ", values);
        if (call.ProviderId == GrundenProvider.Id && upstream.Headers.TryGetValues(GrundenProvider.SpeechLabel, out var labels)
            && labels.Any(label => label.Equals("true", StringComparison.OrdinalIgnoreCase)))
            context.Response.Headers[GrundenProvider.SpeechLabel] = "true";
        if (type == "text/event-stream" && call.ProviderId == XVoiceProvider.Id) StartMediaStream(call);
        context.Response.ContentType = type == "text/event-stream" ? type : AudioType(upstream, allowZip: call.ProviderId == "edgespeak");
        if (call.ProviderId == CicoraProvider.Id)
            foreach (var header in new[] { "X-Audio-Sample-Rate", "X-Audio-Channels" })
                if (upstream.Headers.TryGetValues(header, out var values)) context.Response.Headers[header] = values.Single();
        if ((HttpSpeechProvider(call) || call.ProviderId == InferencePortAIProvider.Id) && upstream is SpeechProviderResponse { ResponseHeaders: { } nativeHeaders })
        {
            ForwardMediaHeaders(context, nativeHeaders, includeDisposition: call.ProviderId is HasabProvider.Id or OpenSpeechProvider.Id);
            context.Response.ContentType = upstream.Content.Headers.ContentType?.ToString();
            if (upstream.Headers.CacheControl is { } cache) context.Response.Headers.CacheControl = cache.ToString();
        }
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (voicelyBinaryStream || call.ProviderId is PlotWeaverProvider.Id or CicoraProvider.Id or SoynadeProvider.Id or VOXOProvider.Id || call.ProviderId is (SarashinaProvider.Id or ShisaAIProvider.Id or SawtakArabiProvider.Id or VUILabsProvider.Id or FluenceProvider.Id) && request.StreamFormat == "audio"
            || call.ProviderId == FastInfraProvider.Id && upstream is SpeechProviderResponse { ResponseHeaders: { } fastHeaders }
            && fastHeaders.GetValueOrDefault("X-Speech-Stream") == "1")
        {
            await using var source = await upstream.Content.ReadAsStreamAsync(call.Ct);
            var chunk = new byte[16384];
            long delivered = 0;
            while (await source.ReadAsync(chunk, call.Ct) is > 0 and var length)
            {
                delivered += length;
                ObserveDeliveredSpeech(call, upstream, request.Input);
                await context.Response.Body.WriteAsync(chunk.AsMemory(0, length), call.Ct);
                await context.Response.Body.FlushAsync(call.Ct);
            }
            if (call.ProviderId == PlotWeaverProvider.Id) PlotWeaverProvider.CompletePcm(upstream, delivered);
        }
        else await upstream.Content.CopyToAsync(context.Response.Body, call.Ct);
        if (call.ProviderId == VUILabsProvider.Id && upstream is SpeechProviderResponse lunaSpeech)
            call.ObserveUsage(lunaSpeech.Usage, GatewayPricing.Cost(lunaSpeech.ProviderMetadata));
        if (call.ProviderId == LLM4AgentsProvider.Id && GatewayPricing.Cost((upstream as SpeechProviderResponse)?.ProviderMetadata) is { } speechCost)
            call.ObserveUsage(null, speechCost);
        if (call.ProviderId == GiggyProvider.Id) ObserveGiggySpeech(call, upstream);
        if (NativeAudioUsage(call) || call.ProviderId is Db60Provider.Id or LinkeAIProvider.Id or AthanLabProvider.Id or AishaAIProvider.Id or AlbastarProvider.Id or VoicefinderProvider.Id or VoicesAzProvider.Id) call.ObserveUsage((upstream as SpeechProviderResponse)?.Usage);
        if (call.ProviderId is ShihabProvider.Id or SmAIProvider.Id or InferencePortAIProvider.Id or FluenceProvider.Id or SawtakArabiProvider.Id && upstream is SpeechProviderResponse spoken)
            call.ObserveUsage(spoken.Usage, GatewayPricing.Cost(spoken.ProviderMetadata));
        if (call.ProviderId is PlotWeaverProvider.Id or FastRouterProvider.Id or MiniMaxProvider.Id or OlaverseLabProvider.Id or CuddlerProvider.Id or TrueOpenProvider.Id)
            ObserveProviderSpeech(call, (upstream as SpeechProviderResponse)?.ProviderMetadata);
        if (SynchronousSpeechMeter(call)) ObserveSynchronousSpeech(call, (upstream as SpeechProviderResponse)?.ProviderMetadata, upstream.Content.Headers.ContentLength);
        else if (call.ProviderId == LynxTtsProvider.Id) call.ObserveUsage(LynxTtsProvider.UsageForTelemetry((upstream as SpeechProviderResponse)?.ProviderMetadata));
    }

    private static async Task SpeechAsync(HttpContext context)
    {
        var (request, structured) = await ReadSpeechAsync<SpeechRequest>(context, "text");
        var call = new GatewayCall(context, request.Model);
        CheckStructuredSpeech(call, structured);
        var options = SpeechOptions(call, request.ProviderOptions);
        if (request.Language is { } language && call.ProviderId is not (ElizaProvider.Id or FeatherlessProvider.Id or VogentProvider.Id or BreadTTSProvider.Id or OpenAdapterProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id or NavyAIProvider.Id) && (call.ProviderId is "deapi" or "evolinkai" or PreAPIProvider.Id or TokenLabProvider.Id || call.Get<IStreamingSpeechEventsProvider>() is not null
                || call.ProviderId is Streaik.Providers.InferenceClub.InferenceClubProvider.Id or InferenceAPIsProvider.Id
                || call.Get<IChatAudioRoutingProvider>()?.IsSpeechModel(call.NativeModel) == true))
        {
            if (call.ProviderId == NavanaProvider.Id) NativeVideoMedia.Default(options ??= new(), "lang", language);
            else if (call.ProviderId is VoicelyProvider.Id or GiggyProvider.Id) NativeVideoMedia.Default(options ??= new(), "language_code", language);
            else if (call.ProviderId == VoiceMakerProvider.Id || HttpSpeechProvider(call)) NativeVideoMedia.Default(options ??= new(), "language", language);
            else if (call.ProviderId is TTSReaderProvider.Id or PreAPIProvider.Id) NativeMediaOptions.Set(options ??= new(), "language", language);
            else (options ??= new())["language"] = JsonSerializer.SerializeToElement(language, Web);
        }
        if (structured && call.ProviderId == CicoraProvider.Id) (options ??= new())["input"] = JsonSerializer.Deserialize<JsonElement>(request.Text);
        var nativeRequest = new AudioSpeechRequest { Model = call.NativeModel, Input = request.Text,
            Voice = request.Voice, ResponseFormat = request.OutputFormat,
            Instructions = call.ProviderId == NexosAIProvider.Id ? null : request.Instructions, Speed = request.Speed,
            AdditionalProperties = options };
        using var upstream = await SpeakAsync(call, nativeRequest);
        var type = AudioType(upstream, allowZip: call.ProviderId == "edgespeak");
        await using var stream = await upstream.Content.ReadAsStreamAsync(call.Ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        while (await stream.ReadAsync(chunk, call.Ct) is > 0 and var length)
        {
            if (buffer.Length + length > MaxMediaBytes) throw new IOException("Audio output is too large.");
            buffer.Write(chunk, 0, length);
        }
        var captured = upstream as SpeechProviderResponse;
        var metadata = captured?.ProviderMetadata;
        var format = call.ProviderId is "google" or "mistral" or "astica" or "unrealspeech" or "edgespeak" or "speechmatics" or "bineric" or "stabilityai" or "cambai" or "addisai" or "murfai" or "resembleai" or "runway" or "speechactors" or "yourvoic" or "vidu" or "voiceai" or "verbatik" or "evolinkai" or "synexa" or GlioProvider.Id or EverypixelLabsProvider.Id or PreAPIProvider.Id or LyravoxProvider.Id
            or VoiceMakerProvider.Id or RewindAIProvider.Id or EvomLabsRegistration.Id or ZeligateRegistration.Id or VivgridProvider.Id
            or AlbastarProvider.Id or VoicefinderProvider.Id or Streaik.Providers.InferenceClub.InferenceClubProvider.Id ? AudioFormatName(type) : request.OutputFormat ?? AudioFormatName(type);
        if (HttpSpeechProvider(call) && metadata?.GetValueOrDefault(call.ProviderId) is { } actual)
            format = MediaHttp.String(actual, "audioFormat") ?? format;
        if (call.ProviderId is "rime" or "neuphonic" or "gradium" or "casedev" or KugelAudioProvider.Id or UVoiceAIProvider.Id or SonexLabsRegistration.Id
            && metadata?.TryGetValue(call.ProviderId, out var native) == true
            && native.ValueKind == JsonValueKind.Object && native.TryGetProperty("audioFormat", out var nativeFormat)
            && nativeFormat.ValueKind == JsonValueKind.String)
            format = nativeFormat.GetString() ?? format;
        var warnings = new List<object>();
        if (call.ProviderId == NavyAIProvider.Id)
        {
            format = AudioFormatName(type);
            if (!string.IsNullOrWhiteSpace(request.Language)) warnings.Add(new { type = "unsupported", feature = "language" });
        }
        if ((FileOnlySpeech(call) || SynchronousSpeechMeter(call)) && call.ProviderId is not (TTSaiProvider.Id or CantoGenProvider.Id or HostinUzProvider.Id) && !string.IsNullOrWhiteSpace(request.Instructions))
            warnings.Add(new { type = "unsupported", feature = "instructions" });
        if (call.ProviderId is TabblyProvider.Id or LyravoxProvider.Id && request.Speed is not null)
            warnings.Add(new { type = "unsupported", feature = "speed" });
        if (call.ProviderId == OpenSpeechProvider.Id)
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (request.OutputFormat is { Length: > 0 } requestedFormat && requestedFormat != format && requestedFormat != type)
                warnings.Add(new { type = "ignored", feature = "outputFormat", message = "OpenSpeech returns the model's native audio format." });
        }
        if (call.ProviderId == CastReaderProvider.Id) context.Response.Headers.CacheControl = "private, no-store";
        if (call.ProviderId == VoicelyProvider.Id)
            warnings.AddRange(VoicelySpeechWarnings(request.Instructions, request.Speed, captured));
        if (call.ProviderId is Streaik.Providers.Hoppou.HoppouProvider.Id or Streaik.Providers.NeuronAI.NeuronAIProvider.Id)
            format = AudioFormatName(type);
        if (call.ProviderId == Streaik.Providers.InferexAI.InferexAIProvider.Id)
        {
            if (metadata?.TryGetValue(call.ProviderId, out var inferex) == true) format = MediaHttp.String(inferex, "format") ?? format;
        }
        if (call.ProviderId is Streaik.Providers.InferexAI.InferexAIProvider.Id or LibertAIProvider.Id or NexosAIProvider.Id or Streaik.Providers.IonRouter.IonRouterProvider.Id)
        {
            if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
            if (!string.IsNullOrWhiteSpace(request.Language)) warnings.Add(new { type = "unsupported", feature = "language" });
        }
        if (call.ProviderId == PawaAIProvider.Id)
        {
            format = AudioFormatName(type);
            if (request.OutputFormat is { Length: > 0 } requested && !requested.Equals(format, StringComparison.OrdinalIgnoreCase))
                warnings.Add(new { type = "ignored", feature = "outputFormat", message = "PawaAI returns MPEG audio." });
            if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
            if (!string.IsNullOrWhiteSpace(request.Language)) warnings.Add(new { type = "unsupported", feature = "language" });
            if (request.Speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });
        }
        if (call.ProviderId == BreadTTSProvider.Id)
        {
            if (metadata?.TryGetValue(BreadTTSProvider.Id, out var bread) == true)
                format = MediaHttp.String(bread, "audioFormat") ?? format;
            if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "ignored", feature = "instructions" });
            if (!string.IsNullOrWhiteSpace(request.Language)) warnings.Add(new { type = "unsupported", feature = "language" });
        }
        if (call.ProviderId is XiaomiMIMOProvider.Id or VogentProvider.Id)
        {
            if (request.Speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });
            if (!string.IsNullOrWhiteSpace(request.Language)) warnings.Add(new { type = "unsupported", feature = "language" });
        }
        if (call.ProviderId == VogentProvider.Id)
        {
            format = AudioFormatName(type);
            if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
            if (VogentProvider.VoiceId(call.NativeModel) is { } voice && !call.NativeModel.Equals("tts/multispeaker", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(request.Voice) && !request.Voice.Trim().Equals(voice, StringComparison.OrdinalIgnoreCase))
                warnings.Add(new { type = "ignored", feature = "voice", reason = "voice is derived from model id" });
        }
        if (call.ProviderId == OVHcloudProvider.Id)
        {
            format = "wav";
            if (!string.IsNullOrWhiteSpace(request.OutputFormat) && !request.OutputFormat.Equals("wav", StringComparison.OrdinalIgnoreCase)
                && !request.OutputFormat.Equals("wave", StringComparison.OrdinalIgnoreCase))
                warnings.Add(new { type = "unsupported", feature = "outputFormat", details = "OVHcloud returns WAV audio." });
            if (request.Speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });
        }
        if (call.ProviderId is WavenAIProvider.Id or OVHcloudProvider.Id or SarvamProvider.Id or NLPCloudProvider.Id or Streaik.Providers.MumeAI.MumeAIProvider.Id
            && !string.IsNullOrWhiteSpace(request.Instructions))
            warnings.Add(new { type = "unsupported", feature = "instructions" });
        if (call.ProviderId == NLPCloudProvider.Id)
        {
            format = AudioFormatName(type);
            if (!string.IsNullOrWhiteSpace(request.Language)) warnings.Add(new { type = "unsupported", feature = "language" });
            if (request.Speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });
            if (request.OutputFormat is { Length: > 0 } requestedFormat && !string.Equals(requestedFormat, format, StringComparison.OrdinalIgnoreCase))
                warnings.Add(new { type = "unsupported", feature = "outputFormat" });
        }
        if (call.ProviderId == WavenAIProvider.Id)
        {
            format = type is "audio/ogg" ? "ogg" : type is "audio/x-wav" or "audio/wave" ? "wav" : AudioFormatName(type);
            if (metadata?.GetValueOrDefault(WavenAIProvider.Id) is { ValueKind: JsonValueKind.Object } nativeBody
                && (MediaHttp.Property(nativeBody, "truncated").ValueKind == JsonValueKind.True
                    || MediaHttp.Property(MediaHttp.Property(nativeBody, "result"), "truncated").ValueKind == JsonValueKind.True))
                warnings.Add(new { type = "other", message = "WavenAI returned partial speech because a later chunk failed." });
        }
        if (call.ProviderId is KugelAudioProvider.Id or UVoiceAIProvider.Id && !string.IsNullOrWhiteSpace(request.Instructions))
            warnings.Add(new { type = "unsupported", feature = "instructions" });
        if (call.ProviderId == UVoiceAIProvider.Id)
        {
            if (!string.IsNullOrWhiteSpace(request.Voice) && !string.Equals(request.Voice.Trim(), UVoiceAIProvider.ModelVoice(call.NativeModel), StringComparison.OrdinalIgnoreCase))
                warnings.Add(new { type = "ignored", feature = "voice", reason = "voice is derived from model id" });
            if (!string.IsNullOrWhiteSpace(request.Language))
                warnings.Add(new { type = "ignored", feature = "language", reason = "language is derived from selected voice model" });
        }
        if (call.ProviderId == ElizaProvider.Id)
        {
            format = AudioFormatName(type);
            if (!string.IsNullOrWhiteSpace(request.OutputFormat) && !string.Equals(request.OutputFormat, format, StringComparison.OrdinalIgnoreCase))
                warnings.Add(new { type = "unsupported", feature = "outputFormat" });
            if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
            if (request.Speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });
            if (!string.IsNullOrWhiteSpace(request.Language)) warnings.Add(new { type = "unsupported", feature = "language" });
        }
        if (call.ProviderId == "evolinkai" && !string.IsNullOrWhiteSpace(request.Instructions))
            warnings.Add(new { type = "unsupported", feature = "instructions" });
        if (call.ProviderId == TTSReaderProvider.Id)
        {
            format = AudioFormatName(type);
            if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
        }
        if (call.ProviderId is "electronhub" or FeatherlessProvider.Id && !string.IsNullOrWhiteSpace(request.Language))
            warnings.Add(new { type = "unsupported", feature = "language" });
        if (call.ProviderId is "azerion" or OpenAdapterProvider.Id)
        {
            if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
            if (!string.IsNullOrWhiteSpace(request.Language)) warnings.Add(new { type = "unsupported", feature = "language" });
        }
        if (call.ProviderId is "casedev" )
        {
            if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
            if (call.ProviderId == "casedev" && request.Speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });
            if (!string.IsNullOrWhiteSpace(request.Voice) && call.NativeModel.Split('/', 2) is [_, var voice] && voice != request.Voice.Trim())
                warnings.Add(new { type = "ignored", feature = "voice", reason = "voice is derived from model id" });
        }
        if (call.ProviderId is "bytez" or Streaik.Providers.SunoAPI.SunoAPIProvider.Id)
        {
            format = BytezSpeechFormat(type);
            if (!string.IsNullOrWhiteSpace(request.Voice)) warnings.Add(new { type = "unsupported", feature = "voice" });
            if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
            if (request.Speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });
            if (!string.IsNullOrWhiteSpace(request.Language)) warnings.Add(new { type = "unsupported", feature = "language" });
            if (!string.IsNullOrWhiteSpace(request.OutputFormat)) warnings.Add(new { type = "unsupported", feature = "outputFormat" });
        }
        if (call.ProviderId == SoynadeProvider.Id && buffer.Length == 0) throw new IOException("Soynade returned no audio.");
        metadata = GatewayPricing.Speech(call, metadata, call.ProviderId == SoynadeProvider.Id ? request.Text.EnumerateRunes().Count() : request.Text?.Length);
        var requestBody = captured?.RequestBody ?? (call.ProviderId == "openai" ? JsonSerializer.SerializeToElement(nativeRequest, MediaHttp.Json) : null);
        await context.Response.WriteAsJsonAsync(new SpeechResponse { Audio = new() {
            Base64 = Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length), MimeType = type, Format = format },
            Warnings = warnings, Usage = captured?.Usage,
            ProviderMetadata = metadata, Request = requestBody is null ? null : new() { Body = requestBody },
            Response = SpeechDetails(call, upstream) }, Web, call.Ct);
        if (NativeAudioUsage(call) || call.ProviderId is VUILabsProvider.Id or InferencePortAIProvider.Id or Db60Provider.Id or LinkeAIProvider.Id or FOTOhubProvider.Id or AthanLabProvider.Id or AishaAIProvider.Id or ShihabProvider.Id or SmAIProvider.Id or AlbastarProvider.Id or VoicefinderProvider.Id or VoicesAzProvider.Id)
            call.ObserveUsage(captured?.Usage, GatewayPricing.Cost(metadata));
        else if (call.ProviderId == SperoProvider.Id) ObserveSperoSpeech(call, upstream);
        else if (call.ProviderId == GiggyProvider.Id) ObserveGiggySpeech(call, upstream);
        else if (call.ProviderId == CastReaderProvider.Id) ObserveCastReaderSpeech(call, metadata);
        else if (SynchronousSpeechMeter(call)) ObserveSynchronousSpeech(call, metadata, buffer.Length);
        else if (call.ProviderId == LynxTtsProvider.Id) call.ObserveUsage(LynxTtsProvider.UsageForTelemetry(metadata));
        else if (call.ProviderId is PlotWeaverProvider.Id or FastRouterProvider.Id or MiniMaxProvider.Id or OlaverseLabProvider.Id or CuddlerProvider.Id or TrueOpenProvider.Id or GPUtwProvider.Id) ObserveProviderSpeech(call, metadata);
        else if (GatewayPricing.Cost(metadata) is { } cost)
            call.ObserveUsage(call.ProviderId == CheaperInferenceProvider.Id ? new { input_characters = request.Text?.Length } : null, cost);
    }

    private static async Task SpeechStreamAsync(HttpContext context)
    {
        var request = await ReadAsync<StreamingSpeechRequest>(context, Web);
        var call = new GatewayCall(context, request.Model);
        if (SynchronousSpeechMeter(call) || call.ProviderId is LynxTtsProvider.Id or CastReaderProvider.Id or BairLabProvider.Id)
            throw new ContractException("This provider returns a complete audio file.", 422);
        if (call.ProviderId == WavenAIProvider.Id) throw new ContractException("WavenAI does not support HTTP speech SSE.", 422);
        if (call.ProviderId == Streaik.Providers.NeuronAI.NeuronAIProvider.Id) throw new ContractException("NeuronAI does not support HTTP speech streaming.", 422);
        if (call.Get<IStreamingSpeechEventsProvider>() is { } events)
        {
            request.Model = call.NativeModel;
            await foreach (var part in events.StreamSpeechAsync(request, call.Headers, call.Ct).WithCancellation(call.Ct))
            {
                if (part is SpeechStreamStartPart) StartMediaStream(call);
                if (part is SpeechResponseMetadataPart responseMetadata) responseMetadata.ModelId = call.Model;
                if (call.ProviderId is "mistral" or MiniMaxProvider.Id && part is SpeechFinishPart completed)
                    completed.ProviderMetadata = GatewayPricing.Speech(call, completed.ProviderMetadata, null);
                await GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(part, Web), null, call.Ct);
                if (part is SpeechFinishPart finish)
                {
                    if (call.ProviderId == MiniMaxProvider.Id) ObserveProviderSpeech(call, finish.ProviderMetadata);
                    else call.ObserveUsage(finish.Usage, GatewayPricing.Cost(finish.ProviderMetadata));
                }
            }
            return;
        }
        var sonex = call.ProviderId == SonexLabsRegistration.Id;
        var acceptsRate = sonex || call.ProviderId is NavanaProvider.Id or MayaResearchProvider.Id or VakyamProvider.Id or HamsaProvider.Id or VoicelyProvider.Id or GiggyProvider.Id
            or Streaik.Providers.PyAI.PyAIProvider.Id or SawtakArabiProvider.Id;
        var cicoraTurns = call.ProviderId == CicoraProvider.Id && request.Text is { Length: > 1 };
        var voxoTurns = call.ProviderId == VOXOProvider.Id && request.Text is { Length: > 0 } parts
            && (parts.Any(p => p?.ProviderOptions != null) || parts.Select(p => p?.Voice ?? request.Voice).Distinct().Count() > 1);
        var dialogue = cicoraTurns || voxoTurns || call.ProviderId == SuperAgentsLabsProvider.Id && SuperAgentsLabsProvider.IsDialogue(call.NativeModel);
        if (request.Text is not { Length: > 0 } || request.Text.Any(x => x?.Text is null || !dialogue && x.ProviderOptions is not null)
            || !dialogue && request.Text.Select(x => x.Voice ?? request.Voice).Distinct().Count() != 1 || !acceptsRate && request.OutputFormat?.Rate is not null)
            throw new ContractException("Streaming speech supports one voice and format per request, without per-part options or a custom rate.");
        var text = string.Concat(request.Text.Select(x => x.Text));
        var options = SpeechOptions(call, request.ProviderOptions);
        if (cicoraTurns) (options ??= new())["input"] = JsonSerializer.SerializeToElement(request.Text.Select(x => new { text = x.Text, voice = x.Voice ?? request.Voice }), Web);
        else if (voxoTurns) VOXOProvider.AddDialogueTurns(request, options ??= new());
        else if (dialogue) SuperAgentsLabsProvider.AddDialogueInputs(request, options ??= new());
        if (acceptsRate && request.OutputFormat?.Rate is { } rate)
        {
            if (rate <= 0 || rate > int.MaxValue || rate != Math.Truncate(rate)) throw new ContractException("Sample rate must be a positive integer.");
            if (call.ProviderId == HamsaProvider.Id)
            {
                if (rate is not (8000 or 16000)) throw new ContractException("Hamsa speech supports 8 kHz or 16 kHz WAV.", 422);
                (options ??= new()).TryAdd("sampleRate", JsonSerializer.SerializeToElement(rate == 8000 ? "8k" : "16k"));
            }
            else if (call.ProviderId == VoicelyProvider.Id)
            {
                var rateFormat = (request.OutputFormat!.Type, rate) switch
                {
                    ("pcm" or "pcm16" or "audio/pcm", 16000) => "pcm_16000",
                    ("pcm" or "pcm16" or "audio/pcm", 24000) => "pcm_24000",
                    ("mp3" or "audio/mpeg", 44100) => "mp3_44100_128",
                    ("mulaw" or "audio/basic", 8000) => "ulaw_8000",
                    ("pcm_16000", 16000) => "pcm_16000",
                    ("pcm_24000", 24000) => "pcm_24000",
                    ("mp3_44100_128", 44100) => "mp3_44100_128",
                    ("ulaw_8000", 8000) => "ulaw_8000",
                    _ => throw new ContractException("Voicely does not support this HTTP audio format and sample rate combination.", 422)
                };
                NativeVideoMedia.Default(options ??= new(), "output_format", rateFormat);
            }
            else (options ??= new()).TryAdd("sample_rate", JsonSerializer.SerializeToElement((int)rate));
        }
        if ((HttpSpeechProvider(call) || call.ProviderId == MihuAIProvider.Id) && request.Language is { } language)
            NativeVideoMedia.Default(options ??= new(), call.ProviderId switch { NavanaProvider.Id => "lang", VoicelyProvider.Id or GiggyProvider.Id => "language_code", _ => "language" }, language);
        using var upstream = await SpeakAsync(call, new() { Model = call.NativeModel, Input = text,
            Voice = request.Text[0].Voice ?? request.Voice, ResponseFormat = sonex ? null : request.OutputFormat?.Type, Instructions = request.Instructions, Speed = request.Speed,
            AdditionalProperties = options }, stream: true);
        var type = AudioType(upstream);
        StartMediaStream(call);
        await Part(new SpeechStreamStartPart { Warnings = call.ProviderId == VoicelyProvider.Id
            ? VoicelySpeechWarnings(request.Instructions, request.Speed, upstream as SpeechProviderResponse)
            : sonex && request.OutputFormat?.Type is { } requested && requested is not ("wav" or "audio/wav")
            ? [new { type = "unsupported", feature = "outputFormat", details = "Panini streams WAV audio." }] : [] });
        var response = SpeechDetails(call, upstream);
        await Part(new SpeechResponseMetadataPart { ModelId = response.ModelId, Timestamp = response.Timestamp,
            Headers = response.Headers, Body = response.Body });
        await using var stream = await upstream.Content.ReadAsStreamAsync(call.Ct);
        var chunk = new byte[16384];
        var format = call.ProviderId is "google" or "unrealspeech" or "bineric" or "cambai" or "addisai" or "runway" or "speechactors" or "yourvoic" or "vidu" or "voiceai" or ElizaProvider.Id or VivgridProvider.Id or VultrProvider.Id ? AudioFormatName(type) : request.OutputFormat?.Type ?? AudioFormatName(type);
        if (call.ProviderId is "casedev" or KugelAudioProvider.Id or UVoiceAIProvider.Id
            && (upstream as SpeechProviderResponse)?.ProviderMetadata?.TryGetValue(call.ProviderId, out var native) == true
            && native.TryGetProperty("audioFormat", out var nativeFormat) && nativeFormat.ValueKind == JsonValueKind.String)
            format = nativeFormat.GetString() ?? format;
        if (call.ProviderId is "bytez" or Streaik.Providers.SunoAPI.SunoAPIProvider.Id) format = BytezSpeechFormat(type);
        if (call.ProviderId is TTSReaderProvider.Id or PawaAIProvider.Id or RewindAIProvider.Id or Streaik.Providers.Hoppou.HoppouProvider.Id)
            format = AudioFormatName(type);
        if (sonex) format = "wav";
        double? actualRate = null;
        if ((HttpSpeechProvider(call) || call.ProviderId == MihuAIProvider.Id) && (upstream as SpeechProviderResponse)?.ProviderMetadata?.GetValueOrDefault(call.ProviderId) is { } actual)
        {
            format = MediaHttp.String(actual, "audioFormat") ?? format;
            if (MediaHttp.Property(actual, "sampleRate") is { ValueKind: JsonValueKind.Number } nativeRate && nativeRate.TryGetDouble(out var hz)) actualRate = hz;
        }
        long delivered = 0;
        while (await stream.ReadAsync(chunk, call.Ct) is > 0 and var length)
        {
            delivered += length;
            ObserveDeliveredSpeech(call, upstream, text);
            await Part(new SpeechAudioPart { Audio = Convert.ToBase64String(chunk, 0, length), AudioFormat = new() { Type = format, Rate = actualRate } });
        }
        if (call.ProviderId == PlotWeaverProvider.Id) PlotWeaverProvider.CompletePcm(upstream, delivered);
        var metadata = GatewayPricing.Speech(call, (upstream as SpeechProviderResponse)?.ProviderMetadata, call.ProviderId == SoynadeProvider.Id ? null : text.Length);
        var nativeUsage = call.ProviderId is VUILabsProvider.Id or PlotWeaverProvider.Id or ShihabProvider.Id or SmAIProvider.Id ? (upstream as SpeechProviderResponse)?.Usage : null;
        var usage = nativeUsage is { ValueKind: JsonValueKind.Object } counters ? new StreamingSpeechUsage
        {
            Raw = counters.Deserialize<Dictionary<string, JsonElement>>(),
            InputCharacters = MediaHttp.Property(counters, call.ProviderId == VUILabsProvider.Id ? "billable_characters" : call.ProviderId is ShihabProvider.Id or PlotWeaverProvider.Id ? "characters" : "input_characters")
                is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) ? count : null
        } : null;
        await Part(new SpeechFinishPart { ProviderMetadata = metadata, Usage = usage });
        if (call.ProviderId == SoynadeProvider.Id) return; // Settled on the first audio chunk, including interrupted requests.
        if (call.ProviderId == VOXOProvider.Id && upstream is SpeechProviderResponse job) call.ObserveUsage(job.Usage);
        if (nativeUsage.HasValue) call.ObserveUsage(nativeUsage, GatewayPricing.Cost(metadata));
        else if (call.ProviderId == SperoProvider.Id) ObserveSperoSpeech(call, upstream);
        else if (call.ProviderId == GiggyProvider.Id) ObserveGiggySpeech(call, upstream);
        else if (call.ProviderId is PlotWeaverProvider.Id or FastRouterProvider.Id or CuddlerProvider.Id or TrueOpenProvider.Id or GPUtwProvider.Id) ObserveProviderSpeech(call, metadata);
        else if (GatewayPricing.Cost(metadata) is { } cost)
            call.ObserveUsage(call.ProviderId == CheaperInferenceProvider.Id ? new { input_characters = text.Length } : null, cost);

        Task Part(StreamingSpeechPart part) => GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(part, Web), null, call.Ct);
    }

    private static ResponseData SpeechDetails(GatewayCall call, HttpResponseMessage upstream)
    {
        var captured = upstream as SpeechProviderResponse;
        return new() { ModelId = call.Model, Timestamp = DateTime.UtcNow, Body = captured?.ResponseBody,
            Headers = captured?.ResponseHeaders ?? (call.ProviderId == "openai" ? NativeHttp.SafeResponseMetadataHeaders(upstream) : null) };
    }

    private static void ObserveSperoSpeech(GatewayCall call, HttpResponseMessage response)
    {
        var count = SperoProvider.Characters(response);
        var seconds = SperoProvider.AudioSeconds(response);
        call.ObserveUsage(count is not null || seconds is not null ? new { input_characters = count, audio_seconds = seconds } : null,
            GatewayPricing.Cost((response as SpeechProviderResponse)?.ProviderMetadata));
    }

    private static object[] VoicelySpeechWarnings(string? instructions, double? speed, SpeechProviderResponse? response)
    {
        var warnings = new List<object>();
        if (!string.IsNullOrWhiteSpace(instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
        if (speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });
        if (response?.ResponseHeaders?.GetValueOrDefault("X-Voicely-Ignored-Parameters") is { Length: > 0 } ignored)
            warnings.Add(new { type = "ignored", message = $"Voicely ignored: {ignored}" });
        return warnings.ToArray();
    }

    private static bool SharedAudioModel(GatewayCall call) => (call.ProviderId, call.NativeModel) is
        ("fotohub", "grok") or (FreedomSpeechProvider.Id, FreedomSpeechProvider.Id);

    private static bool NativeAudioUsage(GatewayCall call) => call.ProviderId is HostinUzProvider.Id or SuprsonicProvider.Id or TTSaiProvider.Id or VoizumProvider.Id or PindoProvider.Id
        or CantoGenProvider.Id or S2SpeechProvider.Id or LearnyaProvider.Id or NeuroBlockProvider.Id or VOXOProvider.Id;

    private static bool FileOnlySpeech(GatewayCall call) => NativeAudioUsage(call) || call.ProviderId is SoniloProvider.Id or FreedomSpeechProvider.Id or VoicesAzProvider.Id or TegeurinAIProvider.Id or EverlitProvider.Id or TabblyProvider.Id or OpenSpeechProvider.Id or AltareProvider.Id or Streaik.Providers.Nodion.NodionProvider.Id
        or LuxiaProvider.Id or NamuProvider.Id or AthanLabProvider.Id or AishaAIProvider.Id or SmAIProvider.Id;
    private static void ObserveDeliveredSpeech(GatewayCall call, HttpResponseMessage response, string text)
    {
        if (call.ProviderId != SoynadeProvider.Id || response is not SpeechProviderResponse { ProviderMetadata: { } metadata }
            || GatewayPricing.Cost(metadata) != null) return;
        var characters = text.EnumerateRunes().Count();
        var priced = GatewayPricing.Speech(call, metadata, characters);
        if (priced?.TryGetValue("gateway", out var gateway) != true) return;
        metadata["gateway"] = gateway;
        call.ObserveUsage(new { input_characters = characters }, GatewayPricing.Cost(metadata));
    }

    private static bool HttpSpeechProvider(GatewayCall call) => FileOnlySpeech(call) || call.ProviderId is VUILabsProvider.Id or VoicefinderProvider.Id or AlbastarProvider.Id
        or SoynadeProvider.Id or NeevCloudProvider.Id
        or KittenMLProvider.Id or QevronProvider.Id
        or SonnaLabsProvider.Id or SuperAgentsLabsProvider.Id
        or MsingiAIProvider.Id
        or Db60Provider.Id or NoirdocProvider.Id
        or ShisaAIProvider.Id
        or HetafProvider.Id or SawtakArabiProvider.Id or FluenceProvider.Id or OyuProvider.Id or BodhanAIProvider.Id or CicoraProvider.Id
        or CastReaderProvider.Id or KhayaAIProvider.Id or PlotWeaverProvider.Id or NavanaProvider.Id or MayaResearchProvider.Id or LibertAIProvider.Id or NexosAIProvider.Id or OpenAdapterProvider.Id or VakyamProvider.Id or HasabProvider.Id or WhissleProvider.Id or IntronProvider.Id or HamsaProvider.Id or BotnoiProvider.Id or SperoProvider.Id or VoicelyProvider.Id or MosesProvider.Id or ReadAloudAIProvider.Id or SuisseSpeechProvider.Id
        or TarkaProvider.Id or Streaik.Providers.PyAI.PyAIProvider.Id or FastInfraProvider.Id or MurmelProvider.Id or GiggyProvider.Id or LyravoxProvider.Id or InferenceAPIsProvider.Id or LynxTtsProvider.Id
        or Streaik.Providers.IonRouter.IonRouterProvider.Id or Streaik.Providers.JassieAI.JassieAIProvider.Id or BairLabProvider.Id or DjeliaProvider.Id or OlaverseLabProvider.Id or ShihabProvider.Id;
    private static bool HttpFileTranscriptionProvider(GatewayCall call) => call.ProviderId is FOTOhubProvider.Id or TegeurinAIProvider.Id or KhayaAIProvider.Id or PlotWeaverProvider.Id or NavanaProvider.Id or Streaik.Providers.Melious.MeliousProvider.Id or NexosAIProvider.Id or HasabProvider.Id or WhissleProvider.Id or IntronProvider.Id or HamsaProvider.Id
        or AquaVoiceProvider.Id or KittenMLProvider.Id or QevronProvider.Id or AIANDProvider.Id or SoynadeProvider.Id
        or ASRGEProvider.Id or CloudRakerProvider.Id or TesseraProvider.Id or Reson8Provider.Id or ReturnZeroProvider.Id
        or FourHzProvider.Id or DuudlagaProvider.Id or VoiceLabProvider.Id or MsingiAIProvider.Id or STTAIProvider.Id or WaveTranscribeProvider.Id or TranscrevoProvider.Id
        or VatisTechProvider.Id or SuperAgentsLabsProvider.Id or MeetWaveProvider.Id or FluenceProvider.Id or OyuProvider.Id or BodhanAIProvider.Id or CicoraProvider.Id
        or Db60Provider.Id or NoirdocProvider.Id
        or DeepScriptProvider.Id or AlbastarProvider.Id or AlphaEdgeProvider.Id or NamuProvider.Id or AishaAIProvider.Id or TarkaProvider.Id or SmAIProvider.Id or ShihabProvider.Id or ShisaAIProvider.Id
        or Streaik.Providers.Thaura.ThauraProvider.Id or BotnoiProvider.Id or SperoProvider.Id or MosesProvider.Id or ReadAloudAIProvider.Id or SuisseSpeechProvider.Id or AirCapsAIProvider.Id
        or FastInfraProvider.Id or MurmelProvider.Id or GiggyProvider.Id or ModulateProvider.Id or InferenceAPIsProvider.Id or SpeechallProvider.Id or AltareProvider.Id
        or Streaik.Providers.Nodion.NodionProvider.Id or BairLabProvider.Id or DjeliaProvider.Id or VoicesAzProvider.Id or FreedomSpeechProvider.Id || NativeAudioUsage(call);

    private static bool SynchronousSpeechMeter(GatewayCall call) => call.ProviderId is LyravoxProvider.Id or InferenceAPIsProvider.Id or AltareProvider.Id;

    private static void ObserveCastReaderSpeech(GatewayCall call, Dictionary<string, JsonElement>? metadata)
    {
        var native = metadata?.GetValueOrDefault(CastReaderProvider.Id) ?? default;
        var usage = MediaHttp.Property(native, "usage");
        var replay = MediaHttp.String(MediaHttp.Property(native, "headers"), "X-Idempotency-Replayed");
        call.ObserveUsage(usage.ValueKind == JsonValueKind.Object ? usage : null,
            string.Equals(replay, "true", StringComparison.OrdinalIgnoreCase) ? new GatewayPrice(0) : GatewayPricing.Cost(GatewayPricing.Speech(call, metadata, null)));
    }

    private static void ObserveProviderSpeech(GatewayCall call, Dictionary<string, JsonElement>? metadata)
    {
        var native = metadata?.GetValueOrDefault(call.ProviderId) ?? default;
        var cost = GatewayPricing.Cost(GatewayPricing.Speech(call, metadata, null));
        if (call.ProviderId is PlotWeaverProvider.Id or FastRouterProvider.Id or OlaverseLabProvider.Id or CuddlerProvider.Id or TrueOpenProvider.Id or GPUtwProvider.Id)
        {
            var usage = MediaHttp.Property(native, "usage");
            if (usage.ValueKind == JsonValueKind.Object || cost is not null)
                call.ObserveUsage(usage.ValueKind == JsonValueKind.Object ? usage : null, cost);
        }
        else if (MediaHttp.Property(MediaHttp.Property(native, "extra_info"), "usage_characters") is { ValueKind: JsonValueKind.Number } characters)
            call.ObserveUsage(new { input_characters = characters }, cost);
    }

    private static void ObserveSynchronousSpeech(GatewayCall call, Dictionary<string, JsonElement>? metadata, long? bytes)
    {
        var usage = MediaHttp.Property(metadata?.GetValueOrDefault(call.ProviderId) ?? default, "usage");
        var characters = MediaHttp.Property(usage, "input_characters");
        call.ObserveUsage(new { input_characters = characters.ValueKind == JsonValueKind.Number ? characters.GetInt32() : (int?)null,
            output_audio_bytes = bytes }, GatewayPricing.Cost(metadata));
    }

    private static void ObserveGiggySpeech(GatewayCall call, HttpResponseMessage response)
    {
        var metadata = (response as SpeechProviderResponse)?.ProviderMetadata;
        var native = metadata?.GetValueOrDefault(GiggyProvider.Id) ?? default;
        if (MediaHttp.Property(native, "input_characters") is { ValueKind: JsonValueKind.Number } characters)
        {
            var credits = MediaHttp.Property(native, "credits_deducted");
            var usage = new Dictionary<string, object> { ["input_characters"] = characters };
            if (credits.ValueKind == JsonValueKind.Number) usage["credits_deducted"] = credits;
            call.ObserveUsage(usage, GatewayPricing.Cost(metadata));
        }
    }

    private static bool UsesBatchAudioMeter(GatewayCall call) => NativeAudioUsage(call) || call.ProviderId is PlotWeaverProvider.Id or GPUtwProvider.Id or GiggyProvider.Id or ModulateProvider.Id or InferenceAPIsProvider.Id or InferencePortAIProvider.Id or ZetaProvider.Id
        or TesseraProvider.Id
        or SoynadeProvider.Id
        or AIANDProvider.Id or QevronProvider.Id or KittenMLProvider.Id
        or RucherioProvider.Id or LunaRouteProvider.Id
        or MsingiAIProvider.Id or STTAIProvider.Id
        or Db60Provider.Id or VatisTechProvider.Id or SuperAgentsLabsProvider.Id or MeetWaveProvider.Id or FluenceProvider.Id
        or ProtoProvider.Id or DeepScriptProvider.Id or AlbastarProvider.Id or VoicesAzProvider.Id or FreedomSpeechProvider.Id
        or AishaAIProvider.Id or TarkaProvider.Id or TegeurinAIProvider.Id or AltareProvider.Id or Streaik.Providers.Nodion.NodionProvider.Id
        or FourHzProvider.Id or DuudlagaProvider.Id or VoiceLabProvider.Id or ShihabProvider.Id or SmAIProvider.Id or WaveTranscribeProvider.Id or TranscrevoProvider.Id;

    private static void ObserveBatchAudio(GatewayCall call, TranscriptionResponse result)
    {
        if (call.ProviderId is CicoraProvider.Id or TesseraProvider.Id)
        {
            call.ObserveUsage(MediaHttp.NativeUsage(result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) ?? default) ?? (object?)result.Usage);
            return;
        }
        if (call.ProviderId is AIANDProvider.Id or QevronProvider.Id or KittenMLProvider.Id or SoynadeProvider.Id or VOXOProvider.Id)
        {
            var body = result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) ?? default;
            call.ObserveUsage(MediaHttp.NativeUsage(body) ?? MediaHttp.NativeUsage(MediaHttp.Property(body, "raw")) ?? (object?)result.Usage,
                GatewayPricing.Cost(result.ProviderMetadata));
            return;
        }
        if (call.ProviderId is RucherioProvider.Id or LunaRouteProvider.Id)
        {
            call.ObserveUsage(result.Usage, call.ProviderId == RucherioProvider.Id ? GatewayPricing.Cost(result.ProviderMetadata) : null);
            return;
        }
        if (call.ProviderId == NRouterProvider.Id)
        {
            var raw = MediaHttp.Property(result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) ?? default, "raw");
            var nativeUsage = MediaHttp.Property(raw, "usage");
            call.ObserveUsage(nativeUsage.ValueKind == JsonValueKind.Object ? nativeUsage : result.Usage, GatewayPricing.Cost(result.ProviderMetadata));
            return;
        }
        if (NativeAudioUsage(call) || call.ProviderId is MsingiAIProvider.Id or STTAIProvider.Id or Db60Provider.Id or ProtoProvider.Id or DeepScriptProvider.Id or AlbastarProvider.Id or VoicesAzProvider.Id)
        {
            call.ObserveUsage(result.Usage);
            return;
        }
        if (call.ProviderId is PlotWeaverProvider.Id or FourHzProvider.Id or DuudlagaProvider.Id or VoiceLabProvider.Id or ShihabProvider.Id or SmAIProvider.Id or WaveTranscribeProvider.Id or TranscrevoProvider.Id or VatisTechProvider.Id or SuperAgentsLabsProvider.Id or MeetWaveProvider.Id or FluenceProvider.Id)
        {
            call.ObserveUsage(result.Usage, GatewayPricing.Cost(result.ProviderMetadata));
            return;
        }
        if (call.ProviderId is TarkaProvider.Id or AishaAIProvider.Id
            && MediaHttp.NativeUsage(result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) ?? default) is { } reported)
        {
            call.ObserveUsage(reported);
            return;
        }
        if (call.ProviderId is TegeurinAIProvider.Id or AltareProvider.Id or InferencePortAIProvider.Id or Streaik.Providers.Nodion.NodionProvider.Id)
        {
            var raw = result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) ?? default;
            var nativeUsage = MediaHttp.Property(raw, "usage");
            call.ObserveUsage(nativeUsage.ValueKind == JsonValueKind.Object ? nativeUsage : result.Usage, GatewayPricing.Cost(result.ProviderMetadata));
            return;
        }
        if (result.DurationInSeconds is not { } seconds)
        {
            if (call.ProviderId is InferenceAPIsProvider.Id or ZetaProvider.Id)
                call.ObserveUsage(new { output_characters = result.Text.Length }, GatewayPricing.Cost(result.ProviderMetadata));
            return;
        }
        var usage = new Dictionary<string, object> { ["audio_seconds"] = seconds };
        if (call.ProviderId == GiggyProvider.Id && result.ProviderMetadata?.GetValueOrDefault(GiggyProvider.Id) is { } native
            && MediaHttp.Property(native, "credits_deducted") is { ValueKind: JsonValueKind.Number } credits)
            usage["credits_deducted"] = credits;
        call.ObserveUsage(usage, GatewayPricing.Cost(result.ProviderMetadata));
    }

    private static Dictionary<string, JsonElement>? SpeechOptions(GatewayCall call, Dictionary<string, JsonElement>? options)
        // PiAPI's native "input" is the task parameter object, not the public speech text field.
        => call.ProviderId == PiAPIProvider.Id ? SelectedOptions(call, options, "model", "response_format", "stream_format", "stream")
            : call.ProviderId is QevronProvider.Id or KittenMLProvider.Id or SoynadeProvider.Id ? SelectedOptions(call, options, "model", "input", "stream_format")
            : call.ProviderId is VOXOProvider.Id or NeevCloudProvider.Id ? SelectedOptions(call, options, "model", "input", "stream_format", "stream")
            : call.ProviderId is NoirdocProvider.Id or Db60Provider.Id or SonnaLabsProvider.Id or SuperAgentsLabsProvider.Id or SawtakArabiProvider.Id or FluenceProvider.Id
                or OyuProvider.Id or BodhanAIProvider.Id or CicoraProvider.Id ? SelectedOptions(call, options, "model", "input", "stream_format", "stream")
            : SynchronousSpeechMeter(call) || call.ProviderId is OlaverseLabProvider.Id or CuddlerProvider.Id or TrueOpenProvider.Id or AlbastarProvider.Id or VoicefinderProvider.Id ? SelectedOptions(call, options, "model", "input", "stream_format", "stream")
            : FileOnlySpeech(call) ? SelectedOptions(call, options, "model", "input", "stream_format")
            : call.ProviderId == GlioProvider.Id ? options is not null && options.TryGetValue(GlioProvider.Id, out var native) ? new() { [GlioProvider.Id] = native } : null
            : call.ProviderId == XVoiceProvider.Id ? SelectedOptions(call, options, "model", "input")
            : call.ProviderId == Streaik.Providers.PyAI.PyAIProvider.Id ? SelectedOptions(call, options, "model", "input", "stream_format")
            : call.Get<INativeAudioSpeechProvider>() is not null ? SelectedOptions(call, options, "model", "input", "stream_format")
             : call.ProviderId is XiaomiMIMOProvider.Id or OpenAdapterProvider.Id or Streaik.Providers.Nabrah.NabrahProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id or Streaik.Providers.NetMind.NetMindProvider.Id or VivgridProvider.Id or Streaik.Providers.JouleCloud.JouleCloudProvider.Id or SarashinaProvider.Id
            ? SelectedOptions(call, options, "model", "input", "stream_format", "stream")
            : call.ProviderId is "async" or "edgespeak" or "respeecher" or "speechmatics" or "rime" or "cometapi" or WavenAIProvider.Id or TTSReaderProvider.Id or EverypixelLabsProvider.Id or CrazyrouterProvider.Id or BreadTTSProvider.Id || call.Get<IStreamingSpeechProvider>() is not null
            ? SelectedOptions(call, options, "model", "input", "response_format", "stream_format", "stream")
            : SelectedOptions(call, options, "model", "input", "voice", "response_format", "stream_format");

    private static async Task<(T Request, bool Structured)> ReadSpeechAsync<T>(HttpContext context, string field) where T : class
    {
        using var document = await ReadAsync<JsonDocument>(context, Web);
        return ReadSpeech<T>(document.RootElement, field);
    }

    private static (T Request, bool Structured) ReadSpeech<T>(JsonElement body, string field) where T : class
    {
        if (body.ValueKind != JsonValueKind.Object) throw new ContractException("Invalid request for this protocol.");
        var input = body.EnumerateObject().LastOrDefault(property => property.Name.Equals(field, StringComparison.OrdinalIgnoreCase));
        try
        {
            if (input.Value.ValueKind != JsonValueKind.Array)
                return (body.Deserialize<T>(Web) ?? throw new JsonException(), false);
            if (MediaHttp.String(body, "model")?.StartsWith(CicoraProvider.Id + "/", StringComparison.OrdinalIgnoreCase) != true && !GoogleGeminiProvider.IsStructuredSpeechInput(input.Value))
                throw new ContractException($"'{field}' must be a valid Google Interactions text input array.");

            // Only the gateway accepts this extension; the protocol DTOs retain their string contracts.
            var normalized = new JsonObject();
            foreach (var property in body.EnumerateObject())
                if (!property.Name.Equals(field, StringComparison.OrdinalIgnoreCase))
                    normalized[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            normalized[field] = input.Value.GetRawText();
            return (normalized.Deserialize<T>(Web) ?? throw new JsonException(), true);
        }
        catch (JsonException) { throw new ContractException("Invalid request for this protocol."); }
    }

    private static void CheckStructuredSpeech(GatewayCall call, bool structured)
    {
        if (structured && call.Get<ISpeechProvider>() is not (GoogleGeminiProvider or CicoraProvider))
            throw new ContractException("Structured speech input is not supported by this provider.");
    }

    private static Task<HttpResponseMessage> SpeakAsync(GatewayCall call, AudioSpeechRequest request, bool stream = false)
    {
        // These providers can use provider-native inputs instead.
        if (call.ProviderId is not ("edgespeak" or VoiceLabProvider.Id or MenaVoiceProvider.Id or BotnoiProvider.Id or CuddlerProvider.Id or SonnaLabsProvider.Id or SuperAgentsLabsProvider.Id or VOXOProvider.Id)
            && !(call.ProviderId == CrazyrouterProvider.Id && CrazyrouterProvider.IsSuno(call.NativeModel))) Need(request.Input, "input");
        if (stream && call.ProviderId == HasabProvider.Id) throw new ContractException("Hasab streaming speech uses a realtime ticket.", 422);
        if (stream && call.ProviderId == SuisseSpeechProvider.Id) throw new ContractException("SuisseSpeech synthesis is batch-only.", 422);
        if (stream && call.ProviderId == SonnaLabsProvider.Id) throw new ContractException("SonnaLabs synthesis is synchronous.", 422);
        if (stream && call.ProviderId == MurmelProvider.Id) throw new ContractException("Murmel synthesis is batch-only.", 422);
        if (stream && call.Get<IStreamingSpeechProvider>() is { } streaming)
            return streaming.SpeakStreamingAsync(request, call.Headers, call.Ct);
        return call.Require<ISpeechProvider>().SpeakAsync(request, call.Headers, call.Ct);
    }

    private static string AudioType(HttpResponseMessage response, bool allowZip = false)
    {
        var type = response.Content.Headers.ContentType?.MediaType;
        return type?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true || type == "application/octet-stream" || allowZip && type == "application/zip"
            ? type : throw new IOException("The upstream did not return audio.");
    }

    private static string AudioFormatName(string type) => type switch
    { "audio/mpeg" => "mp3", "audio/x-wav" => "wav", "audio/ogg" => "opus", "audio/basic" => "mulaw", "application/octet-stream" => "pcm", _ when type.Equals("audio/l16", StringComparison.OrdinalIgnoreCase) => "pcm", _ => type.Split('/')[1] };

    private static string BytezSpeechFormat(string type)
        => type switch { "audio/ogg" => "ogg", "audio/mp4" => "m4a", "audio/wave" => "wav", _ => AudioFormatName(type) };

    private static void ForwardSonexSpeechHeaders(HttpContext context, HttpResponseMessage response)
    {
        foreach (var name in SonexLabsProvider.SpeechHeaders)
            if (response.Headers.TryGetValues(name, out var values)) context.Response.Headers[name] = string.Join(", ", values);
    }

    private static void ObserveAudomeMedia(GatewayCall call, HttpResponseMessage response)
    {
        var usage = AudomeProvider.Usage(default, response);
        if (GatewayPricing.Reported(AudomeProvider.Id, usage) is { } cost) call.ObserveUsage(usage, cost);
    }

    private static async Task NativeTranscriptionAsync(HttpContext context)
    {
        var requested = context.Request.Query["model"].ToString();
        if (context.Request.HasJsonContentType()
            && (context.RequestServices.GetKeyedService<IRawAudioTranscriptionProvider>(DeProcessProvider.Id) is DeProcessProvider
                || context.RequestServices.GetKeyedService<ITranscriptionProvider>(FOTOhubProvider.Id) is FOTOhubProvider
                || context.RequestServices.GetKeyedService<IRawAudioTranscriptionProvider>(BotnoiProvider.Id) is BotnoiProvider
                || context.RequestServices.GetKeyedService<INativeAudioTranscriptionProvider>(CicoraProvider.Id) is CicoraProvider
                || context.RequestServices.GetKeyedService<INativeAudioTranscriptionProvider>(AudomeProvider.Id) is AudomeProvider))
        {
            using var document = await ReadAsync<JsonDocument>(context, Web);
            var body = document.RootElement;
            var qualified = MediaHttp.String(body, "model") ?? requested;
            if (qualified.StartsWith(CicoraProvider.Id + "/", StringComparison.OrdinalIgnoreCase))
            {
                var cicoraCall = new GatewayCall(context, qualified);
                if (cicoraCall.Require<ITranscriptionProvider>() is not CicoraProvider cicoraProvider || body.TryGetProperty("file", out _) || MediaHttp.Property(body, "stream").ValueKind == JsonValueKind.True)
                    throw new ContractException("Cicora requires input_audio and returns a complete transcript.", 422);
                var transcript = await cicoraProvider.TranscribeJsonAsync(cicoraCall.NativeModel, body.Deserialize<Dictionary<string, JsonElement>>()!, cicoraCall.Headers, cicoraCall.Ct);
                ObserveBatchAudio(cicoraCall, transcript);
                await context.Response.WriteAsJsonAsync(transcript.ProviderMetadata![CicoraProvider.Id], Web, cicoraCall.Ct);
                return;
            }
            if (qualified.StartsWith(FOTOhubProvider.Id + "/", StringComparison.OrdinalIgnoreCase))
            {
                var fotoCall = new GatewayCall(context, qualified);
                if (fotoCall.Require<ITranscriptionProvider>() is not FOTOhubProvider foto || body.TryGetProperty("file", out _)
                    || body.TryGetProperty("audio", out _) || MediaHttp.Property(body, "stream").ValueKind == JsonValueKind.True)
                    throw new ContractException("FOTOhub accepts one public HTTPS audio_url and returns a complete transcript.", 422);
                var transcript = await foto.TranscribeUrlAsync(fotoCall.NativeModel, MediaHttp.String(body, "audio_url"),
                    MediaHttp.String(body, "language"), null, fotoCall.Headers, fotoCall.Ct);
                var wire = JsonObject.Create(transcript.ProviderMetadata![FOTOhubProvider.Id])!;
                wire["text"] = transcript.Text;
                wire["providerMetadata"] = JsonSerializer.SerializeToNode(transcript.ProviderMetadata, Web);
                await context.Response.WriteAsJsonAsync(wire, Web, fotoCall.Ct);
                fotoCall.ObserveUsage(transcript.Usage, GatewayPricing.Cost(transcript.ProviderMetadata));
                return;
            }
            if (qualified.StartsWith(AudomeProvider.Id + "/", StringComparison.OrdinalIgnoreCase))
            {
                var audomeCall = new GatewayCall(context, qualified);
                if (audomeCall.Get<INativeAudioTranscriptionProvider>() is not AudomeProvider audome)
                    throw new ContractException("Audome transcription is unavailable.", 422);
                using var upstream = await audome.TranscribeJsonAsync(audomeCall.NativeModel, body, audomeCall.Headers, audomeCall.Ct);
                ObserveAudomeMedia(audomeCall, upstream);
                await WriteRawAudioResponseAsync(context, upstream, audomeCall.Ct, AudomeProvider.ChargeHeaders(upstream));
                return;
            }
            if (!qualified.StartsWith(DeProcessProvider.Id + "/", StringComparison.OrdinalIgnoreCase)
                && !qualified.StartsWith(BotnoiProvider.Id + "/", StringComparison.OrdinalIgnoreCase))
                throw new ContractException("Expected multipart/form-data.", 415);
            var urlCall = new GatewayCall(context, qualified);
            using var urlResult = await (urlCall.Get<IRawAudioTranscriptionProvider>() switch
            {
                DeProcessProvider deprocess => deprocess.TranscribeUrlAsync(urlCall.NativeModel, body, urlCall.Headers, urlCall.Ct),
                BotnoiProvider botnoi => botnoi.TranscribeUrlNativeAsync(urlCall.NativeModel, body, urlCall.Ct),
                _ => throw new ContractException("Expected multipart/form-data.", 415)
            });
            await WriteRawAudioResponseAsync(context, urlResult, urlCall.Ct);
            return;
        }
        if (!context.Request.HasFormContentType && requested.StartsWith(BreadTTSProvider.Id + "/", StringComparison.Ordinal))
        {
            var raw = new GatewayCall(context, requested);
            if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var media)
                || !(media.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true || media.MediaType == "application/octet-stream"))
                throw new ContractException("Expected a raw audio content type.", 415);
            if (context.Request.ContentLength is not > 0) throw new ContractException("A nonempty audio body and Content-Length are required.");
            if (context.Request.ContentLength > MaxMediaBytes) throw new ContractException("Media request is too large.", 413);
            using var response = await ((BreadTTSProvider)raw.Require<INativeAudioTranscriptionProvider>()).TranscribeRawAsync(raw.NativeModel,
                context.Request.Query, context.Request.Body, media.ToString(), context.Request.ContentLength.Value, raw.Headers, raw.Ct);
            await WriteBreadMediaAsync(context, response, raw.Ct);
            return;
        }
        var form = await ReadMediaFormAsync(context);
        var call = new GatewayCall(context, form["model"]);
        if (call.Get<IRawAudioTranscriptionProvider>() is { } rawTranscription)
        {
            using var response = await rawTranscription.TranscribeNativeAsync(call.NativeModel, form, call.Headers, call.Ct);
            if (rawTranscription is AquaVoiceProvider && response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                await response.Content.LoadIntoBufferAsync(call.Ct);
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(Web, call.Ct);
                var nativeUsage = MediaHttp.NativeUsage(body);
                call.ObserveUsage(nativeUsage, AquaVoiceProvider.Cost(nativeUsage ?? default) is { } charge ? new(charge) : null);
            }
            if (rawTranscription is GPUtwProvider or TarkaProvider or FreedomSpeechProvider or NRouterProvider && response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                await response.Content.LoadIntoBufferAsync(25 * 1024 * 1024, call.Ct);
                var transcript = await response.Content.ReadFromJsonAsync<JsonElement>(Web, call.Ct);
                if (rawTranscription is NRouterProvider)
                {
                    var usage = MediaHttp.Property(transcript, "usage");
                    call.ObserveUsage(usage.ValueKind == JsonValueKind.Object ? usage : new { input_audio_bytes = form.Files.GetFile("file")?.Length },
                        NRouterProvider.MediaCost(response) is { } amountNr ? new(amountNr) : null);
                }
                else if (rawTranscription is TarkaProvider && MediaHttp.NativeUsage(transcript) is { } reported) call.ObserveUsage(reported);
                else if (MediaHttp.Property(transcript, "duration") is { ValueKind: JsonValueKind.Number } duration && duration.GetDouble() >= 0)
                    call.ObserveUsage(new { audio_seconds = duration });
            }
            if (rawTranscription is OpenCodeConsoleProvider)
            {
                if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    StartMediaStream(call);
                    await foreach (var item in NativeHttp.ReadSseAsync<JsonElement>(response, Web, _ => false, call.Ct))
                    {
                        await GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(item, Web), null, call.Ct);
                        if (MediaHttp.String(item, "type") != "transcript.text.done") continue;
                        var finalUsage = MediaHttp.Property(item, "usage");
                        call.ObserveUsage(finalUsage, GatewayPricing.Reported(call.ProviderId, finalUsage));
                        return;
                    }
                    throw new IOException("OpenCode ended the transcript stream before its final event.");
                }
                var transcript = await NativeHttp.ReadAsync<JsonElement>(response, Web, call.Ct);
                var metered = MediaHttp.Property(transcript, "usage");
                call.ObserveUsage(metered, GatewayPricing.Reported(call.ProviderId, metered));
                await context.Response.WriteAsJsonAsync(transcript, Web, call.Ct);
                return;
            }
            await WriteRawAudioResponseAsync(context, response, call.Ct,
                rawTranscription is AquaVoiceProvider ? AquaVoiceProvider.ResponseHeaders(response)
                : rawTranscription is Streaik.Providers.NeuronAI.NeuronAIProvider neuron ? neuron.NativeMediaHeaders(response)
                : rawTranscription is SarashinaProvider ? SarashinaProvider.TranscriptionHeaders(response)
                : call.ProviderId == CheaperInferenceProvider.Id ? CheaperInferenceProvider.AudioHeaders(response) : null);
            if (rawTranscription is NRouterProvider && response.Content.Headers.ContentType?.MediaType != "application/json")
                call.ObserveUsage(new { input_audio_bytes = form.Files.GetFile("file")?.Length },
                    NRouterProvider.MediaCost(response) is { } settled ? new(settled) : null);
            if (rawTranscription is HopscotchLabsProvider hopscotch)
                call.ObserveUsage(new { input_audio_bytes = form.Files.GetFile("file")?.Length },
                    await hopscotch.TranscriptionCostAsync(response, call.Ct) is { } amount ? new(amount) : null);
            if (call.ProviderId == CheaperInferenceProvider.Id)
                call.ObserveUsage(new { input_audio_bytes = form.Files.GetFile("file")?.Length, output_bytes = response.Content.Headers.ContentLength },
                    CheaperInferenceProvider.AudioBilledCost(response) is { } billed ? new(billed) : null);
            return;
        }
        var file = form.Files.GetFile("file") ?? (call.ProviderId == ModulateProvider.Id ? form.Files.GetFile("upload_file") : null);
        if (call.ProviderId == HostinUzProvider.Id && form.ContainsKey("url"))
        {
            if (form.Files.Count != 0 || form["url"].Count != 1) throw new ContractException("Send a single HOSTIN.UZ source.");
        }
        else if (file is null) throw new ContractException("'file' is required.");
        else if (file.Length == 0 || form.Files.Count != 1) throw new ContractException("Expected one nonempty audio file.");
        if (call.Get<INativeAudioTranscriptionProvider>() is MiniMaxProvider miniMax && string.Equals(form["stream"], "true", StringComparison.OrdinalIgnoreCase))
        {
            await foreach (var part in miniMax.StreamAsrFormAsync(call.NativeModel, form, call.Headers, call.Ct))
            {
                if (part is TranscriptionStreamStartPart) StartMediaStream(call);
                else if (part is TranscriptionDeltaPart chunk) await GatewayCall.WriteFrameAsync(context.Response,
                    JsonSerializer.Serialize(new OpenAITranscriptionTextDelta { Delta = chunk.Delta }, Web), null, call.Ct);
                else if (part is TranscriptionFinishPart final)
                {
                    await GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(new
                    { type = "transcript.text.done", text = final.Text, duration = final.DurationInSeconds, providerMetadata = final.ProviderMetadata }, Web), null, call.Ct);
                    call.ObserveUsage(final.Usage, GatewayPricing.Cost(final.ProviderMetadata));
                }
            }
            return;
        }
        if (file is not null && call.Get<INativeAudioTranscriptionProvider>() is { } native)
        {
            using var upstream = await (native switch
            {
                Streaik.Providers.ZeroG.ZeroGProvider zeroG => zeroG.TranscribeNativeAsync(call.NativeModel, form, call.Headers, call.Ct, context.Request.Query["verify_tee"].FirstOrDefault()),
                GrundenProvider grunden => grunden.TranscribeNativeAsync(call.NativeModel, form, call.Headers, call.Ct, context.Request.Query),
                _ => native.TranscribeNativeAsync(call.NativeModel, form, call.Headers, call.Ct)
            });
            if (native is BreadTTSProvider)
            {
                await WriteBreadMediaAsync(context, upstream, call.Ct);
                return;
            }
            var type = upstream.Content.Headers.ContentType?.MediaType;
            context.Response.ContentType = type is "application/json" or "text/event-stream" or "text/plain" or "text/vtt" or "application/x-subrip"
                ? type : "application/octet-stream";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (type == "text/event-stream") context.Response.Headers.CacheControl = "no-cache";
        if (native is FluenceProvider && FluenceProvider.HeaderCost(upstream) is { } fluenceCost)
            call.ObserveUsage(null, new GatewayPrice(fluenceCost));
        if (native is AudomeProvider)
            {
                ObserveAudomeMedia(call, upstream);
                ForwardMediaHeaders(context, AudomeProvider.ChargeHeaders(upstream), includeDisposition: false);
            }
            if (native is SperoProvider spero) ForwardMediaHeaders(context, spero.Headers(upstream), includeDisposition: false);
            if (native is ReadAloudAIProvider && upstream.Headers.TryGetValues("x-compat-ignored", out var ignored))
                context.Response.Headers["x-compat-ignored"] = string.Join(", ", ignored);
            if (native is AIANDProvider or QevronProvider or KittenMLProvider or TegeurinAIProvider or AltareProvider or InferencePortAIProvider or Streaik.Providers.Nodion.NodionProvider
                or LearnyaProvider or NeuroBlockProvider or CicoraProvider or TesseraProvider)
            {
                if (native is InferencePortAIProvider) ForwardMediaHeaders(context, InferencePortAIProvider.BillingHeaders(upstream), includeDisposition: false);
                var headerCost = native is AltareProvider ? AltareProvider.HeaderCost(upstream) : null;
                if (headerCost is { } amount) context.Response.Headers[AltareProvider.CostHeader] = amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (native is Streaik.Providers.Nodion.NodionProvider)
                    ForwardMediaHeaders(context, NativeHttp.SafeResponseMetadataHeaders(upstream), includeDisposition: false);
                var raw = default(JsonElement);
                if (type == "application/json")
                {
                    await upstream.Content.LoadIntoBufferAsync(25 * 1024 * 1024, call.Ct);
                    try { raw = await upstream.Content.ReadFromJsonAsync<JsonElement>(Web, call.Ct); }
                    catch (JsonException) { }
                }
                var cost = native is InferencePortAIProvider ? InferencePortAIProvider.ResponseCost(raw) ?? InferencePortAIProvider.AudioCost(upstream)
                    : native is AIANDProvider ? AIANDProvider.HeaderCost(upstream)
                    : native is AltareProvider ? AltareProvider.UsageCost(raw) ?? headerCost : null;
                var usage = MediaHttp.Property(raw, "usage");
                call.ObserveUsage(usage.ValueKind == JsonValueKind.Object ? usage : null, cost is { } billed ? new(billed) : null);
            }
            await upstream.Content.CopyToAsync(context.Response.Body, call.Ct);
            if (native is SperoProvider)
                call.ObserveUsage(SperoProvider.AudioSeconds(upstream) is { } seconds ? new { audio_seconds = seconds } : null,
                    SperoProvider.Cost(upstream) is { } cost ? new(cost) : null);
            if (native is InferenceAPIsProvider)
                call.ObserveUsage(new { input_audio_bytes = file.Length }, InferenceAPIsProvider.HeaderCost(upstream) is { } billed ? new(billed) : null);
            if (native is ZetaProvider) call.ObserveUsage(new { input_audio_bytes = file.Length });
            if (upstream is MiniMaxProvider.AsrResponse { Duration: { } duration })
                call.ObserveUsage(new { audio_seconds = duration }, MiniMaxProvider.AsrCost(duration) is { } cost ? new(cost) : null);
            return;
        }
        var format = form["response_format"].ToString();
        if (file is not null && call.Get<ITranscriptionProvider>() is GiggyProvider giggy && (format is "srt" or "vtt" || form.ContainsKey("timestamp_granularities[]") || form.ContainsKey("timestamp_granularities")))
        {
            if (form["stream"] == "true") throw new ContractException("Giggy caption and timestamp formats are batch-only.", 422);
            using var response = await giggy.TranscribeCompatibilityAsync(call.NativeModel, form, file, call.Headers, call.Ct);
            await WriteRawAudioResponseAsync(context, response, call.Ct, NativeHttp.SafeResponseMetadataHeaders(response));
            return;
        }
        if (call.ProviderId is WaveTranscribeProvider.Id or VoiceLabProvider.Id && format == "diarized_json") format = "verbose_json";
        if (call.ProviderId is STTAIProvider.Id or MeetWaveProvider.Id && format == "txt") format = "text";
        if (format is not ("" or "json" or "text" or "verbose_json") && !(call.ProviderId == HostinUzProvider.Id && format == "srt")
            && !(call.ProviderId is SmAIProvider.Id or STTAIProvider.Id or MeetWaveProvider.Id or PlotWeaverProvider.Id && format is "srt" or "vtt"))
            throw new ContractException("Unsupported transcription response format.");
        var stream = form["stream"] == "true";
        if (stream && call.ProviderId == HamsaProvider.Id) throw new ContractException("Hamsa HTTP transcription returns a completed transcript; omit stream.", 422);
        var nexos = call.ProviderId == NexosAIProvider.Id;
        var greenPT = call.ProviderId == Streaik.Providers.GreenPT.GreenPTProvider.Id;
        if (stream && !nexos && !greenPT && call.ProviderId is not ("bineric" or "cambai" or "addisai" or "resembleai" or "soniox" or "aether" or "aicredits" or "smallestai" or "casedev" or "apiairforce" or "synexa" or StepFunProvider.Id or EverypixelLabsProvider.Id or AgenticsRegistration.Id or XiaomiMIMOProvider.Id or RewindAIProvider.Id or EvomLabsRegistration.Id)) throw new ContractException("Use the streaming transcription route.");
        if (stream && format is not ("" or "json")) throw new ContractException("Streaming transcription requires JSON response format.");
        var options = form.Where(k => k.Key is not ("model" or "file" or "language" or "response_format" or "stream"))
            .ToDictionary(k => k.Key, k => JsonSerializer.SerializeToElement(k.Value.ToString()));
        if (call.ProviderId is "fishaudio" or AirCapsAIProvider.Id && form.TryGetValue("keyterms", out var keyterms))
            options["keyterms"] = JsonSerializer.SerializeToElement(keyterms.ToArray());
        if (call.ProviderId == PlotWeaverProvider.Id)
        {
            if (format is "srt" or "vtt" or "json") options["response_format"] = JsonSerializer.SerializeToElement(format);
            if (form.TryGetValue("keyterms", out var terms))
            {
                try
                {
                    options["keyterms"] = terms.Count == 1 && terms.ToString().TrimStart().StartsWith('[')
                        ? JsonSerializer.Deserialize<JsonElement>(terms.ToString()) : JsonSerializer.SerializeToElement(terms.ToArray());
                }
                catch (JsonException) { throw new ContractException("Invalid PlotWeaver keyterms array."); }
            }
        }
        if (call.ProviderId is HostinUzProvider.Id or STTAIProvider.Id or SmAIProvider.Id or AlbastarProvider.Id or CantoGenProvider.Id or MeetWaveProvider.Id && format.Length > 0) options["response_format"] = JsonSerializer.SerializeToElement(format);
        if (call.ProviderId == TTSaiProvider.Id && (form["timestamp_granularities[]"].Contains("word") || form["timestamp_granularities"].Contains("word")))
            options.TryAdd("timestamps", JsonSerializer.SerializeToElement(true));
        if (call.ProviderId is Reson8Provider.Id or ReturnZeroProvider.Id && (form["timestamp_granularities[]"].Contains("word") || form["timestamp_granularities"].Contains("word")))
            options.TryAdd(call.ProviderId == Reson8Provider.Id ? "include_words" : "use_word_timestamp", JsonSerializer.SerializeToElement(true));
        if (call.ProviderId == ReturnZeroProvider.Id)
            foreach (var name in new[] { "keywords", "language_candidates" })
                if (form.TryGetValue(name, out var values) && (values.Count > 1 || !values.ToString().TrimStart().StartsWith('[')))
                    options[name] = JsonSerializer.SerializeToElement(values.ToArray());
        if (call.ProviderId == ShihabProvider.Id && form.TryGetValue("tag", out var tags)) options["tag"] = JsonSerializer.SerializeToElement(tags.ToArray());
        if (call.ProviderId is "apiairforce" or SmAIProvider.Id or ShihabProvider.Id or AlbastarProvider.Id || nexos)
            foreach (var name in new[] { "timestamp_granularities", "timestamp_granularities[]" })
                if (form.TryGetValue(name, out var fields)) options[name] = JsonSerializer.SerializeToElement(fields.ToArray());
        if (call.ProviderId == StepFunProvider.Id)
        {
            foreach (var key in options.Keys.ToArray())
                if (key is "providerOptions" or "stepfun" or "providerMetadata" or "audio" or "enable_itn")
                {
                    try { options[key] = JsonSerializer.Deserialize<JsonElement>(options[key].GetString()!); }
                    catch (JsonException) { throw new ContractException($"'{key}' must be valid JSON."); }
                }
        }
        else if (greenPT || HttpFileTranscriptionProvider(call) || call.ProviderId is "speko" or "addisai" or "soniox" or "aether" or "depaza" or "smallestai" or "casedev" or "apiairforce" or "synexa" or XiaomiMIMOProvider.Id
            or Streaik.Providers.TextSynth.TextSynthProvider.Id or EverypixelLabsProvider.Id or AgenticsRegistration.Id or Streaik.Providers.WAYSCloud.WAYSCloudProvider.Id
            or Streaik.Providers.LelapaAI.LelapaAIProvider.Id or RewindAIProvider.Id)
        {
            // Multipart uses text fields. Decode the structured native options without changing other providers' handling.
            foreach (var key in options.Keys.ToArray())
            {
                if (key != "providerOptions" && key != call.ProviderId && !(call.ProviderId == GiggyProvider.Id && key == "privacy")
                    && !(call.ProviderId == ReturnZeroProvider.Id && options[key].ValueKind == JsonValueKind.String &&
                        (key.StartsWith("use_", StringComparison.Ordinal) || key is "keywords" or "language_candidates" or "diarization" or "paragraph_splitter"))
                    && !(call.ProviderId == FourHzProvider.Id && key is "config" or "providerMetadata" or "speaker_vad" or "reject_background_speech"
                        or "cleanup_text_emotion" or "text_emotion" or "translate_mode" or "fourhz_translate_mode" or "fourhz_text_emotion")
                    && !(call.ProviderId == MeetWaveProvider.Id && key is "speakers" or "speaker_names" or "speakers_expected")
                    && !(call.ProviderId == "speko" && key is "intent" or "constraints" or "sttOptions")
                    && !(call.ProviderId == XiaomiMIMOProvider.Id && key is "asr_options" or "providerMetadata")
                    && !(call.ProviderId == HamsaProvider.Id && key is "isEosEnabled" or "eosThreshold")
                    && !(call.ProviderId == TranscrevoProvider.Id && (key is "glossary" or "metadata" or "priority" or "retentionDays" or "providerMetadata"
                        || key == "speakers" && !form[key].ToString().Contains('-')))
                    && !((call.ProviderId == RewindAIProvider.Id || nexos || greenPT) && key == "providerMetadata")
                    && !(call.ProviderId == "synexa" && key is "temperature" or "translate") && (call.ProviderId != "soniox"
                    || key is not ("context" or "language_hints" or "language_hints_strict" or "enable_speaker_diarization" or "enable_language_identification"))) continue;
                try { options[key] = JsonSerializer.Deserialize<JsonElement>(options[key].GetString()!); }
                catch (JsonException) { throw new ContractException($"'{key}' must be valid JSON."); }
            }
        }
        await using var audio = file?.OpenReadStream() ?? Stream.Null;
        var provider = call.Require<ITranscriptionProvider>();
        if (file is not null && stream && provider is EvomLabsProvider or AddisAIProvider)
        {
            var parts = provider is EvomLabsProvider evom
                ? evom.StreamUploadAsync(call.NativeModel, audio, file.ContentType, file.FileName, form["language"], options, false, call.Headers, call.Ct)
                : ((AddisAIProvider)provider).StreamUploadAsync(call.NativeModel, audio, file.ContentType, file.FileName, options, false, call.Headers, call.Ct);
            await foreach (var part in parts)
            {
                if (part is TranscriptionStreamStartPart) StartMediaStream(call);
                else if (part is TranscriptionDeltaPart chunk) await GatewayCall.WriteFrameAsync(context.Response,
                    JsonSerializer.Serialize(new OpenAITranscriptionTextDelta { Delta = chunk.Delta }, Web), null, call.Ct);
                else if (part is TranscriptionFinishPart final) await GatewayCall.WriteFrameAsync(context.Response,
                    JsonSerializer.Serialize(new { type = "transcript.text.done", text = final.Text, providerMetadata = final.ProviderMetadata }, Web), null, call.Ct);
                else if (part is TranscriptionErrorPart error) await GatewayCall.WriteFrameAsync(context.Response,
                    JsonSerializer.Serialize(new { type = "error", error = error.Error }, Web), null, call.Ct);
            }
            return;
        }
        if (file is not null && stream && provider is StepFunProvider or XiaomiMIMOProvider)
        {
            IAsyncEnumerable<StreamingTranscriptionPart> parts;
            if (provider is XiaomiMIMOProvider mimo)
                parts = mimo.StreamUploadAsync(call.NativeModel, audio, file.ContentType, form["language"], options, call.Headers, call.Ct);
            else
            {
                using var bytes = new MemoryStream();
                await audio.CopyToAsync(bytes, call.Ct);
                parts = ((StepFunProvider)provider).StreamUploadAsync(call.NativeModel, Convert.ToBase64String(bytes.GetBuffer(), 0, (int)bytes.Length),
                    file.ContentType, form["language"], options, call.Headers, call.Ct);
            }
            await foreach (var part in parts)
            {
                if (part is TranscriptionStreamStartPart) StartMediaStream(call);
                else if (part is TranscriptionDeltaPart delta) await GatewayCall.WriteFrameAsync(context.Response,
                    JsonSerializer.Serialize(new OpenAITranscriptionTextDelta { Delta = delta.Delta }, Web), null, call.Ct);
                else if (part is TranscriptionFinishPart done) await GatewayCall.WriteFrameAsync(context.Response,
                    JsonSerializer.Serialize(new OpenAITranscriptionTextDone { Text = done.Text }, Web), null, call.Ct);
            }
            return;
        }
        var result = file is not null && provider is NexosAIProvider nexosProvider
            ? await nexosProvider.TranscribeUploadAsync(call.NativeModel, audio, file.ContentType, file.FileName, form["language"], options,
                format.Length == 0 ? "json" : format, call.Headers, call.Ct)
            : await provider.TranscribeAsync(call.NativeModel, audio, file?.ContentType ?? "", file?.FileName ?? "", form["language"], options, call.Headers, call.Ct);
        if (HttpFileTranscriptionProvider(call) && result.Response?.Headers is { } transcriptHeaders)
            ForwardMediaHeaders(context, transcriptHeaders, includeDisposition: false);
        if (UsesBatchAudioMeter(call))
        {
            ObserveBatchAudio(call, result);
            if (call.ProviderId is MsingiAIProvider.Id or STTAIProvider.Id && format is "" or "json" or "verbose_json"
                && result.Response?.Body is JsonElement nativeTranscript)
            {
                await context.Response.WriteAsJsonAsync(nativeTranscript, Web, call.Ct);
                return;
            }
            if (call.ProviderId is HostinUzProvider.Id or SmAIProvider.Id or STTAIProvider.Id or MeetWaveProvider.Id or PlotWeaverProvider.Id && format is "srt" or "vtt" or "text")
            {
                context.Response.ContentType = format switch { "srt" => "application/x-subrip", "vtt" => "text/vtt", _ => "text/plain" };
                await context.Response.WriteAsync(result.Text, call.Ct);
                return;
            }
            if ((NativeAudioUsage(call) || call.ProviderId is FourHzProvider.Id or DuudlagaProvider.Id or VoiceLabProvider.Id or WaveTranscribeProvider.Id or Db60Provider.Id or ShihabProvider.Id or SmAIProvider.Id or AlbastarProvider.Id or DeepScriptProvider.Id
                || format == "verbose_json" && call.ProviderId is VatisTechProvider.Id or SuperAgentsLabsProvider.Id or MeetWaveProvider.Id) && format is "" or "json" or "verbose_json" && result.Response?.Body is JsonElement original)
            {
                var transcript = call.ProviderId == DeepScriptProvider.Id ? new JsonObject() : JsonObject.Create(original)!;
                transcript["text"] = result.Text;
                if (call.ProviderId is FourHzProvider.Id or DuudlagaProvider.Id or VatisTechProvider.Id or SuperAgentsLabsProvider.Id)
                {
                    transcript["language"] = result.Language;
                    transcript["duration"] = result.DurationInSeconds;
                }
                if (NativeAudioUsage(call) && result.DurationInSeconds.HasValue) transcript["duration"] = result.DurationInSeconds;
                if (call.ProviderId == DeepScriptProvider.Id)
                {
                    transcript["language"] = result.Language;
                    transcript["duration"] = result.DurationInSeconds;
                    if (MediaHttp.Property(MediaHttp.Property(original, "resultJson"), "words") is { ValueKind: JsonValueKind.Array } words)
                        transcript["words"] = JsonNode.Parse(words.GetRawText());
                }
                transcript["providerMetadata"] = JsonSerializer.SerializeToNode(result.ProviderMetadata, Web);
                await context.Response.WriteAsJsonAsync(transcript, Web, call.Ct);
                return;
            }
            if (format is "" or "json" or "verbose_json" && result.Response?.Body is JsonElement batch)
            {
                var wire = JsonObject.Create(batch)!;
                wire["duration"] = result.DurationInSeconds;
                if (result.Language is { } language) wire["language"] = language;
                if (result.Segments is not null)
                    wire["segments"] = JsonSerializer.SerializeToNode(result.Segments.Select(segment => new
                    { text = segment.Text, start = segment.StartSecond, end = segment.EndSecond }), Web);
                wire["providerMetadata"] = JsonSerializer.SerializeToNode(result.ProviderMetadata, Web);
                await context.Response.WriteAsJsonAsync(wire, Web, call.Ct);
                return;
            }
        }
        if (call.ProviderId is AirCapsAIProvider.Id or PlotWeaverProvider.Id && !stream && format is "" or "json" && result.Response?.Body is JsonElement aircaps)
        {
            var body = JsonNode.Parse(aircaps.GetRawText())!.AsObject();
            body["providerMetadata"] = JsonSerializer.SerializeToNode(result.ProviderMetadata, Web);
            await context.Response.WriteAsJsonAsync(body, Web, call.Ct);
            return;
        }
        if (call.ProviderId is Reson8Provider.Id or ReturnZeroProvider.Id && format is "" or "json" or "verbose_json")
        {
            var verbose = format == "verbose_json";
            await context.Response.WriteAsJsonAsync(new { text = result.Text, providerMetadata = result.ProviderMetadata,
                language = verbose ? result.Language : null, duration = verbose ? result.DurationInSeconds : null,
                segments = verbose ? result.Segments.Select((s, id) => new { id, start = s.StartSecond, end = s.EndSecond, text = s.Text }) : null,
                words = verbose ? result.Words?.Select(w => new { word = w.Text, start = w.StartSecond, end = w.EndSecond }) : null }, Web, call.Ct);
            return;
        }
        if (call.ProviderId is ASRGEProvider.Id or CloudRakerProvider.Id && format is "" or "json" or "verbose_json")
        {
            var verbose = format == "verbose_json";
            await context.Response.WriteAsJsonAsync(new { text = result.Text, usage = result.Usage, providerMetadata = result.ProviderMetadata,
                language = verbose ? result.Language : null, duration = verbose ? result.DurationInSeconds : null,
                segments = verbose && result.Response?.Body is JsonElement raw && MediaHttp.Property(raw, "segments") is { ValueKind: JsonValueKind.Array } segments
                    ? segments : (JsonElement?)null }, Web, call.Ct);
            return;
        }
        if (HttpFileTranscriptionProvider(call) && call.ProviderId is not (IntronProvider.Id or HamsaProvider.Id) && !stream && (format is "" or "json" || nexos && format == "verbose_json")
            && result.Response?.Body is JsonElement rawTranscript)
        {
            await context.Response.WriteAsJsonAsync(rawTranscript, Web, call.Ct);
            return;
        }
        if (call.ProviderId == WhissleProvider.Id && format == "verbose_json" && result.Response?.Body is JsonElement whissleTranscript)
        {
            var verbose = JsonNode.Parse(whissleTranscript.GetRawText())!.AsObject();
            if (result.DurationInSeconds is { } duration) verbose["duration"] = duration;
            await context.Response.WriteAsJsonAsync(verbose, Web, call.Ct);
            return;
        }
        if (call.ProviderId is "fishaudio" or SonexLabsRegistration.Id or EvomLabsRegistration.Id)
        {
            if (result.Response?.Headers?.TryGetValue("x-request-id", out var requestId) == true)
                context.Response.Headers["x-request-id"] = requestId;
            if ((format is "" or "json" || format == "verbose_json" && call.ProviderId == "fishaudio")
                && result.ProviderMetadata?.TryGetValue(call.ProviderId, out var nativeBody) == true)
            {
                await context.Response.WriteAsJsonAsync(nativeBody, Web, call.Ct);
                return;
            }
        }
        if (stream)
        {
            StartMediaStream(call);
            if (!string.IsNullOrWhiteSpace(result.Text)) await GatewayCall.WriteFrameAsync(context.Response,
                JsonSerializer.Serialize(new OpenAITranscriptionTextDelta { Delta = result.Text }, Web), null, call.Ct);
            var done = nexos || greenPT || call.ProviderId == IntronProvider.Id ? JsonSerializer.Serialize(new { type = "transcript.text.done", text = result.Text, providerMetadata = result.ProviderMetadata }, Web)
                : JsonSerializer.Serialize(new OpenAITranscriptionTextDone { Text = result.Text }, Web);
            await GatewayCall.WriteFrameAsync(context.Response, done, null, call.Ct);
        }
        else if (format == "text") { context.Response.ContentType = "text/plain; charset=utf-8"; await context.Response.WriteAsync(result.Text, call.Ct); }
        else if (provider is AddisAIProvider or IntronProvider or HamsaProvider && result.Response?.Body is JsonElement scribe && scribe.TryGetProperty("data", out var scribeData))
        {
            var verbose = format == "verbose_json";
            await context.Response.WriteAsJsonAsync(new { text = result.Text, providerMetadata = result.ProviderMetadata,
                duration = verbose ? result.DurationInSeconds : null, language = verbose ? result.Language : null,
                segments = verbose && scribeData.TryGetProperty("segments", out var segments) ? (JsonElement?)segments : null,
                words = verbose && scribeData.TryGetProperty("words", out var words) ? (JsonElement?)words : null }, Web, call.Ct);
        }
        else if (format == "verbose_json")
        {
            var verbose = new { text = result.Text, duration = result.DurationInSeconds, language = result.Language,
                segments = result.Segments.Select((x, i) => new { id = i, start = x.StartSecond, end = x.EndSecond, text = x.Text }) };
            if (greenPT || call.ProviderId is PlotWeaverProvider.Id or AirCapsAIProvider.Id or SuisseSpeechProvider.Id or MurmelProvider.Id) await context.Response.WriteAsJsonAsync(new { verbose.text, verbose.duration, verbose.language, verbose.segments,
                providerMetadata = result.ProviderMetadata }, Web, call.Ct);
            else await context.Response.WriteAsJsonAsync(verbose, Web, call.Ct);
        }
        else if (greenPT) await context.Response.WriteAsJsonAsync(new { text = result.Text, providerMetadata = result.ProviderMetadata }, Web, call.Ct);
        else await context.Response.WriteAsJsonAsync(new { text = result.Text }, Web, call.Ct);
    }

    private static void ForwardBreadHeaders(HttpContext context, HttpResponseMessage response, bool nativeSpeech = false)
    {
        foreach (var (name, value) in BreadTTSProvider.ResponseHeaders(response, nativeSpeech))
            if (!name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) context.Response.Headers[name] = value;
        if (response.Headers.Contains("X-Resume-Token")) context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private static async Task WriteBreadMediaAsync(HttpContext context, HttpResponseMessage response, CancellationToken ct, bool nativeSpeech = false)
    {
        var type = response.Content.Headers.ContentType;
        if (nativeSpeech && type?.MediaType != "application/json") _ = AudioType(response);
        if (!nativeSpeech && type?.MediaType is not ("application/json" or "text/plain" or "text/vtt" or "application/x-subrip" or "application/octet-stream"))
            throw new IOException("BreadTTS returned an unexpected transcript content type.");
        ForwardBreadHeaders(context, response, nativeSpeech);
        if (nativeSpeech && type?.MediaType == "application/json") context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = type?.ToString();
        context.Response.StatusCode = (int)response.StatusCode;
        await response.Content.CopyToAsync(context.Response.Body, ct);
    }

    private static async Task WriteRawAudioResponseAsync(HttpContext context, HttpResponseMessage response, CancellationToken ct,
        Dictionary<string, string>? headers = null)
    {
        var type = response.Content.Headers.ContentType;
        context.Response.ContentType = type?.MediaType is "application/json" or "text/plain" or "text/vtt" or "application/x-subrip"
            or "application/octet-stream" or "text/event-stream" || type?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true
            ? type.ToString() : "application/octet-stream";
        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ForwardMediaHeaders(context, headers ?? NativeHttp.SafeResponseMetadataHeaders(response));
        await response.Content.CopyToAsync(context.Response.Body, ct);
    }

    private static void ForwardMediaHeaders(HttpContext context, IEnumerable<KeyValuePair<string, string>> headers, bool includeDisposition = true)
    {
        foreach (var (header, value) in headers)
            if (!header.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                && (includeDisposition || !header.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase)))
                context.Response.Headers[header] = value;
    }

    private static async Task TranscriptionAsync(HttpContext context)
    {
        var request = await ReadAsync<TranscriptionRequest>(context, Web);
        var call = new GatewayCall(context, request.Model);
        var options = call.ProviderId == CloudRakerProvider.Id ? SelectedOptions(call, request.ProviderOptions, "model")
            : SelectedOptions(call, request.ProviderOptions, "model", "file");
        var granularities = request.TimestampGranularities?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
        if (call.ProviderId == AquaVoiceProvider.Id && granularities.Contains("segment") && options?.GetValueOrDefault("diarize").ValueKind != JsonValueKind.True)
        {
            (options ??= new()).TryAdd("response_format", JsonSerializer.SerializeToElement("verbose_json"));
            if (options["response_format"].ToString() == "verbose_json") options.TryAdd("timestamp_granularities[]", JsonSerializer.SerializeToElement("segment"));
        }
        if (call.ProviderId is Reson8Provider.Id or ReturnZeroProvider.Id && granularities.Contains("word"))
            (options ??= new()).TryAdd(call.ProviderId == Reson8Provider.Id ? "include_words" : "use_word_timestamp", JsonSerializer.SerializeToElement(true));
        if (call.ProviderId == TTSaiProvider.Id && granularities.Contains("word"))
            (options ??= new()).TryAdd("timestamps", JsonSerializer.SerializeToElement(true));
        if (call.ProviderId is SmAIProvider.Id or ShihabProvider.Id or LearnyaProvider.Id or SuperAgentsLabsProvider.Id or FluenceProvider.Id or CicoraProvider.Id && granularities.Length > 0)
        {
            (options ??= new())["timestamp_granularities"] = JsonSerializer.SerializeToElement(granularities);
            if (call.ProviderId == SmAIProvider.Id) options.TryAdd("response_format", JsonSerializer.SerializeToElement("verbose_json"));
        }
        if (call.ProviderId is LunaRouteProvider.Id or TesseraProvider.Id && granularities.Length > 0 && options?.ContainsKey("timestamp_granularities[]") != true)
            (options ??= new()).TryAdd("timestamp_granularities", JsonSerializer.SerializeToElement(granularities));
        var cohere = call.ProviderId == CohereProvider.Id;
        if (cohere && CohereProvider.SupportsModernTranscription(call.NativeModel) && granularities.Contains("word", StringComparer.Ordinal)
            && (options?.GetValueOrDefault("response_format") is not { ValueKind: JsonValueKind.String } format || format.ValueEquals("verbose_json"))
            && options?.ContainsKey("timestamp_granularities[]") != true)
            (options ??= new()).TryAdd("timestamp_granularities", JsonSerializer.SerializeToElement(new[] { "word" }));
        var existingTimestampOptions = call.ProviderId is "google" or "openrouter" or AlbastarProvider.Id or DeepScriptProvider.Id;
        if (existingTimestampOptions && granularities.Where(value => value is "word" or "segment").ToArray() is { Length: > 0 } supported)
            (options ??= new())["timestampGranularities"] = JsonSerializer.SerializeToElement(supported);
        var token360Url = call.ProviderId == Token360Provider.Id && options?.TryGetValue("file_url", out var fileUrl) == true
            && fileUrl.ValueKind != JsonValueKind.Null;
        var input = request.Audio is JsonElement { ValueKind: JsonValueKind.String } text ? text : default;
        var value = input.ValueKind == JsonValueKind.String ? input.GetString() : null;
        if (call.ProviderId is HostinUzProvider.Id or MeetWaveProvider.Id or RucherioProvider.Id or SoynadeProvider.Id && value is not null && ChatAttachments.IsLink(value))
        {
            if (!(options ??= new()).TryAdd(call.ProviderId == HostinUzProvider.Id ? "url" : "audio_url", input)) throw new ContractException("Send a single audio source.");
            value = null;
        }
        var hostedAudio = string.IsNullOrEmpty(value) && (call.ProviderId switch
        {
            HostinUzProvider.Id => options?.ContainsKey("url") == true,
            CloudRakerProvider.Id => options?.ContainsKey("file") == true,
            SoynadeProvider.Id => options?.ContainsKey("audio_url") == true,
            MeetWaveProvider.Id => options?.ContainsKey("audio_url") == true || options?.ContainsKey("transcript_id") == true,
            RucherioProvider.Id => options?.ContainsKey("audio_url") == true || options?.ContainsKey("upload_id") == true,
            _ => false
        });
        var botnoiUrl = call.ProviderId == BotnoiProvider.Id && options?.GetValueOrDefault("audio_url").ValueKind == JsonValueKind.String;
        var cheaperInputLink = call.ProviderId == CheaperInferenceProvider.Id && value is not null && ChatAttachments.IsLink(value);
        if (cheaperInputLink) (options ??= new()).TryAdd("file_url", input);
        var cheaperUrl = call.ProviderId == CheaperInferenceProvider.Id && options?.GetValueOrDefault("file_url").ValueKind == JsonValueKind.String;
        var giggyUrl = call.ProviderId == GiggyProvider.Id && (options?.GetValueOrDefault("source_url").ValueKind == JsonValueKind.String
            || value is not null && ChatAttachments.IsLink(value));
        if (giggyUrl && value is not null && ChatAttachments.IsLink(value)) (options ??= new()).TryAdd("source_url", input);
        if (call.ProviderId != FOTOhubProvider.Id && !hostedAudio && !token360Url && !cheaperUrl && !botnoiUrl && !giggyUrl && input.ValueKind == JsonValueKind.Undefined) throw new ContractException("'audio' must be a base64 string.");
        var deapiUrl = call.ProviderId == "deapi" && (options?.ContainsKey("source_url") == true
            || Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "https" or "http");
        if (deapiUrl) (options ??= new()).TryAdd("source_url", input);
        var language = call.ProviderId != HasabProvider.Id && options?.TryGetValue("language", out var lang) == true && lang.ValueKind == JsonValueKind.String ? lang.GetString() : null;
        var provider = call.Require<ITranscriptionProvider>();
        TranscriptionResponse result;
        if (provider is CloudRakerProvider cloud && value is not null && ChatAttachments.IsLink(value))
            result = await cloud.TranscribeUrlAsync(value, null, options, call.Headers, call.Ct);
        else if (provider is CicoraProvider cicora && value is not null && ChatAttachments.IsLink(value))
        {
            (options ??= new())["input_audio"] = JsonSerializer.SerializeToElement(new { url = value });
            result = await cicora.TranscribeJsonAsync(call.NativeModel, options, call.Headers, call.Ct);
        }
        else if (provider is FOTOhubProvider foto)
            result = await foto.TranscribeUrlAsync(call.NativeModel, value, language, options, call.Headers, call.Ct);
        else if (provider is BytezProvider bytez && value is not null && ChatAttachments.IsLink(value))
            result = await bytez.TranscribeUrlAsync(call.NativeModel, value, options, call.Headers, call.Ct);
        else if (provider is ShihabProvider shihab && value is not null && ChatAttachments.IsLink(value))
            result = await shihab.TranscribeUrlAsync(call.NativeModel, value, language, options, call.Headers, call.Ct);
        else if (provider is NLPCloudProvider nlp && value is not null && ChatAttachments.IsLink(value))
            result = await nlp.TranscribeUrlAsync(call.NativeModel, value, language, options, call.Headers, call.Ct);
        else if (provider is VoiceMakerProvider maker && value is not null && ChatAttachments.IsLink(value))
            result = await maker.TranscribeUrlAsync(call.NativeModel, value, language, options, call.Headers, call.Ct);
        else if (provider is BotnoiProvider botnoi && (botnoiUrl || value is not null && ChatAttachments.IsLink(value)))
        {
            if (botnoiUrl && value is not null) throw new ContractException("Send a single Botnoi audio source.");
            result = await botnoi.TranscribeUrlAsync(call.NativeModel, botnoiUrl ? options!["audio_url"].GetString()! : value!, language, options, call.Ct);
        }
        else
        {
            var (bytes, mediaType) = hostedAudio || deapiUrl || token360Url || cheaperUrl || giggyUrl ? (System.Array.Empty<byte>(), "audio/wav")
                : ReadAudio(value, request.MediaType, allowVideo: call.ProviderId is CloudRakerProvider.Id or TesseraProvider.Id or HostinUzProvider.Id or MeetWaveProvider.Id or FluenceProvider.Id or CicoraProvider.Id or STTAIProvider.Id or VoizumProvider.Id or TTSaiProvider.Id or DeepScriptProvider.Id or "deapi" or AlphaEdgeProvider.Id or NLPCloudProvider.Id or Streaik.Providers.InferexAI.InferexAIProvider.Id or Streaik.Providers.Zoom.ZoomProvider.Id or EvomLabsRegistration.Id or KhayaAIProvider.Id or PlotWeaverProvider.Id or HasabProvider.Id or SperoProvider.Id or AirCapsAIProvider.Id or SuisseSpeechProvider.Id or MurmelProvider.Id or Streaik.Providers.AudioPodAI.AudioPodAIProvider.Id or GiggyProvider.Id or ModulateProvider.Id or FreedomSpeechProvider.Id);
            using var audio = new MemoryStream(bytes, writable: false);
            result = await provider.TranscribeAsync(call.NativeModel, audio, mediaType,
                $"audio.{(mediaType switch { "audio/mpeg" => "mp3", "audio/quicktime" or "video/quicktime" => "mov", "audio/x-aiff" => "aiff", _ => mediaType.Split('/').Last() })}", language, options, call.Headers, call.Ct);
        }
        result.Response ??= new();
        result.Response.ModelId = call.Model;
        if (result.Response.Timestamp == default) result.Response.Timestamp = DateTime.UtcNow;
        result.ProviderMetadata = GatewayPricing.Transcription(call, result.ProviderMetadata);
        if (existingTimestampOptions || cohere || NativeAudioUsage(call))
        {
            var missing = granularities.Where(value => value switch
            {
                "word" => result.Words is null,
                // Gemini's legacy segments are projections of words; Cohere only supplies word timings.
                "segment" => call.ProviderId == "google" || cohere || !result.Segments.Any(),
                _ => true
            }).Select(value => new { type = "unsupported", feature = $"timestampGranularities.{value}" });
            result.Warnings = result.Warnings.Concat(missing);
        }
        await context.Response.WriteAsJsonAsync(result, Web, call.Ct);
        if (provider is FOTOhubProvider or AquaVoiceProvider) call.ObserveUsage(result.Usage, GatewayPricing.Cost(result.ProviderMetadata));
        else if (UsesBatchAudioMeter(call)) ObserveBatchAudio(call, result);
        else if (GatewayPricing.Cost(result.ProviderMetadata) is { } cost)
            call.ObserveUsage(call.ProviderId is CheaperInferenceProvider.Id or SperoProvider.Id
                ? new { audio_seconds = result.DurationInSeconds, output_characters = result.Text.Length } : null, cost);
    }

    private static async Task TranscriptionStreamAsync(HttpContext context)
    {
        var request = await ReadAsync<StreamingTranscriptionRequest>(context, Web);
        var call = new GatewayCall(context, request.Model);
        Need(request.Audio, "audio");
        Need(request.InputAudioFormat?.Type, "inputAudioFormat.type");
        if (request.Audio.Length > MaxMediaBytes * 4 / 3 + 8) throw new ContractException("Audio is too large.", 413);
        var provider = call.Require<IStreamingTranscriptionProvider>();
        request.Model = call.NativeModel;
        await foreach (var part in provider.StreamTranscriptionAsync(request, call.Headers, call.Ct).WithCancellation(call.Ct))
        {
            if (!context.Response.HasStarted) StartMediaStream(call);
            if (part is TranscriptionResponseMetadataPart metadata) metadata.ModelId = call.Model;
            if (part is TranscriptionFinishPart finish)
                finish.ProviderMetadata = GatewayPricing.Transcription(call, finish.ProviderMetadata);
            await GatewayCall.WriteFrameAsync(context.Response, JsonSerializer.Serialize(part, Web), null, call.Ct);
            if (part is TranscriptionFinishPart ended)
                call.ObserveUsage(call.ProviderId == SperoProvider.Id && ended.Usage is null && ended.DurationInSeconds is { } seconds
                    ? (object)new { audio_seconds = seconds } : ended.Usage, GatewayPricing.Cost(ended.ProviderMetadata));
        }
    }

    private static (byte[] Bytes, string MediaType) ReadAudio(string? input, string? mediaType, bool allowVideo = false)
    {
        Need(input, "audio");
        var encoded = input!;
        if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = encoded.IndexOf(',');
            if (comma < 12 || !encoded[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) throw new ContractException("Invalid audio data URL.");
            mediaType = encoded[5..(comma - 7)];
            encoded = encoded[(comma + 1)..];
        }
        if (encoded.Length > MaxMediaBytes * 4 / 3 + 8) throw new ContractException("Audio is too large.", 413);
        if (mediaType is not { Length: > 6 } || !(mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                || allowVideo && mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            || !mediaType.Skip(6).All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '+'))
            throw new ContractException(allowVideo ? "An audio or video MIME type is required." : "An audio MIME type is required.");
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            if (bytes.Length == 0) throw new ContractException("'audio' must not be empty.");
            if (bytes.Length > MaxMediaBytes) throw new ContractException("Audio is too large.", 413);
            return (bytes, mediaType);
        }
        catch (FormatException) { throw new ContractException("Invalid base64 audio."); }
    }
}
