using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class FastInfraMurmelTests
{
    private const string FastKey = "fastinfra-fixture-key", MurmelKey = "murmel-fixture-key";
    private static readonly (string, string) FastHeader = ("X-fastinfra-Key", FastKey);

    [Fact]
    public async Task FastInfra_discovers_video_without_mislabeling_media_and_reports_per_token_pricing()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/videos/models" => Fast(request, """{"data":[{"id":"alibaba/wan-2.6","object":"video.model"}]}"""),
            "/v1/models" => Fast(request, """{"data":[{"id":"alibaba/wan-2.6"},{"id":"nomic-embed-text"},{"id":"openai/whisper-large-v3-turbo"},{"id":"qwen/qwen3.6-27b"},{"id":"vendor/other-audio"}]}"""),
            "/pricing.json" => Prices(request),
            "/v1/voices" => FixtureHost.Json("""{"voices":[]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models");
        var catalog = (await Read(response))["data"]!.AsArray();
        JsonNode Card(string model) => Assert.Single(catalog, item => (string?)item?["id"] == $"fastinfra/{model}")!;
        Assert.Equal("video", (string?)Card("alibaba/wan-2.6")["type"]);
        Assert.Equal("embedding", (string?)Card("nomic-embed-text")["type"]);
        Assert.Equal("transcription", (string?)Card("openai/whisper-large-v3-turbo")["type"]);
        Assert.Equal("speech", (string?)Card("hexgrad/kokoro-82m")["type"]);
        var chat = Card("qwen/qwen3.6-27b");
        Assert.Equal("language", (string?)chat["type"]);
        Assert.Equal(0.000000486m, (decimal?)chat["pricing"]?["input"]);
        Assert.DoesNotContain(catalog, item => (string?)item?["id"] == "fastinfra/vendor/other-audio");
    }

    [Fact]
    public async Task FastInfra_reuses_compatible_chat_and_embeddings()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/videos/models") return Fast(request, """{"data":[]}""");
            if (request.Path == "/v1/chat/completions")
            {
                Assert.Equal("qwen/qwen3.6-27b", (string?)request.Body?["model"]);
                Assert.True((bool?)request.Body?["enable_thinking"]);
                Assert.False((bool?)request.Body?["store"]);
                return Fast(request, """{"id":"chat_1","object":"chat.completion","model":"qwen/qwen3.6-27b","created":1710000000,"choices":[{"index":0,"message":{"role":"assistant","content":"answer"},"finish_reason":"stop"}],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}}""");
            }
            Assert.Equal("/v1/embeddings", request.Path);
            Assert.Equal("text-embedding-3-small", (string?)request.Body?["model"]);
            Assert.Equal(128, (int?)request.Body?["dimensions"]);
            return Fast(request, """{"object":"list","model":"nomic-embed-text","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2}}""");
        });
        using var chat = await host.PostAsync("/v1/chat/completions", """{"model":"fastinfra/qwen/qwen3.6-27b","messages":[{"role":"user","content":"Hello"}],"enable_thinking":true,"store":false}""");
        Assert.Equal("answer", (string?)(await Read(chat))["choices"]?[0]?["message"]?["content"]);
        using var embeddings = await host.PostAsync("/v1/embeddings", """{"model":"fastinfra/text-embedding-3-small","input":["test"],"dimensions":128}""");
        Assert.Equal(0.5, (double?)(await Read(embeddings))["data"]?[0]?["embedding"]?[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FastInfra_polls_video_on_the_existing_route(bool completes)
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/videos")
            {
                Assert.Equal("alibaba/wan-2.6", (string?)request.Body?["model"]);
                Assert.Equal(5, (int?)request.Body?["duration"]);
                Assert.Equal("16:9", (string?)request.Body?["aspect_ratio"]);
                return Fast(request, """{"id":"video_fixture","status":"queued"}""", HttpStatusCode.Accepted);
            }
            Assert.Equal("/v1/videos/video_fixture", request.Path);
            if (++polls == 1) return Fast(request, """{"id":"video_fixture","status":"in_progress"}""");
            return Fast(request, completes
                ? """{"id":"video_fixture","status":"completed","data":[{"format":"mp4","b64_json":"AQIDBA=="}],"usage":{"prompt_tokens":18,"completion_tokens":5000}}"""
                : """{"id":"video_fixture","status":"failed","error":"Render failed."}""");
        }, headerAuth: true);
        using var submit = await host.PostAsync("/api/videos", """{"model":"fastinfra/alibaba/wan-2.6","prompt":"A silent mountain scene","providerOptions":{"fastinfra":{"duration":5,"aspect_ratio":"16:9"}}}""", FastHeader);
        var operation = (string?)(await Read(submit))["operation"];
        Assert.NotNull(operation);
        using var pending = await host.GetAsync("/api/videos/" + operation, FastHeader);
        Assert.Equal("in_progress", (string?)(await Read(pending))["providerMetadata"]?["fastinfra"]?["status"]);
        using var final = await host.GetAsync("/api/videos/" + operation, FastHeader);
        var result = await Read(final);
        if (completes)
        {
            Assert.Equal("video/mp4", (string?)result["videos"]?[0]?["mediaType"]);
            Assert.Equal(5000, (int?)result["providerMetadata"]?["fastinfra"]?["usage"]?["completion_tokens"]);
        }
        else Assert.Equal("Render failed.", (string?)result["error"]);
    }

    [Fact]
    public async Task Media_models_on_chat_return_provider_executed_tool_results()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/speech" => Bytes("audio/wav"),
            "/v1/transcribe" => FixtureHost.Json("""{"text":"Hallo","language":"nl","segments":[{"text":"Hallo","start":0,"end":0.5,"speaker":"speaker_1"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = GatewayTests.Request("/api/chat", "fastinfra/tts-1", true);
        body["providerMetadata"] = JsonNode.Parse("""{"fastinfra":{"voice":"af_heart"}}""");
        using var speech = await host.PostAsync("/api/chat", body.ToJsonString());
        var audio = await GatewayTests.Success(speech);
        Assert.Contains("synthesize_speech", audio);
        Assert.Contains("AQIDBA==", audio);
        body = GatewayTests.Request("/api/chat", "murmel/transcribe", true);
        body["messages"]![0]!["parts"] = JsonNode.Parse("""[{"type":"file","mediaType":"video/mp4","url":"data:video/mp4;base64,AQIDBA=="}]""");
        body["providerMetadata"] = JsonNode.Parse("""{"murmel":{"store":false,"identify_speakers":true}}""");
        using var transcription = await host.PostAsync("/api/chat", body.ToJsonString());
        var transcript = await GatewayTests.Success(transcription);
        Assert.Contains("transcribe_audio", transcript);
        Assert.Contains("speaker_1", transcript);
        Assert.Contains("\r\nfalse\r\n", host.Requests.Last().RawBody);
    }

    [Fact]
    public async Task FastInfra_speech_streaming_is_selected_by_the_protocol_and_transcription_keeps_native_formats()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer " + FastKey, request.Headers["Authorization"]);
            if (request.Path == "/v1/audio/speech")
            {
                var format = (string?)request.Body?["response_format"];
                Assert.Equal("nl", (string?)request.Body?["language"]);
                Assert.Null(request.Body?["stream_format"]);
                if (format == "pcm") Assert.True((bool?)request.Body?["stream"]);
                else Assert.Null(request.Body?["stream"]);
                var reply = Bytes(format == "pcm" ? "application/octet-stream" : "audio/wav");
                if (format == "pcm") reply.Headers.Add("X-Speech-Stream", "1");
                return reply;
            }
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.Contains("name=file", request.RawBody);
            Assert.Contains("whisper-1", request.RawBody);
            Assert.Contains("verbose_json", request.RawBody);
            Assert.DoesNotContain("name=stream", request.RawBody);
            return Fast(request, """{"text":"test","duration":1.2,"segments":[{"text":"test","start":0,"end":1.2}]}""");
        });
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"fastinfra/chatterbox","input":"Hallo","language":"nl","stream":true}""");
        Assert.Equal("audio/wav", speech.Content.Headers.ContentType?.MediaType);
        using var stream = await host.PostAsync("/v1/audio/speech", """{"model":"fastinfra/chatterbox","input":"Hallo","language":"nl","response_format":"pcm","stream_format":"audio"}""");
        Assert.Equal("1", Assert.Single(stream.Headers.GetValues("X-Speech-Stream")));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await stream.Content.ReadAsByteArrayAsync());
        using var form = FileForm("fastinfra/whisper-1", "verbose_json");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form);
        Assert.Equal(1.2, (double?)(await Read(transcript))["segments"]?[0]?["end"]);
        using var streaming = FileForm("fastinfra/whisper-1", "json");
        streaming.Add(new StringContent("true"), "stream");
        using var unsupported = await host.PostFormAsync("/v1/audio/transcriptions", streaming);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
    }

    [Fact]
    public async Task Murmel_discovers_each_accounts_voice_ids_without_sample_urls()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/voices", request.Path);
            var suffix = request.Headers["X-API-Key"] == MurmelKey ? "first" : "second";
            return FixtureHost.Json($$"""{"voices":[{"id":"{{suffix}}","voice_id":"not-the-selectable-id","own":true,"name":"Private voice","sample_url":"https://invalid.example/sample?signature=fixture"}]}""");
        }, headerAuth: true);
        using var a = await host.GetAsync("/v1/models", ("X-murmel-Key", MurmelKey));
        using var b = await host.GetAsync("/v1/models", ("X-murmel-Key", "another-fixture-key"));
        var first = await GatewayTests.Success(a);
        var second = await GatewayTests.Success(b);
        Assert.Contains("murmel/speech/first", first);
        Assert.Contains("murmel/speech/second", second);
        Assert.DoesNotContain("murmel/speech/first", second);
        Assert.DoesNotContain("sample", first);
        Assert.DoesNotContain("not-the-selectable-id", first);
        Assert.Equal(2, host.Requests.Count(request => request.Path == "/v1/voices"));
    }

    [Fact]
    public async Task Murmel_preserves_diarization_word_timings_and_store_false_and_synthesizes_mp3()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(MurmelKey, request.Headers["X-API-Key"]);
            if (request.Path == "/v1/speech")
            {
                Assert.Equal("custom-voice", (string?)request.Body?["voice"]);
                Assert.Equal("Hallo", (string?)request.Body?["text"]);
                Assert.Equal("Intro", (string?)request.Body?["name"]);
                Assert.Equal("mp3", (string?)request.Body?["response_format"]);
                Assert.Equal(0.8, (double?)request.Body?["speed"]);
                return Bytes("audio/mpeg");
            }
            Assert.Equal("/v1/transcribe", request.Path);
            Assert.Contains("name=audio", request.RawBody);
            Assert.Contains("name=store", request.RawBody);
            Assert.Contains("\r\nfalse\r\n", request.RawBody);
            Assert.Contains("name=identify_speakers", request.RawBody);
            Assert.Contains("Streaik, Murmel", request.RawBody);
            return FixtureHost.Json("""{"id":"fixture","status":"completed","text":"Hallo","language":"nl","duration_seconds":1.6,"segments":[{"start":0.1,"end":0.5,"text":"Hallo","speaker":"speaker_1","words":[{"start":0.1,"end":0.5,"word":"Hallo"}]}]}""");
        });
        using var transcript = await host.PostAsync("/api/transcriptions", """{"model":"murmel/transcribe","audio":"AQIDBA==","mediaType":"video/mp4","providerOptions":{"murmel":{"identify_speakers":true,"store":false,"hotwords":"Streaik, Murmel"}}}""");
        var result = await Read(transcript);
        Assert.Equal(1.6, (double?)result["durationInSeconds"]);
        Assert.Equal("speaker_1", (string?)result["providerMetadata"]?["murmel"]?["segments"]?[0]?["speaker"]);
        Assert.Equal(0.5, (double?)result["providerMetadata"]?["murmel"]?["segments"]?[0]?["words"]?[0]?["end"]);
        using var speech = await host.PostAsync("/api/speech", """{"model":"murmel/speech/custom-voice","text":"Hallo","speed":0.8,"providerOptions":{"murmel":{"name":"Intro"}}}""");
        Assert.Equal("AQIDBA==", (string?)(await Read(speech))["audio"]?["base64"]);
        using var callback = await host.PostAsync("/api/transcriptions", """{"model":"murmel/transcribe","audio":"AQIDBA==","mediaType":"audio/mpeg","providerOptions":{"murmel":{"callback_url":"https://invalid.example"}}}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, callback.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond, bool headerAuth = false)
        => FixtureHost.StartAsync(respond, headerAuth: headerAuth, additionalHttpClients: ["fastinfra", "fastinfra-prices", "murmel"], configureHost: builder =>
        {
            if (!headerAuth) builder.Configuration["Providers:murmel:ApiKey"] = MurmelKey;
            if (!headerAuth) builder.Configuration["Providers:fastinfra:ApiKey"] = FastKey;
            builder.Services.AddFastInfra().AddMurmel().AddStreaikReferences();
        });

    private static HttpResponseMessage Fast(FixtureHost.UpstreamRequest request, string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        Assert.Equal("Bearer " + FastKey, request.Headers["Authorization"]);
        return FixtureHost.Json(json, status);
    }

    private static HttpResponseMessage Prices(FixtureHost.UpstreamRequest request)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        return FixtureHost.Json("""{"unit":"usd_per_million_tokens","models":[{"id":"qwen/qwen3.6-27b","category":"vision","input":0.486,"output":3.456},{"id":"vendor/other-audio","category":"audio","input":1,"output":1}]}""");
    }

    private static MultipartFormDataContent FileForm(string model, string format)
    {
        var file = new ByteArrayContent([1, 2, 3, 4]);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        return new() { { file, "file", "clip.mp3" }, { new StringContent(model), "model" }, { new StringContent(format), "response_format" } };
    }

    private static HttpResponseMessage Bytes(string type) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3, 4]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } }
    };

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
