using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.OVHcloud;
using Streaik.Providers.TEAI;
using Streaik.Providers.WavenAI;

namespace Streaik.Gateway.Tests;

public sealed class TEAIWavenOVHcloudTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private static readonly (string Name, string Value) Teai = ("X-TEAI-Key", "fixture-teai");
    private static readonly (string Name, string Value) Waven = ("X-WavenAI-Key", "fixture-waven");
    private static readonly (string Name, string Value) Ovh = ("X-OVHcloud-Key", "fixture-ovh");

    [Fact]
    public async Task Catalog_exposes_keyed_models_and_preserves_native_model_names()
    {
        await using var host = await Start(sent => sent.Host switch
        {
            "api.teai.io" => FixtureHost.Json("""{"data":[{"id":"vendor/Teai","owned_by":"native"}]}"""),
            "waven.ai" => FixtureHost.Json("""{"voices":[{"id":"demo","engine":"kokoro","display_name":"Demo","language":"en"}]}"""),
            _ => FixtureHost.Json("""[{"id":"stable-diffusion-xl"},{"id":"whisper-large"},{"id":"vendor/chat","context_length":64000,"pricing":{"input":0.1,"output":0.2}}]""")
        });
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.Empty((await Json(unkeyed))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var keyed = await host.GetAsync("/v1/models", Teai, Waven, Ovh);
        var models = (await Json(keyed))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("native", (string?)models["teai/vendor/Teai"]!["owned_by"]);
        Assert.Equal("speech", (string?)models["wavenai/kokoro/demo"]!["type"]);
        Assert.Equal("transcription", (string?)models["wavenai/voxtral"]!["type"]);
        Assert.Equal("image", (string?)models["ovhcloud/stable-diffusion-xl"]!["type"]);
        Assert.Equal("transcription", (string?)models["ovhcloud/whisper-large"]!["type"]);
        Assert.Equal(64000, (int?)models["ovhcloud/vendor/chat"]!["context_window"]);
        Assert.Equal(4, models.Count(pair => pair.Key.StartsWith("ovhcloud/nvr-tts-")));
        Assert.Equal(3, host.Requests.Count);
        Assert.Contains(host.Requests, sent => sent.Path == "/api/v1/voices" && !sent.Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("teai", Chat, Chat, false)]
    [InlineData("teai", Chat, Chat, true)]
    [InlineData("teai", Responses, Chat, false)]
    [InlineData("teai", Messages, Chat, true)]
    [InlineData("teai", Vercel, Chat, true)]
    [InlineData("ovhcloud", Chat, Chat, false)]
    [InlineData("ovhcloud", Responses, Responses, false)]
    [InlineData("ovhcloud", Responses, Responses, true)]
    [InlineData("ovhcloud", Messages, Chat, false)]
    [InlineData("ovhcloud", Vercel, Chat, true)]
    public async Task Text_uses_native_or_adapted_protocol_and_preserves_options(string id, string ingress, string upstream, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var input = JsonNode.Parse(ingress switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""",
            Vercel => """{"id":"test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        input["model"] = id + "/vendor/chat";
        if (ingress != Vercel) input["stream"] = stream;
        var options = JsonNode.Parse("""{"trace":{"native":[0,false,null]},"model":"wrong","authorization":"wrong"}""");
        if (ingress == Vercel) input["providerMetadata"] = new JsonObject { [id] = options, ["unrelated"] = new JsonObject { ["wrong"] = true } };
        else input[id] = options;
        using var response = await host.PostAsync(ingress, input.ToJsonString(), Teai, Ovh, ("X-Unscoped", "ignore"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (ingress != Messages || !stream) Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(upstream, sent.Path);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("Bearer " + (id == "teai" ? Teai.Value : Ovh.Value), sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey("X-Unscoped"));
        Assert.False(sent.Headers.ContainsKey(Teai.Name) || sent.Headers.ContainsKey(Ovh.Name));
        Assert.Equal("vendor/chat", (string?)sent.Body!["model"]);
        Assert.Equal("[0,false,null]", sent.Body["trace"]!["native"]!.ToJsonString());
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["unrelated"]);
    }

    [Fact]
    public async Task Waven_queued_speech_preserves_metadata_and_scopes_authenticated_downloads()
    {
        await using var host = await Start(sent => sent.Path switch
        {
            "/api/v1/generate-long" => FixtureHost.Json("""{"status":"pending","job_id":"job-1"}"""),
            "/api/v1/generate-long/jobs/job-1" => FixtureHost.Json("""{"status":"completed","truncated":true,"api_key":"fixture-waven","result":{"file":"audio/test.wav?sig=private","future":[0,null]}}"""),
            "/api/v1/audio/test.wav?sig=private" => Audio(),
            _ => throw new InvalidOperationException(sent.Path)
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"wavenai/chatterbox/test-voice","text":"Speak","language":"en","speed":1.25,
             "providerOptions":{"wavenai":{"long_form":true,"model":"wrong","text":"wrong","speed":2,
               "reference_audio":"data:audio/wav;base64,AQID","future":{"levels":[0,null]},"headers":{"X-Waven-Retain-Audio":false}},"teai":{"private":true}}}
            """, Waven, Teai);
        var wire = await GatewayTests.Success(response);
        var body = JsonNode.Parse(wire)!;
        Assert.Equal("AQID", (string?)body["audio"]!["base64"]);
        Assert.Equal("[0,null]", body["providerMetadata"]!["wavenai"]!["result"]!["future"]!.ToJsonString());
        Assert.Contains("partial speech", wire);
        Assert.DoesNotContain("sig=private", wire);
        Assert.DoesNotContain(Waven.Value, wire);
        var calls = host.Requests.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.All(calls, sent => Assert.Equal("Bearer " + Waven.Value, sent.Headers["Authorization"]));
        Assert.Equal("false", calls[0].Headers["X-Waven-Retain-Audio"]);
        Assert.Contains("gallery_voice_id", calls[0].RawBody);
        Assert.Contains("test-voice", calls[0].RawBody);
        Assert.Contains("reference_audio", calls[0].RawBody);
        Assert.Contains("1.25", calls[0].RawBody);
        Assert.Contains("\"levels\":[0,null]", calls[0].RawBody);
        Assert.DoesNotContain("wrong", calls[0].RawBody);
        Assert.False(calls[2].Headers.ContainsKey("X-Waven-Retain-Audio"));
    }

    [Fact]
    public async Task Waven_rejects_off_origin_audio_and_keeps_native_speech_and_caption_routes()
    {
        await using var host = await Start(sent => sent.Path switch
        {
            "/api/v1/generate" => FixtureHost.Json("""{"file":"https://assets.example.test/api/v1/audio/example.wav"}"""),
            "/api/v1/audio/speech" => Audio("audio/mpeg"),
            "/api/v1/audio/transcriptions" => new(HttpStatusCode.OK) { Content = new StringContent("WEBVTT\n\nfixture", new MediaTypeHeaderValue("text/vtt")) },
            _ => throw new InvalidOperationException(sent.Path)
        });
        using var blocked = await host.PostAsync("/api/speech", """{"model":"wavenai/kokoro","text":"hi"}""", Waven);
        Assert.Equal(HttpStatusCode.BadGateway, blocked.StatusCode);
        Assert.Single(host.Requests);
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"wavenai/kokoro/af_heart","input":"hi","response_format":"mp3","wavenai":{"native":[1,null],"model":"override"}}
            """, Waven);
        Assert.Equal("audio/mpeg", speech.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        var sentSpeech = host.Requests.Last();
        Assert.Equal("af_heart", (string?)sentSpeech.Body!["voice"]);
        Assert.Equal("[1,null]", sentSpeech.Body["native"]!.ToJsonString());
        using var form = AudioForm("wavenai/parakeet", "vtt");
        using var stt = await host.PostFormAsync("/v1/audio/transcriptions", form, Waven);
        Assert.Equal("text/vtt", stt.Content.Headers.ContentType?.MediaType);
        Assert.Equal("WEBVTT\n\nfixture", await GatewayTests.Success(stt));
        Assert.Contains("parakeet", host.Requests.Last().RawBody);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waven_diarization_exposes_segments_and_raw_speaker_information(bool queued)
    {
        const string transcript = """{"detected_language":"es","utterances":[{"text":"hola","start":1.5,"end":2.75,"speaker":"S1","future":[true,null]}]}""";
        await using var host = await Start(sent => FixtureHost.Json(queued
            ? $$"""{"job_id":"stt-1","status":"completed","diarization":{{transcript}} }""" : transcript));
        using var response = await host.PostAsync("/api/transcriptions", $$$$"""
            {"model":"wavenai/voxtral","audio":"AQID","mediaType":"audio/wav","providerOptions":{"wavenai":{"diarize":true,"queued":{{{{queued.ToString().ToLowerInvariant()}}}},"future":[1,null]}}}
            """, Waven);
        var result = await Json(response);
        Assert.Equal("hola", (string?)result["text"]);
        Assert.Equal(1.5, (double?)result["segments"]![0]!["startSecond"]);
        Assert.Contains("S1", result["providerMetadata"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal(queued ? "/api/v1/stt/transcribe/jobs" : "/api/v1/stt/transcribe/diarize", sent.Path);
        Assert.Contains("[1,null]", sent.RawBody);
        Assert.DoesNotContain("name=queued", sent.RawBody);
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(Vercel)]
    public async Task Waven_audio_chat_adapts_batch_results_and_returns_provider_metadata(string route)
    {
        await using var host = await Start(sent => sent.Path == "/api/v1/generate"
            ? FixtureHost.Json("""{"file":"audio/voice.wav","waven_trace":{"levels":[0,null]}}""") : Audio());
        var request = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hello","stream":true}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""",
            _ => """{"id":"test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}"""
        })!.AsObject();
        request["model"] = "wavenai/kokoro";
        var options = JsonNode.Parse("""{"wavenai":{"custom_native":[0,false,null]}}""")!.AsObject();
        if (route == Vercel) request["providerMetadata"] = options;
        else request["wavenai"] = options["wavenai"]!.DeepClone();
        using var response = await host.PostAsync(route, request.ToJsonString(), Waven);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("waven_trace", wire);
        var sent = host.Requests.First();
        Assert.Equal("/api/v1/generate", sent.Path);
        Assert.Contains("[0,false,null]", sent.RawBody);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Waven_failed_job_does_not_return_credentials_or_fetch_an_asset()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"job_id":"job-failed","status":"failed","message":"fixture-waven","file":"audio/invalid.wav"}
            """));
        using var response = await host.PostAsync("/api/speech", """
            {"model":"wavenai/kokoro","text":"hello","providerOptions":{"wavenai":{"long_form":true}}}
            """, Waven);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain(Waven.Value, await response.Content.ReadAsStringAsync());
        Assert.Equal("/api/v1/generate-long", Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task OVH_preserves_image_metadata_while_framing_completion_events()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"data":[{"b64_json":"AQID","diagnostic":[0,null]}],"future":{"count":1},"authorization":"fixture-ovh"}
            """));
        using var image = await host.PostAsync("/api/images", """
            {"model":"ovhcloud/stable-diffusion-xl","prompt":"a fox","aspectRatio":"16:9","seed":42,"providerOptions":{"ovhcloud":{"future_option":[false,null],"model":"wrong"}}}
            """, Ovh);
        var result = await Json(image);
        Assert.Contains("AQID", result["images"]!.ToJsonString());
        var metadata = result["providerMetadata"]!["ovhcloud"]!["body"]!;
        Assert.Equal("[0,null]", metadata["data"]![0]!["diagnostic"]!.ToJsonString());
        Assert.Null(metadata["data"]![0]!["b64_json"]);
        Assert.Null(metadata["authorization"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/images/generations", sent.Path);
        Assert.Equal("stable-diffusion-xl", (string?)sent.Body!["model"]);
        Assert.Equal("1920x1080", (string?)sent.Body["size"]);
        Assert.Null(sent.Body["seed"]);
        Assert.Contains("seed", result["warnings"]!.ToJsonString());
        Assert.Equal("[false,null]", sent.Body["future_option"]!.ToJsonString());
        using var stream = await host.PostAsync("/v1/images/generations", """{"model":"ovhcloud/stable-diffusion-xl","prompt":"fox","stream":true}""", Ovh);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("diagnostic", wire);
        Assert.False(host.Requests.Last().Stream);
    }

    [Fact]
    public async Task OVH_routes_locale_speech_and_keeps_raw_multipart_transcript()
    {
        await using var host = await Start(sent => sent.Path.EndsWith("/text_to_audio")
            ? Audio("application/octet-stream") : FixtureHost.Json("""{"text":"hello","language":"en","segments":[{"text":"hello","start":1,"end":2}],"future":[1,null]}"""));
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"ovhcloud/nvr-tts-es-es","text":"Hola","voice":"voice-es","language":"es-ES","outputFormat":"mp3","providerOptions":{"ovhcloud":{"future":[0,null]}}}
            """, Ovh);
        var audio = await Json(speech);
        Assert.Equal("wav", (string?)audio["audio"]!["format"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("nvr-tts-es-es.endpoints.kepler.ai.cloud.ovh.net", sent.Host);
        Assert.Equal("/api/v1/tts/text_to_audio", sent.Path);
        Assert.Equal("es-ES", (string?)sent.Body!["language_code"]);
        Assert.Equal("voice-es", (string?)sent.Body["voice_name"]);
        Assert.Equal("[0,null]", sent.Body["future"]!.ToJsonString());
        using var transcription = await host.PostAsync("/api/transcriptions", """
            {"model":"ovhcloud/whisper-large","audio":"AQID","mediaType":"audio/wav","providerOptions":{"ovhcloud":{"timestamp_granularities":["segment"],"native":{"a":[false,null]}}}}
            """, Ovh);
        var transcript = await Json(transcription);
        Assert.Equal("hello", (string?)transcript["text"]);
        Assert.Contains("[1,null]", transcript["providerMetadata"]!.ToJsonString());
        Assert.Contains("verbose_json", host.Requests.Last().RawBody);
        Assert.Contains("timestamp_granularities[]", host.Requests.Last().RawBody);
        Assert.Contains("\"a\":[false,null]", host.Requests.Last().RawBody);
        using var form = AudioForm("ovhcloud/whisper-large", "json");
        form.Add(new StringContent("true"), "stream");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Ovh);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(native));
        Assert.DoesNotContain("name=stream", host.Requests.Last().RawBody);
    }

    private static HttpResponseMessage Audio(string type = "audio/wav") => new(HttpStatusCode.OK)
    { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(type) } } };

    private static MultipartFormDataContent AudioForm(string model, string format)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        form.Add(new StringContent(format), "response_format");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "voice.wav");
        return form;
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddTEAI().AddWavenAI().AddOVHcloud(),
            additionalHttpClients: ["teai", "wavenai", "ovhcloud"]);
}
