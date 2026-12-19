using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class APIPodBytePlusSmallestAITests
{
    private static readonly (string, string) APIPod = ("x-apipod-key", "pod-test-key");
    private static readonly (string, string) BytePlus = ("x-byteplus-key", "ark-test-key");
    private static readonly (string, string) SmallestAI = ("x-smallestai-key", "waves-test-key");
    private const string Chat = "/v1/chat/completions";
    private const string Ark = "ark.ap-southeast.bytepluses.com";
    private const string VideoPath = "/api/v3/contents/generations/tasks";
    private const string NativeValue = "[false,null,12345678901234567890.12345]";

    [Fact]
    public async Task Model_discovery_is_opt_in_and_preserves_routing_types_and_native_ids()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.apipod.ai", "/v1/models") => Authed(request, APIPod, FixtureHost.Json("""{"data":[{"id":"lab/chat","owned_by":"lab"}]}""")),
            (Ark, "/api/v3/models") => Authed(request, BytePlus, FixtureHost.Json("""
                {"data":[{"id":"seed-multimodal","token_limits":{"context_window":32000,"max_output_token_length":4096}},
                         {"id":"custom-image","task_type":["TextToImage"]},
                         {"id":"custom-video","modalities":{"output_modalities":["video"]}}]}
                """)),
            ("api.smallest.ai", "/waves/v1/lightning-v3.1/get_voices") => Authed(request, SmallestAI, FixtureHost.Json("""
                {"voices":[{"voiceId":"ava","displayName":"Ava","tags":{"language":["en","nl"]}},{"id":"ava"}]}
                """)),
            ("api.smallest.ai", "/atoms/v1/agent?page=1&offset=100&archived=false") => Authed(request, SmallestAI, FixtureHost.Json("""
                {"data":{"total":2,"agents":[{"_id":"agent-1","name":"Front desk"},{"_id":"archived-1","archived":true}]}}
                """)),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("apipod/", await GatewayTests.Success(unconfigured));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", APIPod, BytePlus, SmallestAI);
        var catalog = (await Body(response))["data"]!.AsArray().Where(row => row is not null).ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("lab", (string?)catalog["apipod/lab/chat"]!["owned_by"]);
        Assert.Equal(32000, (int?)catalog["byteplus/seed-multimodal"]!["context_window"]);
        Assert.Equal("image", (string?)catalog["byteplus/custom-image"]!["type"]);
        Assert.Equal("video", (string?)catalog["byteplus/custom-video"]!["type"]);
        Assert.Equal("speech", (string?)catalog["smallestai/lightning_v3.1/ava"]!["type"]);
        Assert.Equal("audio", (string?)catalog["smallestai/agent-1"]!["type"]);
        foreach (var id in new[] { "agent-1", "pulse", "pulse-2", "lightning_v3.1/ava" })
            Assert.Contains("realtime", catalog["smallestai/" + id]!["tags"]!.AsArray().Select(tag => (string?)tag));
        Assert.Equal("transcription", (string?)catalog["smallestai/pulse-2"]!["type"]);
        Assert.False(catalog["smallestai/pulse-pro"]!["tags"] is JsonArray tags && tags.Any(tag => (string?)tag == "realtime"));
        Assert.DoesNotContain("smallestai/archived-1", catalog.Keys);
    }

    [Theory]
    [InlineData("apipod", "api.apipod.ai", "/v1/chat/completions", "lab/chat", false)]
    [InlineData("apipod", "api.apipod.ai", "/v1/chat/completions", "lab/chat", true)]
    [InlineData("byteplus", Ark, "/api/v3/chat/completions", "seed-text", true)]
    [InlineData("smallestai", "api.smallest.ai", "/waves/v1/chat/completions", "electron", false)]
    public async Task Compatible_chat_preserves_native_options_and_response_extensions(string provider, string hostname, string upstream, string model, bool stream)
    {
        var key = provider switch { "apipod" => APIPod, "byteplus" => BytePlus, _ => SmallestAI };
        await using var host = await Start(request =>
        {
            Assert.Equal(hostname, request.Host);
            Assert.Equal(upstream, request.Path);
            Assert.Equal(model, (string?)request.Body!["model"]);
            Assert.Equal(NativeValue, request.Body["native"]!.ToJsonString());
            Assert.Null(request.Body[provider]);
            Assert.Null(request.Body["authorization"]);
            Assert.Equal(stream, request.Stream);
            return Authed(request, key, stream ? FixtureHost.Sse($$"""
                {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"{{model}}","choices":[{"index":0,"delta":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],"native_trace":{{NativeValue}}}
                """, "[DONE]") : FixtureHost.Json($$"""
                {"id":"chat_1","object":"chat.completion","created":1,"model":"{{model}}","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],"native_trace":{{NativeValue}}}
                """));
        });
        using var response = await host.PostAsync(Chat, $$$"""
            {"model":"{{{provider}}}/{{{model}}}","messages":[{"role":"user","content":"Hello"}],"stream":{{{stream.ToString().ToLowerInvariant()}}},
            "{{{provider}}}":{"native":{{{NativeValue}}},"authorization":"not-forwarded","model":"wrong","stream":{{{(!stream).ToString().ToLowerInvariant()}}}}}
            """, key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("native_trace", wire);
        Assert.Contains(NativeValue, wire);
        Assert.Equal(stream, wire.Contains("[DONE]", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BytePlus_responses_use_Ark_responses_not_a_chat_conversion(bool stream)
    {
        const string result = """
            {"id":"resp_1","object":"response","status":"completed","model":"seed-text","created_at":1,"output":[],"metadata":{"trace":"native"},"usage":{"input_tokens":3,"output_tokens":1,"total_tokens":4}}
            """;
        await using var host = await Start(request =>
        {
            Assert.Equal(Ark, request.Host);
            Assert.Equal("/api/v3/responses", request.Path);
            Assert.Equal("seed-text", (string?)request.Body!["model"]);
            Assert.Equal(NativeValue, request.Body["native"]!.ToJsonString());
            Assert.Equal(stream, request.Stream);
            return Authed(request, BytePlus, stream ? FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":1,"response":{{result}}}""") : FixtureHost.Json(result));
        });
        using var response = await host.PostAsync("/v1/responses", $$$"""
            {"model":"byteplus/seed-text","input":"hello","stream":{{{stream.ToString().ToLowerInvariant()}}},"byteplus":{"native":{{{NativeValue}}}}}
            """, BytePlus);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"trace\":\"native\"", wire);
        if (stream) Assert.Contains("response.completed", wire);
    }

    [Theory]
    [InlineData(128000, false)]
    [InlineData(128001, true)]
    public async Task BytePlus_uses_catalog_long_context_rates_above_the_threshold(int input, bool longContext)
    {
        const string model = "seed-2-0-pro-260328";
        await using var host = await Start(_ => FixtureHost.Json($$$"""
            {"id":"chat_1","object":"chat.completion","created":1,"model":"{{{model}}}","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":{{{input}}},"completion_tokens":5,"total_tokens":{{{input + 5}}},"prompt_tokens_details":{"cached_tokens":10} } }
            """));
        using var response = await host.PostAsync(Chat, $$"""
            {"model":"byteplus/{{model}}","messages":[{"role":"user","content":"hello"}]}
            """, BytePlus);
        var expected = (input - 10) * 0.0000005m + 10 * 0.0000001m + 5 * 0.000003m;
        Assert.Equal(longContext ? expected * 2 : expected, (decimal?)(await Body(response))["metadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData("/v1/messages", """{"model":"byteplus/seed-text","max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""")]
    [InlineData("/api/chat", """{"model":"byteplus/seed-text","messages":[{"id":"1","role":"user","parts":[{"type":"text","text":"hello"}]}]}""")]
    public async Task BytePlus_translates_messages_and_vercel_chat_without_a_unified_model(string path, string body)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v3/chat/completions", request.Path);
            Assert.Equal("seed-text", (string?)request.Body?["model"]);
            return Authed(request, BytePlus, FixtureHost.Reply(request with { Path = Chat }));
        });
        using var response = await host.PostAsync(path, body, BytePlus);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BytePlus_images_use_Ark_and_preserve_native_data_in_batch_and_streaming(bool edit)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v3/images/generations", request.Path);
            Assert.Equal("seedream-4-5", (string?)request.Body!["model"]);
            Assert.Equal(NativeValue, request.Body["native"]!.ToJsonString());
            Assert.Equal(edit ? "data:image/png;base64,AQID" : null, (string?)request.Body["image"]);
            Assert.Equal("b64_json", (string?)request.Body["response_format"]);
            return Authed(request, BytePlus, request.Stream ? FixtureHost.Sse(
                """{"type":"image_generation.partial_succeeded","created":1,"size":"2048x2048","b64_json":"AQID","trace":{"rank":1}}""",
                """{"type":"image_generation.completed","usage":{"output_tokens":4,"total_tokens":4},"diagnostic":{"flag":true}}""")
                : FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID","trace":{"rank":1}}]}"""));
        });
        var body = JsonNode.Parse($$"""{"model":"byteplus/seedream-4-5","prompt":"a tree","byteplus":{"native":{{NativeValue}}} }""")!.AsObject();
        if (edit) body["images"] = JsonNode.Parse("""[{"image_url":"data:image/png;base64,AQID"}]""");
        var route = edit ? "/v1/images/edits" : "/v1/images/generations";
        using var batch = await host.PostAsync(route, body.ToJsonString(), BytePlus);
        var image = await Body(batch);
        Assert.Equal("AQID", (string?)image["data"]?[0]?["b64_json"]);
        Assert.Equal(1, (int?)image["providerMetadata"]?["byteplus"]?["data"]?[0]?["trace"]?["rank"]);
        body["stream"] = true;
        using var stream = await host.PostAsync(route, body.ToJsonString(), BytePlus);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains(edit ? "image_edit.completed" : "image_generation.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("\"output_tokens\":4", wire);
        Assert.Contains("\"diagnostic\":{\"flag\":true}", wire);
    }

    [Fact]
    public async Task BytePlus_video_preserves_native_job_status_and_downloads_without_credentials()
    {
        var poll = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "media.example.com")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return Binary("video/mp4");
            }
            if (request.Method == "POST")
            {
                Assert.Equal(VideoPath, request.Path);
                Assert.Equal("seedance-2-0", (string?)request.Body!["model"]);
                Assert.Equal("animate", (string?)request.Body["content"]![0]!["text"]);
                Assert.Equal("first_frame", (string?)request.Body["content"]![1]!["role"]);
                Assert.False((bool?)request.Body["generate_audio"]);
                Assert.Equal(NativeValue, request.Body["native"]!.ToJsonString());
                return Authed(request, BytePlus, FixtureHost.Json("""{"id":"task-1","status":"queued","trace":{"rank":2}}"""));
            }
            Assert.Equal(VideoPath + "/task-1", request.Path);
            return Authed(request, BytePlus, Interlocked.Increment(ref poll) == 1
                ? FixtureHost.Json("""{"id":"task-1","status":"running","progress":30}""")
                : FixtureHost.Json("""{"id":"task-1","model":"seedance-2-0","status":"succeeded","content":{"video_url":"https://media.example.com/output.mp4?signature=private","fps":24},"usage":{"total_tokens":25}}"""));
        }, references: true);
        using var start = await host.PostAsync("/api/videos", $$"""
            {"model":"byteplus/seedance-2-0","prompt":"animate","generateAudio":false,"providerOptions":{"byteplus":{
            "model":"wrong","image_roles":{"first_frame":"data:image/png;base64,AQID"},"native":{{NativeValue}}} } }
            """, BytePlus);
        var started = await Body(start);
        Assert.Equal(2, (int?)started["providerMetadata"]?["byteplus"]?["trace"]?["rank"]);
        var path = "/api/videos/" + (string?)started["operation"];
        using var pending = await host.GetAsync(path, BytePlus);
        Assert.Equal(30, (int?)(await Body(pending))["providerMetadata"]?["byteplus"]?["progress"]);
        using var completed = await host.GetAsync(path, BytePlus);
        var wire = await GatewayTests.Success(completed);
        Assert.Contains("AQID", wire);
        Assert.Contains("\"fps\":24", wire);
        Assert.DoesNotContain("signature=private", wire);
    }

    [Fact]
    public async Task SmallestAI_speech_sends_native_settings_and_preserves_structured_stream_events()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("lightning_v3.1", (string?)request.Body!["model"]);
            Assert.Equal("ava", (string?)request.Body["voice_id"]);
            Assert.Equal("hello", (string?)request.Body["text"]);
            Assert.Equal(16000, (int?)request.Body["sample_rate"]);
            Assert.Equal(NativeValue, request.Body["native"]!.ToJsonString());
            if (request.Stream)
            {
                Assert.Equal("/waves/v1/tts/live", request.Path);
                return Authed(request, SmallestAI, FixtureHost.Sse(
                    """{"status":206,"audio":"AQID","alignment":{"words":["hello"]}}""",
                    """{"status":200,"done":true,"timing":{"ms":19}}"""));
            }
            Assert.Equal("/waves/v1/tts", request.Path);
            Assert.Equal("audio/wav", request.Headers["Accept"]);
            Assert.Equal("mp3", (string?)request.Body["output_format"]);
            return Authed(request, SmallestAI, Binary("application/octet-stream"));
        });
        using var batch = await host.PostAsync("/v1/audio/speech", $$"""
            {"model":"smallestai/lightning_v3.1/ava","input":"hello","voice":"ignored","response_format":"mp3",
            "smallestai":{"sampleRate":16000,"native":{{NativeValue}}} }
            """, SmallestAI);
        batch.EnsureSuccessStatusCode();
        Assert.Equal("audio/mpeg", batch.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await batch.Content.ReadAsByteArrayAsync());
        using var stream = await host.PostAsync("/api/speech/stream", $$"""
            {"model":"smallestai/lightning_v3.1/ava","text":[{"text":"hel"},{"text":"lo"}],"outputFormat":{"type":"pcm","rate":16000},
             "includeRawChunks":true,"providerOptions":{"smallestai":{"native":{{NativeValue}}} } }
            """, SmallestAI);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("\"type\":\"raw\"", wire);
        Assert.Contains("\"alignment\":{\"words\":[\"hello\"]}", wire);
        Assert.Contains("\"timing\":{\"ms\":19}", wire);
        Assert.Contains("\"type\":\"finish\"", wire);
    }

    [Fact]
    public async Task SmallestAI_transcribes_binary_and_keeps_native_transcript_fields()
    {
        await using var host = await Start(request =>
        {
            Assert.StartsWith("/waves/v1/stt/?", request.Path);
            Assert.Contains("model=pulse", request.Path);
            Assert.Contains("language=nl", request.Path);
            Assert.Contains("word_timestamps=true", request.Path);
            Assert.Equal("ABC", request.RawBody);
            return Authed(request, SmallestAI, FixtureHost.Json("""
                {"transcription":"hello","metadata":{"duration":1.25,"native":{"flags":[true,null]}},
                 "utterances":[{"text":"hello","speaker":"s1","start":0.1,"end":1.25}]}
                """));
        });
        using var result = await host.PostAsync("/api/transcriptions", """
            {"model":"smallestai/pulse","audio":"QUJD","mediaType":"audio/wav",
             "providerOptions":{"smallestai":{"language":"nl","wordTimestamps":true}} }
            """, SmallestAI);
        var response = await Body(result);
        Assert.Equal("hello", (string?)response["text"]);
        Assert.Equal("s1: hello", (string?)response["segments"]?[0]?["text"]);
        Assert.True((bool?)response["providerMetadata"]?["smallestai"]?["metadata"]?["native"]?["flags"]?[0]);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("smallestai/pulse"), "model");
        form.Add(new StringContent("nl"), "language");
        form.Add(new StringContent("word"), "timestamp_granularities[]");
        form.Add(new StringContent("true"), "stream");
        form.Add(new ByteArrayContent("ABC"u8.ToArray()) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, SmallestAI);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(native));
    }

    [Theory]
    [InlineData("pulse-2", "/console/v1/auth/token", "wat_temporary")]
    [InlineData("lightning_v3.1/fixture-voice", "/console/v1/auth/token", "wat_temporary")]
    [InlineData("agent-1", "/atoms/v1/conversation/register-call", "wct_temporary")]
    public async Task SmallestAI_issues_realtime_tokens_with_native_options(string model, string upstream, string token)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(upstream, request.Path);
            Assert.Equal(NativeValue, request.Body!["native"]!.ToJsonString());
            if (model == "agent-1")
            {
                Assert.Equal(model, (string?)request.Body["agent_id"]);
                Assert.Equal("webcall", (string?)request.Body["mode"]);
                Assert.True((bool?)request.Body["variables"]?["active"]);
                return Authed(request, SmallestAI, FixtureHost.Json("""{"status":true,"data":{"access_token":"wct_temporary","expires_in":30}}"""));
            }
            Assert.Equal(90, (int?)request.Body["ttl_seconds"]);
            return Authed(request, SmallestAI, FixtureHost.Json($$"""
                {"access_token":"wat_temporary","token_type":"Bearer","expires_in":90,"expires_at":"{{DateTimeOffset.UtcNow.AddSeconds(90):O}}"}
                """));
        });
        var options = model == "agent-1" ? "\"variables\":{\"active\":true},\"agent_id\":\"wrong\",\"mode\":\"wrong\"" : "\"ttl_seconds\":90";
        using var response = await host.PostAsync("/api/realtime/token/smallestai/" + model, $$$"""
            {"sessionConfig":{"providerOptions":{"smallestai":{"native":{{{NativeValue}}},{{{options}}}} } } }
            """, SmallestAI);
        var body = await Body(response);
        Assert.Equal(token, (string?)body["token"]);
        Assert.Equal(model switch
        {
            "agent-1" => "wss://api.smallest.ai/atoms/v1/agent/connect?token=wct_temporary",
            "pulse-2" => "wss://api.smallest.ai/waves/v1/stt/live?model=pulse-2",
            _ => "wss://api.smallest.ai/waves/v1/tts/live"
        }, (string?)body["url"]);
        Assert.True((long?)body["expiresAt"] > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, bool references = false)
        => FixtureHost.StartAsync(reply, configure: services => { if (references) services.AddStreaikReferences(); }, apiPodBytePlusSmallestAI: true);

    private static HttpResponseMessage Authed(FixtureHost.UpstreamRequest request, (string, string) key, HttpResponseMessage response)
    {
        Assert.Equal("Bearer " + key.Item2, request.Headers["Authorization"]);
        return response;
    }

    private static HttpResponseMessage Binary(string mediaType) => new(HttpStatusCode.OK)
    { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mediaType) } } };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
