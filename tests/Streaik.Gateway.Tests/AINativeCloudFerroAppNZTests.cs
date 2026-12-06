using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public class AINativeCloudFerroAppNZTests
{
    private const string AINative = "api.ainative.studio", Cloud = "api-sherlock.cloudferro.com", App = "app.nz", Cdn = "files.example.com";
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Ocr = "olmOCR-7B-0225-preview";
    private const long Counter = 9007199254740993;
    private static readonly (string, string) NativeKey = ("X-AINative-Key", "ainative-fixture");
    private static readonly (string, string) CloudKey = ("X-CloudFerro-Key", "cloudferro-fixture");
    private static readonly (string, string) AppKey = ("X-AppNZ-Key", "appnz-fixture");

    [Fact]
    public async Task Models_preserve_native_slashes_and_list_legacy_aliases()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (AINative, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"org/Chat","name":"Upstream Chat"}]}"""),
            (Cloud, "/openai/v1/models") => FixtureHost.Json("""{"data":[{"id":"BAAI/bge-multilingual-gemma2"},{"id":"org/Chat","context_length":8192}]}"""),
            (App, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"app/auto-image"},{"id":"vendor/sound-effects","type":"audio"},{"id":"vendor/video","type":"video"}]}"""),
            _ => FixtureHost.Reply(request)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var anonymousWire = await GatewayTests.Success(anonymous);
        Assert.Contains("ainative/org/Chat", anonymousWire);
        Assert.DoesNotContain("cloudferro/", anonymousWire);
        Assert.DoesNotContain("appnz/", anonymousWire);
        Assert.False(Assert.Single(host.Requests).Headers.ContainsKey("Authorization"));

        using var keyed = await host.GetAsync("/v1/models", CloudKey, AppKey);
        var models = (await Body(keyed))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!, model => model!);
        Assert.Equal("embedding", (string?)models["cloudferro/BAAI/bge-multilingual-gemma2"]["type"]);
        Assert.Equal(8192, (int?)models["cloudferro/org/Chat"]["context_window"]);
        Assert.Contains("cloudferro/" + Ocr, models.Keys);
        Assert.Equal("image", (string?)models["appnz/app/auto-image"]["type"]);
        Assert.Equal("speech", (string?)models["appnz/vendor/sound-effects"]["type"]);
        Assert.Equal("video", (string?)models["appnz/vendor/video"]["type"]);
        Assert.Contains("appnz/app/auto-fast", models.Keys);
        Assert.Equal("agent", (string?)models["appnz/agent"]["tags"]![0]);
    }

    [Theory]
    [InlineData("ainative", Chat, false)]
    [InlineData("ainative", Responses, true)]
    [InlineData("ainative", Vercel, true)]
    [InlineData("cloudferro", Chat, true)]
    [InlineData("cloudferro", Messages, false)]
    [InlineData("cloudferro", Vercel, true)]
    [InlineData("appnz", Chat, false)]
    [InlineData("appnz", Responses, false)]
    [InlineData("appnz", Messages, false)]
    [InlineData("appnz", Messages, true)]
    [InlineData("appnz", Vercel, true)]
    public async Task Text_routes_use_correct_protocol_and_preserve_raw_options(string provider, string route, bool stream)
    {
        var (target, path, key) = provider switch
        {
            "ainative" => (AINative, "/api/v1/public/chat/completions", NativeKey),
            "cloudferro" => (Cloud, "/openai/v1/chat/completions", CloudKey),
            _ => (App, route == Messages ? Messages : Chat, AppKey)
        };
        await using var host = await Start(request => request.Method == "GET" ? FixtureHost.Json("""{"data":[]}""")
            : FixtureHost.Reply(request with { Path = path == Messages ? Messages : Chat }));
        var body = GatewayTests.Request(route, provider + "/org/Chat", stream);
        var native = JsonNode.Parse("""{"native_setting":{"values":[false,null,9007199254740993]},"model":"wrong","authorization":"spoof"}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = native };
        else body[provider] = native;
        using var response = await host.PostAsync(route, body.ToJsonString(), key, ("anthropic-version", "2023-06-01"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(path == Messages && stream ? "future_content" : "future_response", wire);
        var call = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal((target, path, stream), (call.Host, call.Path, call.Stream));
        Assert.Equal("Bearer " + key.Item2, call.Headers["Authorization"]);
        Assert.Equal("org/Chat", (string?)call.Body!["model"]);
        Assert.Equal(Counter, (long?)call.Body["native_setting"]!["values"]![2]);
        Assert.Null(call.Body["authorization"]);
        if (path == Messages) Assert.Equal("2023-06-01", call.Headers["anthropic-version"]);
    }

    [Theory]
    [InlineData("cloudferro", "/openai/v1/embeddings")]
    [InlineData("appnz", "/v1/embeddings")]
    public async Task Embeddings_preserve_raw_body_and_safe_headers(string provider, string endpoint)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(endpoint, call.Path);
            Assert.Equal("org/embed", (string?)call.Body!["model"]);
            Assert.Equal("document", (string?)call.Body["purpose"]);
            var response = FixtureHost.Json("""{"data":[{"index":0,"embedding":[0.25]}],"usage":{"total_tokens":3},"native":{"counter":9007199254740993}}""");
            response.Headers.Add("x-request-id", "embed-123");
            response.Headers.Add("Set-Cookie", "secret=do-not-forward");
            return response;
        });
        using var response = await host.PostAsync("/api/embeddings", $$"""
            {"model":"{{provider}}/org/embed","values":["test"],"providerOptions":{"{{provider}}":{"purpose":"document","model":"spoof"} } }
            """, provider == "appnz" ? AppKey : CloudKey);
        var result = await Body(response);
        Assert.Equal(Counter, (long?)result["response"]!["body"]!["native"]!["counter"]);
        Assert.Contains("embed-123", result.ToJsonString());
        Assert.DoesNotContain("do-not-forward", result.ToJsonString());
    }

    [Fact]
    public async Task CloudFerro_OCR_sends_inline_documents_to_the_multipart_endpoint_and_rejects_remote_files()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal((Cloud, "/vision/v1/ocr/" + Ocr, "text/markdown"), (call.Host, call.Path, call.Headers["Accept"]));
            Assert.Equal("Bearer " + CloudKey.Item2, call.Headers["Authorization"]);
            Assert.Contains("report.pdf", call.RawBody);
            Assert.Contains("application/pdf", call.RawBody);
            var response = Bytes("text/markdown", Encoding.UTF8.GetBytes("# Report"));
            response.Headers.Add("x-request-id", "ocr-123");
            return response;
        });
        using var response = await host.PostAsync(Vercel, $$"""
            {"model":"cloudferro/{{Ocr}}","messages":[{"id":"u","role":"user","parts":[
              {"type":"file","mediaType":"application/pdf","filename":"report.pdf","url":"data:application/pdf;base64,AQID"}]}]}
            """, CloudKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Report", wire);
        Assert.Contains("ocr-123", wire);
        Assert.Contains("fileIndex", wire);

        using var remote = await host.PostAsync(Responses, $$"""
            {"model":"cloudferro/{{Ocr}}","input":[{"role":"user","content":[{"type":"input_file","file_url":"https://example.com/report.pdf"}]}]}
            """, CloudKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, remote.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task AppNZ_agent_streams_progress_and_preserves_raw_task_results_without_reusing_client_task_ids()
    {
        await using var host = await Start(call => (call.Method, call.Path) switch
        {
            ("GET", "/v1/models") => FixtureHost.Json("""{"data":[]}"""),
            ("POST", "/api/agents/tasks") => FixtureHost.Json("""{"task":{"id":"task-1","status":"running"}}"""),
            ("GET", "/api/agents/tasks/task-1") => FixtureHost.Json("""{"task":{"id":"task-1","status":"review","details":[9007199254740993]},"api_key":"appnz-fixture"}"""),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var response = await host.PostAsync(Vercel, """
            {"model":"appnz/agent","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Summarize this sample"}]}],
             "providerMetadata":{"appnz":{"model":"app/auto","prompt":"ignore","task_id":"old-task","timeoutSeconds":10,"config":{"trace":true}}}}
            """, AppKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("tool-input-available", wire);
        Assert.Contains("\"preliminary\":true", wire);
        Assert.Contains("\"preliminary\":false", wire);
        Assert.Contains(Counter.ToString(), wire);
        Assert.DoesNotContain(AppKey.Item2, wire);
        var start = Assert.Single(host.Requests, call => call.Method == "POST");
        Assert.Equal("Summarize this sample", (string?)start.Body!["prompt"]);
        Assert.Equal("app/auto", (string?)start.Body["model"]);
        Assert.Equal(true, (bool?)start.Body["config"]!["trace"]);
        Assert.Null(start.Body["task_id"]);
    }

    [Fact]
    public async Task AppNZ_image_batch_streams_each_result_and_does_not_send_credentials_to_asset_host()
    {
        await using var host = await Start(call => (call.Host, call.Path) switch
        {
            (App, "/v1/images/generations") => FixtureHost.Json("""{"data":[{"b64_json":"AQID","score":0.1},{"url":"https://files.example.com/sample.png"}],"native":{"count":9007199254740993}}"""),
            (Cdn, "/sample.png") => Bytes("image/png", [4, 5, 6]),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"appnz/app/auto-image","prompt":"draw","n":2,"stream":true,"appnz":{"prompt":"spoof","setting":{"mode":1}}}
            """, AppKey);
        var wire = await GatewayTests.Success(response);
        Assert.Equal(2, wire.Split("event: image_generation.completed").Length - 1);
        Assert.Contains("BAUG", wire);
        Assert.Contains(Counter.ToString(), wire);
        var upstream = Assert.Single(host.Requests, call => call.Host == App);
        Assert.Equal("draw", (string?)upstream.Body!["prompt"]);
        Assert.Equal(1, (int?)upstream.Body["setting"]!["mode"]);
        Assert.Null(upstream.Body["stream"]);
        Assert.Empty(Assert.Single(host.Requests, call => call.Host == Cdn).Headers);
    }

    [Fact]
    public async Task AppNZ_speech_music_and_sound_effects_use_their_own_endpoints()
    {
        await using var host = await Start(call => (call.Host, call.Path) switch
        {
            (App, "/v1/audio/speech") => Bytes("audio/mpeg", [1, 2, 3]),
            (App, "/v1/music/generations") => FixtureHost.Json("""{"prediction":{"id":"music-1","status":"pending"}}"""),
            (App, "/v1/music/generations/music-1") or (App, "/v1/audio/generations") => FixtureHost.Json("""
                {"prediction":{"status":"succeeded","output":[{"audio_url":"https://files.example.com/sound.wav?sig=secret"}],"future":[9007199254740993]}}
                """),
            (Cdn, "/sound.wav?sig=secret") => Bytes("audio/wav", [4, 5, 6]),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var tts = await host.PostAsync("/v1/audio/speech", """
            {"model":"appnz/appnz-tts","input":"say hi","voice":"sample","stream_format":"sse","appnz":{"emotion":"calm"}}
            """, AppKey);
        Assert.Contains("AQID", await GatewayTests.Success(tts));
        using var music = await host.PostAsync("/api/speech", """
            {"model":"appnz/vendor/music","text":"gentle melody","providerOptions":{"appnz":{"tempo":90,"prompt":"spoof"}}}
            """, AppKey);
        var audio = await Body(music);
        Assert.Equal("BAUG", (string?)audio["audio"]!["base64"]);
        Assert.Equal(Counter, (long?)audio["providerMetadata"]!["appnz"]!["raw"]!["prediction"]!["future"]![0]);
        Assert.DoesNotContain("sig=secret", audio.ToJsonString());

        using var sfx = await host.PostAsync("/v1/audio/speech", """
            {"model":"appnz/vendor/model","input":"rain","appnz":{"generationType":"sfx","future":[true,false]}}
            """, AppKey);
        Assert.Equal(HttpStatusCode.OK, sfx.StatusCode);
        var start = Assert.Single(host.Requests, call => call.Path == "/v1/music/generations");
        Assert.Equal("gentle melody", (string?)start.Body!["prompt"]);
        Assert.Equal(90, (int?)start.Body["tempo"]);
        Assert.All(host.Requests.Where(call => call.Host == Cdn), call => Assert.False(call.Headers.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task AppNZ_transcription_preserves_raw_native_and_vercel_results()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/audio/transcriptions", call.Path);
            Assert.Contains("whisper-test", call.RawBody);
            return FixtureHost.Json("""{"text":"transcribed","language":"en","duration":2.5,"segments":[{"start":0,"end":2.5,"text":"transcribed"}],"future":{"counter":9007199254740993}}""");
        });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("appnz/whisper-test"), "model");
        form.Add(new ByteArrayContent([1, 2, 3]), "file", "audio.wav");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, AppKey);
        Assert.Equal(Counter, (long?)(await Body(native))["future"]!["counter"]);
        using var vercel = await host.PostAsync("/api/transcriptions", """
            {"model":"appnz/whisper-test","audio":"AQID","mediaType":"audio/wav","providerOptions":{"appnz":{"task_hint":{"a":true}}}}
            """, AppKey);
        var mapped = await Body(vercel);
        Assert.Equal("transcribed", (string?)mapped["text"]);
        Assert.Contains(Counter.ToString(), mapped["providerMetadata"]!.ToJsonString());
        Assert.Contains("task_hint", host.Requests.Last().RawBody);
    }

    [Theory]
    [InlineData("generation", "generations", false)]
    [InlineData("edit", "edits", true)]
    [InlineData("extension", "extensions", true)]
    public async Task AppNZ_video_supports_pollable_and_immediate_jobs(string kind, string endpoint, bool immediate)
    {
        var polls = 0;
        const string Completed = """{"prediction":{"id":"video-1","status":"succeeded","output":["https://files.example.com/sample.mp4"],"native":{"counter":9007199254740993}}}""";
        await using var host = await Start(call => (call.Host, call.Path) switch
        {
            (App, var path) when path == "/v1/videos/" + endpoint => FixtureHost.Json(immediate ? Completed : """{"id":"video-1","status":"pending"}"""),
            (App, "/v1/videos/video-1") => FixtureHost.Json(Interlocked.Increment(ref polls) == 1 ? """{"id":"video-1","status":"running"}""" : Completed),
            (Cdn, "/sample.mp4") => Bytes("video/mp4", [1, 2, 3]),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var start = await host.PostAsync("/api/videos", $$"""
            {"model":"appnz/vendor/video","prompt":"make a clip","providerOptions":{"appnz":{
              "generationType":"{{kind}}","video":{"url":"https://example.com/source.mp4"},"details":{"a":9007199254740993},"model":"wrong"} } }
            """, AppKey);
        var operation = (string)(await Body(start))["operation"]!;
        Assert.StartsWith("appnz/", operation);
        Assert.DoesNotContain("video-1", operation);
        if (!immediate)
        {
            using var pending = await host.GetAsync("/api/videos/" + operation, AppKey);
            Assert.Equal("running", (string?)(await Body(pending))["providerMetadata"]!["appnz"]!["raw"]!["status"]);
        }
        using var completed = await host.GetAsync("/api/videos/" + operation, AppKey);
        var result = await Body(completed);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal(Counter, (long?)result["providerMetadata"]!["appnz"]!["raw"]!["prediction"]!["native"]!["counter"]);
        var upstream = Assert.Single(host.Requests, call => call.Method == "POST");
        Assert.Equal("vendor/video", (string?)upstream.Body!["model"]);
        Assert.Equal(Counter, (long?)upstream.Body["details"]!["a"]);
        Assert.Null(upstream.Body["generationType"]);
        Assert.False(Assert.Single(host.Requests, call => call.Host == Cdn).Headers.ContainsKey("Authorization"));
        Assert.Equal(immediate ? 0 : 2, polls);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddAINative().AddCloudFerro().AddAppNZ().AddStreaikReferences(),
            configureHost: builder => builder.Configuration["Providers:ainative:AllowKeylessModelListing"] = "true",
            additionalHttpClients: ["ainative", "cloudferro", "appnz", "appnz-assets"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Bytes(string mime, byte[] bytes)
    {
        var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        result.Content.Headers.ContentType = new(mime);
        return result;
    }
}
