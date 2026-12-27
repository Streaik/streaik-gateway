using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class ZeaburZenMuxZenlayerTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Native = """{"nested":[null,false,9007199254740993]}""";
    private const string Zeabur = "sfo1.aihub.zeabur.ai", ZenMux = "zenmux.ai", Zenlayer = "gateway.theturbo.ai";

    [Fact]
    public async Task Model_discovery_preserves_native_ids_and_pricing_and_does_not_use_the_ZenMux_key()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (Zeabur, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"Publisher/Chat","owned_by":"Publisher"}]}"""),
            (ZenMux, "/api/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"openai/gpt-image-1"},{"id":"vendor/rerank"},{"id":"vendor/chat","context_length":12345,
                  "pricings":{"prompt":[{"value":1.25,"unit":"perMTokens"}],"completion":[{"value":2,"unit":"perMTokens"}]}}]}
                """),
            (Zenlayer, "/v1/models") => FixtureHost.Json("""[{"id":"wan2.7-image"},{"id":"viduq2"},{"id":"tts-1"},{"id":"whisper-1"}]"""),
            _ => Unexpected(request)
        });
        using var response = await host.GetAsync("/v1/models", Key("zeabur"), Key("zenmux"), Key("zenlayer"));
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("Publisher", (string?)models["zeabur/Publisher/Chat"]!["owned_by"]);
        Assert.Equal("language", (string?)models["zeabur/Publisher/Chat"]!["type"]);
        Assert.Equal("image", (string?)models["zenmux/openai/gpt-image-1"]!["type"]);
        Assert.Equal(0.00000125m, (decimal?)models["zenmux/vendor/chat"]!["pricing"]!["input"]);
        Assert.Equal(12345, (int?)models["zenmux/vendor/chat"]!["context_window"]);
        Assert.Equal("image", (string?)models["zenlayer/wan2.7-image"]!["type"]);
        Assert.Equal("video", (string?)models["zenlayer/viduq2"]!["type"]);
        Assert.Equal("speech", (string?)models["zenlayer/tts-1"]!["type"]);
        Assert.Equal("transcription", (string?)models["zenlayer/whisper-1"]!["type"]);
        Assert.DoesNotContain("Authorization", host.Requests.Single(r => r.Host == ZenMux).Headers.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("Bearer zeabur-fixture", host.Requests.Single(r => r.Host == Zeabur).Headers["Authorization"]);
        Assert.Equal("Bearer zenlayer-fixture", host.Requests.Single(r => r.Host == Zenlayer).Headers["Authorization"]);
    }

    [Theory]
    [InlineData("zeabur", Chat, false)]
    [InlineData("zeabur", Chat, true)]
    [InlineData("zeabur", Responses, false)]
    [InlineData("zeabur", Messages, true)]
    [InlineData("zeabur", Vercel, true)]
    [InlineData("zenlayer", Chat, false)]
    [InlineData("zenlayer", Responses, true)]
    [InlineData("zenlayer", Messages, false)]
    [InlineData("zenlayer", Vercel, true)]
    [InlineData("zenmux", Chat, true)]
    [InlineData("zenmux", Responses, false)]
    [InlineData("zenmux", Responses, true)]
    [InlineData("zenmux", Messages, false)]
    [InlineData("zenmux", Messages, true)]
    [InlineData("zenmux", Vercel, true)]
    public async Task Text_routes_preserve_options_and_use_native_endpoints_when_available(string id, string route, bool stream)
    {
        var nativeRoute = id == "zenmux" ? route == Vercel ? Responses : route : Chat;
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = nativeRoute }));
        var request = GatewayTests.Request(route, $"{id}/vendor/Model", stream);
        var options = JsonNode.Parse($$$"""{"future_native":{{{Native}}},"model":"wrong","stream":{{{(!stream).ToString().ToLowerInvariant()}}},"authorization":"wrong"}""")!;
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [id] = options, ["unselected"] = new JsonObject { ["leak"] = true } };
        else request["providerOptions"] = new JsonObject { [id] = options, ["unselected"] = new JsonObject { ["leak"] = true } };

        using var result = await host.PostAsync(route, request.ToJsonString(), Key(id));
        var wire = await GatewayTests.Success(result);
        Assert.Contains("hello", wire);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(id switch { "zeabur" => Zeabur, "zenmux" => ZenMux, _ => Zenlayer }, upstream.Host);
        Assert.Equal((id == "zenmux" ? "/api" : "") + nativeRoute, upstream.Path);
        Assert.Equal($"Bearer {id}-fixture", upstream.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)upstream.Body!["model"]);
        Assert.Equal(stream, (bool?)upstream.Body["stream"] ?? false);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), upstream.Body["future_native"]));
        Assert.Null(upstream.Body["authorization"]);
        Assert.Null(upstream.Body["providerOptions"]);
        Assert.Null(upstream.Body["providerMetadata"]);
        if (nativeRoute == Messages) Assert.Equal("2023-06-01", upstream.Headers["anthropic-version"]);
        if (nativeRoute == Chat || nativeRoute == Responses && stream) Assert.Contains("future_response", wire);
    }

    [Theory]
    [InlineData("zenmux")]
    [InlineData("zenlayer")]
    public async Task Embedding_and_rerank_preserve_native_options_and_metadata(string id)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/embeddings" or "/v1/embeddings" => FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.2,0.4]}],"model":"embed","usage":{"prompt_tokens":2,"total_tokens":2},"future":{"trace":[null,5]}}"""),
            "/api/v1/rerank" or "/v2/rerank" => FixtureHost.Json("""{"id":"rank-1","results":[{"index":0,"relevance_score":0.9,"document":{"id":1}}],"future":{"trace":[null,5]}}"""),
            _ => Unexpected(request)
        });
        using var embedded = await host.PostAsync("/api/embeddings", $$$"""
            {"model":"{{{id}}}/embed","values":["text"],"providerOptions":{"{{{id}}}":{"native":{{{Native}}},"input":"wrong"}} }
            """, Key(id));
        Assert.Equal(5, (int?)(await Json(embedded))["response"]!["body"]!["future"]!["trace"]![1]);
        var input = id == "zenmux" ? """{"type":"image","values":["https://example.test/photo.png"]}""" : """{"type":"text","values":["document"]}""";
        var rankOptions = id == "zenmux" ? $$$"""{"parameters":{"native":{{{Native}}},"top_n":9}}""" : $$$"""{"native":{{{Native}}},"top_n":9}""";
        using var ranked = await host.PostAsync("/api/rerank", $$$"""
            {"model":"{{{id}}}/rank","query":"query","documents":{{{input}}},"topN":1,"providerOptions":{"{{{id}}}":{{{rankOptions}}}}}
            """, Key(id));
        var rank = await Json(ranked);
        Assert.Equal(1, (int?)rank["providerMetadata"]![id]!["results"]![0]!["document"]!["id"]);
        Assert.Equal(2, host.Requests.Count);
        var embedding = host.Requests.First();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), embedding.Body!["native"]));
        Assert.Equal("text", (string?)embedding.Body["input"]![0]);
        var sent = host.Requests.Last();
        var parameters = id == "zenmux" ? sent.Body!["parameters"]! : sent.Body!;
        Assert.Equal(1, (int?)parameters["top_n"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), parameters["native"]));
        if (id == "zenmux") Assert.Equal("https://example.test/photo.png", (string?)sent.Body!["input"]!["documents"]![0]!["image"]);
    }

    [Fact]
    public async Task System_One_maps_openai_and_sdk_decisions_without_discarding_raw_answers()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal((ZenMux, "/api/v1/systemone"), (r.Host, r.Path));
            var question = Assert.Single(r.Body!["questions"]!.AsObject());
            Assert.Equal("noul", (string?)question.Value!["type"]);
            Assert.Equal("Is it ready?", (string?)question.Value!["instructions"]);
            Assert.Equal("ready", (string?)r.Body["state"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), r.Body["native"]));
            return FixtureHost.Json($$$"""
                {"request_id":"d-1","model":"systemone","answers":{"{{{question.Key}}}":{"type":"noul","noul":0.75,"provider_details":[null,true]}},"usage":{"input_tokens":3,"output_tokens":1}}
                """);
        });
        using var sdk = await host.PostAsync("/api/decisions", $$$"""
            {"model":"zenmux/systemone","state":[{"type":"text","text":"ready"}],"questions":{"check":{"type":"boolean","instructions":"Is it ready?"}},"providerOptions":{"zenmux":{"native":{{{Native}}} }} }
            """, Key("zenmux"));
        var sdkResult = await Json(sdk);
        Assert.Equal(0.75, (double?)sdkResult["answers"]!["check"]!["probability"]);
        Assert.True((bool?)sdkResult["providerMetadata"]!["zenmux"]!["answers"]!["check"]!["provider_details"]![1]);

        using var openAi = await host.PostAsync("/v1/decisions", $$$"""
            {"model":"zenmux/systemone","input":"ready","questions":[{"type":"predicate","name":"check","instructions":"Is it ready?"}],"zenmux":{"native":{{{Native}}}}}
            """, Key("zenmux"));
        var openAiResult = await Json(openAi);
        Assert.Equal("check", (string?)openAiResult["answers"]![0]!["name"]);
        Assert.Equal(0.75, (double?)openAiResult["answers"]![0]!["probability"]);
        Assert.Equal(4, (int?)openAiResult["usage"]!["total_tokens"]);
    }

    [Fact]
    public async Task ZenMux_image_edit_SSE_keeps_partial_images_and_native_events()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal((ZenMux, "/api/v1/images/edits"), (request.Host, request.Path));
            Assert.True(request.Stream);
            Assert.Equal(1, (int?)request.Body!["partial_images"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)request.Body["images"]![0]!["image_url"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), request.Body["native"]));
            return FixtureHost.Sse("""{"type":"image_edit.partial_image","b64_json":"AQI=","partial_image_index":0,"future":[null,9]}""",
                """{"type":"image_edit.completed","b64_json":"AQID","future":[null,10]}""");
        });
        using var response = await host.PostAsync("/v1/images/edits", $$$"""
            {"model":"zenmux/openai/gpt-image-1","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}],
             "stream":true,"partial_images":1,"zenmux":{"native":{{{Native}}}}}
            """, Key("zenmux"));
        var stream = await GatewayTests.Success(response);
        Assert.Contains("image_edit.partial_image", stream);
        Assert.Contains("image_edit.completed", stream);
        Assert.Contains("\"future\":[null,10]", stream);
    }

    [Fact]
    public async Task Zenlayer_Wan_edit_inlines_the_image_and_retains_the_upstream_result()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            (Zenlayer, "/v1/services/aigc/multimodal-generation/generation") => FixtureHost.Json("""
                {"output":{"choices":[{"message":{"content":[{"image":"https://media.example.test/result.webp"}]}}]},"trace":{"samples":[null,5]}}
                """),
            ("media.example.test", "/result.webp") => Media(r, "image/webp"),
            _ => Unexpected(r)
        });
        using var response = await host.PostAsync("/api/images", $$$"""
            {"model":"zenlayer/wan2.7-image","prompt":"make it blue","seed":42,
             "files":[{"type":"url","url":"https://example.test/input.png","mediaType":"image/png"}],
             "providerOptions":{"zenlayer":{"parameters":{"future":{{{Native}}} }} }}
            """, Key("zenlayer"));
        var output = await Json(response);
        Assert.Equal("data:image/webp;base64,AQID", (string?)output["images"]![0]);
        Assert.Equal(5, (int?)output["providerMetadata"]!["zenlayer"]!["trace"]!["samples"]![1]);
        var body = host.Requests.First().Body!;
        var content = body["input"]!["messages"]![0]!["content"]!;
        Assert.Equal("https://example.test/input.png", (string?)content[0]!["image"]);
        Assert.Equal("make it blue", (string?)content[1]!["text"]);
        Assert.Equal(42, (int?)body["parameters"]!["seed"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), body["parameters"]!["future"]));
    }

    [Theory]
    [InlineData("viduq2", "/v1/vidu/text2video", "/v1/vidu/tasks/video-1/creations", """{"task_id":"video-1"}""",
        """{"state":"success","creations":[{"url":"https://media.example.test/video.mp4"}],"trace":[null,5]}""")]
    [InlineData("seedance-2", "/v1/contents/generations/tasks", "/v1/contents/generations/tasks/video-1", """{"id":"video-1"}""",
        """{"status":"succeeded","content":{"video_url":"https://media.example.test/video.mp4"},"trace":[null,5]}""")]
    [InlineData("veo-3", "/v1/v1beta/models/veo-3:predictLongRunning", "/v1/v1beta/models/veo-3/operations/video-1", """{"name":"models/veo-3/operations/video-1"}""",
        """{"done":true,"response":{"generateVideoResponse":{"generatedSamples":[{"video":{"uri":"https://media.example.test/video.mp4"}}]}},"trace":[null,5]}""")]
    public async Task Zenlayer_video_jobs_poll_without_local_state_and_download_without_credentials(string model, string submit, string status, string submitted, string completed)
    {
        await using var host = await Start(r =>
        {
            if (r.Host == "media.example.test") return Media(r, "video/mp4");
            Assert.Equal(Zenlayer, r.Host);
            if (model.StartsWith("veo", StringComparison.Ordinal))
            {
                Assert.Equal("zenlayer-fixture", r.Headers["x-goog-api-key"]);
                Assert.False(r.Headers.ContainsKey("Authorization"));
            }
            else Assert.Equal("Bearer zenlayer-fixture", r.Headers["Authorization"]);
            return r.Path == submit ? FixtureHost.Json(submitted) : r.Path == status ? FixtureHost.Json(completed) : Unexpected(r);
        });
        using var initial = await host.PostAsync("/api/videos", $$$"""
            {"model":"zenlayer/{{{model}}}","prompt":"move","duration":5,"providerOptions":{"zenlayer":{"model":"wrong","future":{{{Native}}} }} }
            """, Key("zenlayer"));
        var operation = (string)(await Json(initial))["operation"]!;
        Assert.StartsWith("zenlayer/", operation);
        using var finish = await host.GetAsync("/api/videos/" + operation, Key("zenlayer"));
        var result = await Json(finish);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal(5, (int?)result["providerMetadata"]!["zenlayer"]!["trace"]![1]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), host.Requests.First().Body!["future"]));
        Assert.Equal(new[] { submit, status, "/video.mp4" }, host.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task ZenMux_native_audio_streams_preserve_provider_data()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/audio/speech" => FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID","native":[null,5]}""",
                """{"type":"speech.audio.done","usage":{"input_tokens":1,"output_tokens":2},"native":[null,6]}"""),
            "/api/v1/audio/transcriptions" => FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"heard","extra":[null]}""",
                """{"type":"transcript.text.done","text":"heard","native":[null,7]}"""),
            _ => Unexpected(r)
        });
        using var speech = await host.PostAsync("/api/speech/stream", $$$"""
            {"model":"zenmux/tts-1","text":[{"type":"text","text":"speak"}],"includeRawChunks":true,
             "providerOptions":{"zenmux":{"future":{{{Native}}} }} }
            """, Key("zenmux"));
        var audio = await GatewayTests.Success(speech);
        Assert.Contains("AQID", audio);
        Assert.Contains("\"native\":[null,6]", audio);
        using var transcript = await host.PostAsync("/api/transcriptions/stream", $$$"""
            {"model":"zenmux/whisper-1","audio":"AQID","inputAudioFormat":{"type":"audio/wav"},"includeRawChunks":true,
             "providerOptions":{"zenmux":{"future":{{{Native}}} }} }
            """, Key("zenmux"));
        var text = await GatewayTests.Success(transcript);
        Assert.Contains("heard", text);
        Assert.Contains("\"native\":[null,7]", text);
        Assert.True((bool?)host.Requests.First().Body!["stream"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), host.Requests.First().Body!["future"]));
        var upstream = host.Requests.Last().Body!;
        Assert.Equal("AQID", (string?)upstream["input_audio"]!["data"]);
        Assert.Equal("wav", (string?)upstream["input_audio"]!["format"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), upstream["future"]));
    }

    [Fact]
    public async Task ZenMux_batch_audio_translates_the_provider_json_envelopes()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/v1/audio/speech" => FixtureHost.Json("""{"audio":"AQID","mime_type":"audio/pcm","native":[null,8]}"""),
            "/api/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"hello","usage":{"seconds":1.25},"native":[null,9]}"""),
            _ => Unexpected(r)
        });
        using var audio = await host.PostAsync("/api/speech", """{"model":"zenmux/tts-1","text":"hello"}""", Key("zenmux"));
        var speech = await Json(audio);
        Assert.Equal("AQID", (string?)speech["audio"]!["base64"]);
        Assert.Equal(8, (int?)speech["providerMetadata"]!["zenmux"]!["native"]![1]);
        Assert.Equal("pcm", (string?)host.Requests.First().Body!["response_format"]);
        Assert.False((bool?)host.Requests.First().Body!["stream"]);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("zenmux/whisper-1"), "model");
        form.Add(new StringContent("true"), "enable_itn");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/mpeg") } }, "file", "speech.mp3");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Key("zenmux"));
        var result = await Json(transcript);
        Assert.Equal("hello", (string?)result["text"]);
        Assert.Equal("duration", (string?)result["usage"]!["type"]);
        Assert.Equal(9, (int?)result["native"]![1]);
        var input = host.Requests.Last().Body!;
        Assert.Equal("mp3", (string?)input["input_audio"]!["format"]);
        Assert.Equal("AQID", (string?)input["input_audio"]!["data"]);
        Assert.True((bool?)input["enable_itn"]);
    }

    [Fact]
    public async Task Zenlayer_audio_batch_endpoints_supply_existing_stream_adapters()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/audio/speech" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/mpeg") } } },
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"heard","native":[null,5]}"""),
            _ => Unexpected(r)
        });
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"zenlayer/tts-1","input":"say it","stream_format":"sse"}""", Key("zenlayer"));
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        using var transcript = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"zenlayer/whisper-1","audio":"AQID","inputAudioFormat":{"type":"audio/wav"}}
            """, Key("zenlayer"));
        var text = await GatewayTests.Success(transcript);
        Assert.Contains("heard", text);
        Assert.Contains("\"native\":[null,5]", text);
        Assert.False(host.Requests.First().Stream);
        Assert.False(host.Requests.Last().Stream);
    }

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"{provider}-fixture");
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply) => FixtureHost.StartAsync(reply,
        configure: services => services.AddZeabur().AddZenMux().AddZenlayer(),
        additionalHttpClients: ["zeabur", "zenmux", "zenmux-assets", "zenlayer", "zenlayer-assets"]);
    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Unexpected(FixtureHost.UpstreamRequest r) => throw new InvalidOperationException($"Unexpected fixture request: {r.Method} {r.Host}{r.Path}");
    private static HttpResponseMessage Media(FixtureHost.UpstreamRequest r, string type)
    {
        Assert.False(r.Headers.ContainsKey("Authorization"));
        Assert.False(r.Headers.ContainsKey("x-goog-api-key"));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } } };
    }
}
