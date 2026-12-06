using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class GWDGInfercomSunbirdAITests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string NativeSpeech = "/v1/audio/speech", NativeTranscription = "/v1/audio/transcriptions";
    private static readonly (string Name, string Value) GWDG = ("X-GWDG-Key", "fixture-gwdg"),
        Infercom = ("X-Infercom-Key", "fixture-infercom"), Sunbird = ("X-SunbirdAI-Key", "fixture-sunbirdai");

    [Fact]
    public async Task Discovery_filters_gwdg_and_preserves_infercom_pricing_and_static_sunbird_modalities()
    {
        await using var host = await Start(request => request.Host switch
        {
            "chat-ai.academiccloud.de" => FixtureHost.Json("""
                {"data":[{"id":"vendor/Model","name":"Text model","created":123,"input":["text","image"],"output":["text"]},
                         {"id":"vendor/Model","name":"duplicate","input":["text"],"output":["text"]},
                         {"id":"no-text-output","input":["text"],"output":["image"]},{"id":"no-modalities"}]}
                """),
            "api.infercom.ai" => FixtureHost.Json("""
                {"data":[{"id":"vendor/Model","context_length":8192,"max_completion_tokens":2048,
                          "sn_metadata":{"region":"EU"},"pricing":{"prompt":"1.25e-7","completion":"0.000001"}},
                         {"id":"vendor/whisper-v3"}]}
                """),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var publicModels = (await Body(anonymous))["data"]!.AsArray();
        Assert.DoesNotContain(publicModels, row => ((string?)row!["id"])?.StartsWith("gwdg/") == true);
        Assert.DoesNotContain(publicModels, row => ((string?)row!["id"])?.StartsWith("sunbirdai/") == true);

        using var response = await host.GetAsync("/v1/models", GWDG, Infercom, Sunbird);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("Text model", (string?)models["gwdg/vendor/Model"]!["name"]);
        Assert.Equal(123, (long?)models["gwdg/vendor/Model"]!["created"]);
        Assert.DoesNotContain("gwdg/no-text-output", models.Keys);
        Assert.DoesNotContain("gwdg/no-modalities", models.Keys);
        var infercom = models["infercom/vendor/Model"]!;
        Assert.Equal("vendor/Model (EU)", (string?)infercom["name"]);
        Assert.Equal(8192, (int?)infercom["context_window"]);
        Assert.Equal(2048, (int?)infercom["max_tokens"]);
        Assert.Equal(0.000000125m, (decimal?)infercom["pricing"]!["input"]);
        Assert.Equal("transcription", (string?)models["infercom/vendor/whisper-v3"]!["type"]);
        Assert.Equal(5, models.Keys.Count(id => id.StartsWith("sunbirdai/", StringComparison.Ordinal)));
        Assert.Equal("language", (string?)models["sunbirdai/sunflower-32b"]!["type"]);
        Assert.Equal("speech", (string?)models["sunbirdai/spark-tts"]!["type"]);
        Assert.Equal("transcription", (string?)models["sunbirdai/whisper-large-v3"]!["type"]);
        var academic = Assert.Single(host.Requests, request => request.Host == "chat-ai.academiccloud.de");
        Assert.Equal("/v1/models", academic.Path);
        Assert.Equal($"Bearer {GWDG.Value}", academic.Headers["Authorization"]);
        Assert.Contains(host.Requests, request => request.Host == "api.infercom.ai" && request.Path == "/v1/models?verbose=true");
        Assert.All(host.Requests.Where(request => request.Host == "api.infercom.ai"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
        Assert.DoesNotContain(host.Requests, request => request.Host == "api.sunbird.ai");
    }

    [Theory]
    [InlineData("gwdg", Chat, Chat, "vendor/Model", false)]
    [InlineData("gwdg", Responses, Chat, "vendor/Model", true)]
    [InlineData("gwdg", Messages, Chat, "vendor/Model", false)]
    [InlineData("gwdg", Vercel, Chat, "vendor/Model", true)]
    [InlineData("infercom", Chat, Chat, "vendor/Model", true)]
    [InlineData("infercom", Responses, Responses, "vendor/Model", false)]
    [InlineData("infercom", Responses, Responses, "vendor/Model", true)]
    [InlineData("infercom", Messages, Messages, "vendor/Model", false)]
    [InlineData("infercom", Messages, Messages, "vendor/Model", true)]
    [InlineData("infercom", Vercel, Responses, "vendor/MiniMax-M2.5", true)]
    [InlineData("infercom", Vercel, Responses, "vendor/gpt-oss-120b", true)]
    [InlineData("infercom", Vercel, Chat, "vendor/Model", true)]
    [InlineData("sunbirdai", Chat, "/tasks/chat/completions", "sunflower-14b", false)]
    [InlineData("sunbirdai", Messages, "/tasks/chat/completions", "sunflower-32b", true)]
    [InlineData("sunbirdai", Vercel, "/tasks/chat/completions", "sunflower-32b", true)]
    public async Task Text_routes_use_the_existing_wire_protocol_and_forward_native_options(string provider, string route,
        string upstream, string model, bool stream)
    {
        await using var host = await Start(request => FixtureHost.Reply(request.Path.StartsWith("/tasks/") ? request with { Path = Chat } : request));
        var payload = GatewayTests.Request(route, $"{provider}/{model}", stream);
        var native = JsonNode.Parse("""{"trace":{"values":[1,null,{"enabled":true}]},"model":"spoof","stream":false,"authorization":"spoof"}""");
        if (route == Vercel) payload["providerMetadata"] = new JsonObject { [provider] = native };
        else payload[provider] = native;
        if (provider == "sunbirdai" && route == Chat)
            payload["messages"]![0]!["content"] = JsonNode.Parse("""[{"type":"text","text":"hel"},{"type":"text","text":"lo"}]""");
        using var response = await host.PostAsync(route, payload.ToJsonString(), GWDG, Infercom, Sunbird);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route == upstream && route is (Chat or Responses) || provider == "sunbirdai" && route == Chat)
            Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(upstream, sent.Path);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        var key = provider switch { "gwdg" => GWDG, "infercom" => Infercom, _ => Sunbird };
        Assert.Equal($"Bearer {key.Value}", sent.Headers["Authorization"]);
        Assert.True((bool?)sent.Body["trace"]!["values"]![2]!["enabled"]);
        Assert.Null(sent.Body["trace"]!["values"]![1]);
        Assert.Null(sent.Body["authorization"]);
        Assert.All(new[] { GWDG, Infercom, Sunbird }, credential => Assert.False(sent.Headers.ContainsKey(credential.Name)));
        if (upstream == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        if (provider == "sunbirdai") Assert.Equal("hello", (string?)sent.Body["messages"]![0]!["content"]);
    }

    [Fact]
    public async Task Infercom_embeddings_keep_native_options_and_sdk_raw_response_without_changing_openai_output()
    {
        await using var host = await Start(request => FixtureHost.Json("""
            {"data":[{"index":0,"embedding":[0.25,0.5]}],"model":"embed","usage":{"prompt_tokens":2,"total_tokens":2},
             "trace":{"samples":[1,null,{"ok":true}]},"api_key":"fixture-infercom"}
            """));
        using var native = await host.PostAsync("/v1/embeddings", """{"model":"infercom/embed","input":["sample"],"dimensions":2}""", Infercom);
        var openai = await Body(native);
        Assert.Equal("infercom/embed", (string?)openai["model"]);
        Assert.Equal(0.25, (double?)openai["data"]![0]!["embedding"]![0]);
        Assert.Null(openai["trace"]);
        using var sdk = await host.PostAsync("/api/embeddings", """
            {"model":"infercom/embed","values":["sample"],"providerOptions":{"infercom":{"encoding_format":"base64","native":{"a":[1,null]}}}}
            """, Infercom);
        var body = await Body(sdk);
        Assert.True((bool?)body["response"]!["body"]!["trace"]!["samples"]![2]!["ok"]);
        Assert.Null(body["response"]!["body"]!["api_key"]);
        Assert.Equal(2, (int?)body["usage"]!["tokens"]);
        Assert.All(host.Requests, request => Assert.Equal("/v1/embeddings", request.Path));
        var sent = host.Requests.Last().Body!;
        Assert.Equal("float", (string?)sent["encoding_format"]);
        Assert.Equal(1, (int?)sent["native"]!["a"]![0]);
    }

    [Fact]
    public async Task Infercom_transcription_supports_batch_metadata_native_sse_and_catalog_routed_chat()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models?verbose=true" => FixtureHost.Json("""{"data":[{"id":"vendor/listener","type":"transcription"}]}"""),
            NativeTranscription when request.RawBody!.Contains("name=stream") => FixtureHost.Sse(
                """{"type":"transcript.text.delta","delta":"hello","future":{"values":[1,null]}}""",
                """{"type":"transcript.text.done","text":"hello","trace":{"done":true}}"""),
            NativeTranscription => FixtureHost.Json("""
                {"language":"en","segments":[{"text":"hello","start_second":"0.25","endSecond":1.5,"speaker":"one"}],
                 "usage":{"seconds":"1.5"},"trace":{"values":[1,null]}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var sdk = await host.PostAsync("/api/transcriptions", """
            {"model":"infercom/vendor/listener","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"infercom":{"file":"spoof","model":"spoof","stream":true,"hints":["one","two"]}}}
            """, Infercom);
        var result = await Body(sdk);
        Assert.Equal("hello", (string?)result["text"]);
        Assert.Equal(1.5, (double?)result["durationInSeconds"]);
        Assert.Equal(0.25, (double?)result["segments"]![0]!["startSecond"]);
        Assert.Equal("one", (string?)result["providerMetadata"]!["infercom"]!["segments"]![0]!["speaker"]);
        var batch = Assert.Single(host.Requests);
        Assert.Contains("name=file", batch.RawBody);
        Assert.DoesNotContain("spoof", batch.RawBody);
        Assert.Equal(2, batch.RawBody!.Split("name=hints", StringSplitOptions.None).Length - 1);

        using var streaming = await host.PostFormAsync(NativeTranscription, AudioForm("infercom/vendor/listener", true), Infercom);
        var wire = await GatewayTests.Success(streaming);
        Assert.Equal("text/event-stream", streaming.Content.Headers.ContentType?.MediaType);
        Assert.Contains("\"future\"", wire);

        using var chat = await host.PostAsync(Vercel, """
            {"model":"infercom/vendor/listener","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, Infercom);
        var chatWire = await GatewayTests.Success(chat);
        Assert.Contains("hello", chatWire);
        Assert.Contains("\"speaker\":\"one\"", chatWire);
        Assert.Equal(NativeTranscription, host.Requests.Last().Path);
    }

    [Fact]
    public async Task Sunbird_speech_downloads_provider_assets_anonymously_and_keeps_safe_native_metadata()
    {
        const string assetHost = "sunbird-media.example";
        await using var host = await Start(request => request.Host == assetHost ? Audio() :
            (string?)request.Body!["model"] == "spark-tts" ? FixtureHost.Json("""
                {"audio_url":"https://sunbird-media.example/audio.wav?signature=secret","trace":{"values":[1,null,true]},"api_key":"fixture-sunbirdai"}
                """) : Audio());
        using var sdk = await host.PostAsync("/api/speech", """
            {"model":"sunbirdai/spark-tts","text":"hello","voice":"chosen","language":"lg","outputFormat":"wav",
             "providerOptions":{"sunbirdai":{"model":"spoof","text":"spoof","routing":{"choices":[1,null]}}}}
            """, Sunbird, Infercom);
        var speech = await Body(sdk);
        Assert.Equal("AQID", (string?)speech["audio"]!["base64"]);
        Assert.True((bool?)speech["providerMetadata"]!["sunbirdai"]!["trace"]!["values"]![2]);
        Assert.DoesNotContain("signature=secret", speech.ToJsonString());
        Assert.DoesNotContain(Sunbird.Value, speech.ToJsonString());
        var sent = host.Requests.First();
        Assert.Equal("/tasks/audio/speech", sent.Path);
        Assert.Equal($"Bearer {Sunbird.Value}", sent.Headers["Authorization"]);
        Assert.Equal("hello", (string?)sent.Body!["text"]);
        Assert.Equal("lg", (string?)sent.Body["language"]);
        Assert.Equal("chosen", (string?)sent.Body["voice"]);
        Assert.Equal(1, (int?)sent.Body["routing"]!["choices"]![0]);
        var asset = Assert.Single(host.Requests, request => request.Host == assetHost);
        Assert.Equal("/audio.wav?signature=secret", asset.Path);
        Assert.False(asset.Headers.ContainsKey("Authorization"));
        Assert.False(asset.Headers.ContainsKey(Sunbird.Name));

        using var stream = await host.PostAsync(NativeSpeech, """
            {"model":"sunbirdai/orpheus-3b-tts","input":"hello","stream_format":"sse","sunbirdai":{"language":"lg"}}
            """, Sunbird);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("AQID", wire);
        Assert.Contains("speech.audio.done", wire);

        using var sdkStream = await host.PostAsync("/api/speech/stream", """
            {"model":"sunbirdai/spark-tts","text":[{"type":"text","text":"hel"},{"type":"text","text":"lo"}],
             "voice":"chosen","language":"lg","outputFormat":{"type":"wav"},"includeRawChunks":true}
            """, Sunbird);
        var sdkWire = await GatewayTests.Success(sdkStream);
        Assert.Contains("AQID", sdkWire);
        Assert.Contains("\"trace\"", sdkWire);
        Assert.DoesNotContain("signature=secret", sdkWire);
    }

    [Fact]
    public async Task Sunbird_transcription_renames_the_file_field_and_frames_a_completed_transcript()
    {
        await using var host = await Start(request => FixtureHost.Json("""
            {"audio_transcription":"hello","language":"lg","original_duration_minutes":"0.125","trace":{"hints":[1,null,"runpod"]}}
            """));
        using var native = await host.PostFormAsync(NativeTranscription, AudioForm("sunbirdai/whisper-large-v3", true, includeMime: false), Sunbird);
        var wire = await GatewayTests.Success(native);
        Assert.Contains("transcript.text.delta", wire);
        Assert.Contains("transcript.text.done", wire);
        Assert.Contains("hello", wire);
        Assert.Contains("Content-Type: audio/wav", Assert.Single(host.Requests).RawBody);
        using var sdk = await host.PostAsync("/api/transcriptions", """
            {"model":"sunbirdai/whisper-large-v3","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"sunbirdai":{"backend":"runpod","future":{"hints":[1,null]},"audio":"spoof"}}}
            """, Sunbird);
        var result = await Body(sdk);
        Assert.Equal("hello", (string?)result["text"]);
        Assert.Equal(7.5, (double?)result["durationInSeconds"]);
        Assert.Equal("runpod", (string?)result["providerMetadata"]!["sunbirdai"]!["trace"]!["hints"]![2]);
        Assert.Contains("{\"hints\":[1,null]}", host.Requests.Last().RawBody);
        using var sdkStream = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"sunbirdai/whisper-large-v3","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true}
            """, Sunbird);
        var sdkWire = await GatewayTests.Success(sdkStream);
        Assert.Contains("hello", sdkWire);
        Assert.Contains("\"trace\"", sdkWire);
        Assert.All(host.Requests, request =>
        {
            Assert.Equal("/tasks/audio/transcriptions", request.Path);
            Assert.Contains("name=audio;", request.RawBody);
            Assert.DoesNotContain("name=file;", request.RawBody);
            Assert.DoesNotContain("name=model", request.RawBody);
            Assert.DoesNotContain("name=stream", request.RawBody);
            Assert.DoesNotContain("spoof", request.RawBody);
        });
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddGWDG().AddInfercom().AddSunbirdAI(),
            additionalHttpClients: ["gwdg", "infercom", "sunbirdai", "sunbirdai-assets"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static MultipartFormDataContent AudioForm(string model, bool stream, bool includeMime = true)
    {
        var form = new MultipartFormDataContent();
        var audio = new ByteArrayContent([1, 2, 3]);
        if (includeMime) audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "audio.wav");
        form.Add(new StringContent(model, Encoding.UTF8), "model");
        form.Add(new StringContent(stream ? "true" : "false", Encoding.UTF8), "stream");
        return form;
    }

    private static HttpResponseMessage Audio() => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }
    };
}
