using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.LangbasePipe;
using Streaik.Providers.ReByteModels;
using Streaik.Providers.RewindAI;

namespace Streaik.Gateway.Tests;

public sealed class ReByteLangbaseRewindTests
{
    private const string ReByte = "rebytemodels", Pipe = "langbasepipe", Rewind = "rewindai";
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Images = "/v1/images/generations", Speech = "/v1/audio/speech", Transcriptions = "/v1/audio/transcriptions";
    private const string Future = "{\"nested\":[null,false,3]}";
    private const string NamedPipe = "/v1/pipes/run";
    private const string AssetHost = "rewind-assets.example.test";
    private const string Models = """
        {"models":[{"id":"vendor/Text","name":"Text"},{"id":"vendor/Paint","type":"image_generation"},
        {"id":"vendor/Read","type":"tts"},{"id":"vendor/Listen","type":"stt"},{"id":"vendor/veo-3"},
        {"id":"retired","active":false},{"name":"missing ID"}]}
        """;
    private const string Batch = """
        {"id":"chat_1","created":1,"model":"vendor/Text","choices":[{"message":{"role":"assistant","content":"provider reply"},
        "finish_reason":"stop","index":0}],"future_response":{"nested":[null,false,3]}}
        """;

    [Fact]
    public async Task Discovery_keeps_static_catalog_entries_and_uses_native_rewind_models()
    {
        await using var host = await Start(r => r.Path == "/v1/models" ? FixtureHost.Json(Models) : Unexpected(r));
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("vendor/Read", await GatewayTests.Success(unkeyed));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Key(ReByte), Key(Pipe), Key(Rewind));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("Anthropic", (string?)models[$"{ReByte}/claude-opus-4.6"]!["owned_by"]);
        Assert.Equal("Langbase Pipe", (string?)models[$"{Pipe}/pipe"]!["name"]);
        foreach (var (model, type) in new[] { ("Text", "language"), ("Paint", "image"), ("Read", "speech"), ("Listen", "transcription"), ("veo-3", "video") })
            Assert.Equal(type, (string?)models[$"{Rewind}/vendor/{model}"]!["type"]);
        Assert.DoesNotContain($"{Rewind}/retired", models.Keys);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("api.rewind.ai", upstream.Host);
        Assert.False(upstream.Headers.ContainsKey("Authorization"));
    }

    public static IEnumerable<object[]> TextRoutes()
    {
        foreach (var provider in new[] { ReByte, Pipe, Rewind })
        {
            foreach (var route in new[] { Chat, Responses, Messages })
                foreach (var stream in new[] { false, true }) yield return [provider, route, stream];
            yield return [provider, Vercel, true];
        }
    }

    [Theory]
    [MemberData(nameof(TextRoutes))]
    public async Task Text_protocols_use_native_upstream_and_preserve_raw_metadata(string provider, string route, bool stream)
    {
        await using var host = await Start(r => r.Path == "/v1/models" && r.Host == "api.rewind.ai" ? FixtureHost.Json(Models)
            : r.Path is Chat or NamedPipe ? TextReply(r, provider) : Unexpected(r));
        var nativeModel = provider == Pipe ? "my-pipe" : "vendor/Text";
        var body = GatewayTests.Request(route, $"{provider}/{nativeModel}", stream);
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = JsonNode.Parse($$$$"""
            {"{{{{provider}}}}":{"future":{{{{Future}}}},"model":"forged","stream":false,"authorization":"forged","threadId":"previous-thread"},"other":{"ignored":true}}
            """);
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider));
        var output = await GatewayTests.Success(response);
        Assert.Contains("provider reply", output);
        Assert.Contains("future_response", output);
        if (provider == Pipe) Assert.Contains("pipe-thread", output);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(provider switch { ReByte => "model.rebyte.ai", Pipe => "api.langbase.com", _ => "api.rewind.ai" }, sent.Host);
        Assert.Equal(provider == Pipe ? NamedPipe : Chat, sent.Path);
        Assert.Equal($"Bearer {provider}-key", sent.Headers["Authorization"]);
        Assert.Equal(stream, (bool?)sent.Body!["stream"]);
        Assert.Equal(Future, sent.Body["future"]!.ToJsonString());
        Assert.Null(sent.Body["providerOptions"]);
        Assert.Null(sent.Body["providerMetadata"]);
        Assert.DoesNotContain("forged", sent.RawBody);
        Assert.DoesNotContain("ignored", sent.RawBody);
        Assert.Equal(provider == Pipe ? null : nativeModel, (string?)sent.Body["model"]);
        if (provider == Pipe)
        {
            Assert.Equal("my-pipe", (string?)sent.Body["name"]);
            Assert.Equal("previous-thread", (string?)sent.Body["threadId"]);
        }
    }

    [Fact]
    public async Task Pipe_key_only_runs_do_not_invent_a_name_and_credentials_are_provider_scoped()
    {
        await using var host = await Start(r => r.Path == NamedPipe
            ? FixtureHost.Json("""{"completion":"plain pipe reply","threadId":"session-1","native":{"extra":[false,null]}}""") : Unexpected(r));
        var body = GatewayTests.Request(Chat, $"{Pipe}/pipe", false).ToJsonString();
        using var rejected = await host.PostAsync(Chat, body, Key(ReByte));
        Assert.False(rejected.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        using var response = await host.PostAsync(Chat, body, Key(Pipe));
        var result = await Body(response);
        Assert.Equal("plain pipe reply", (string?)result["choices"]![0]!["message"]!["content"]);
        Assert.Equal("session-1", (string?)result["providerMetadata"]![Pipe]!["threadId"]);
        Assert.Null(Assert.Single(host.Requests).Body!["name"]);
    }

    [Fact]
    public async Task Rewind_images_support_inline_streaming_and_explicit_urls_without_leaking_asset_credentials()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            (AssetHost, "/test.png?sig=private") => Binary("image/png"),
            ("api.rewind.ai", "/v1/models") => FixtureHost.Json(Models),
            ("api.rewind.ai", Images) => FixtureHost.Json($$"""
                {"created":1,"format":"png","images":[{"url":"https://{{AssetHost}}/test.png?sig=private","future":{{Future}}},"data:image/png;base64,BAUG"]}
                """),
            _ => Unexpected(r)
        });
        const string image = """{"model":"rewindai/vendor/Paint","prompt":"draw","n":2,"providerOptions":{"rewindai":{"future":{"nested":[null,false,3]},"model":"forged"}}}""";
        using var batch = await host.PostAsync(Images, image, Key(Rewind));
        var result = await Body(batch);
        Assert.Equal("AQID", (string?)result["data"]![0]!["b64_json"]);
        Assert.Equal("BAUG", (string?)result["data"]![1]!["b64_json"]);
        Assert.Equal(Future, result["providerMetadata"]![Rewind]!["images"]![0]!["future"]!.ToJsonString());
        Assert.DoesNotContain("sig=private", result.ToJsonString());
        using var streamed = await host.PostAsync(Images, image.Insert(1, "\"stream\":true,"), Key(Rewind));
        var wire = await GatewayTests.Success(streamed);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("BAUG", wire);
        using var viaChat = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, $"{Rewind}/vendor/Paint", true).ToJsonString(), Key(Rewind));
        Assert.Contains("data:image/png;base64,AQID", await GatewayTests.Success(viaChat));
        var downloads = host.Requests.Count(r => r.Host == AssetHost);
        using var explicitUrl = await host.PostAsync(Images, image.Insert(1, "\"response_format\":\"url\","), Key(Rewind));
        Assert.Equal($"https://{AssetHost}/test.png?sig=private", (string?)(await Body(explicitUrl))["data"]![0]!["url"]);
        Assert.Equal(downloads, host.Requests.Count(r => r.Host == AssetHost));
        Assert.All(host.Requests.Where(r => r.Host == AssetHost), r => Assert.False(r.Headers.ContainsKey("Authorization")));
        var upstream = host.Requests.First(r => r.Path == Images);
        Assert.Equal("vendor/Paint", (string?)upstream.Body!["model"]);
        Assert.Equal(Future, upstream.Body["future"]!.ToJsonString());
        Assert.Null(upstream.Body["stream"]);
        using var edit = new MultipartFormDataContent { { new StringContent($"{Rewind}/vendor/Paint"), "model" }, { new StringContent("edit"), "prompt" } };
        edit.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image", "input.png");
        using var unsupported = await host.PostFormAsync("/v1/images/edits", edit, Key(Rewind));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
    }

    [Fact]
    public async Task Rewind_speech_uses_native_binary_tts_for_dedicated_and_chat_routes()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json(Models),
            "/v1/tts/" => Binary("audio/wav"),
            _ => Unexpected(r)
        });
        const string speech = """{"model":"rewindai/vendor/Read","input":"hello","voice":"my-voice","response_format":"wav","rewindai":{"future":{"nested":[null,false,3]}}}""";
        using var binary = await host.PostAsync(Speech, speech, Key(Rewind));
        Assert.Equal("audio/wav", binary.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await binary.Content.ReadAsByteArrayAsync());
        using var stream = await host.PostAsync(Speech, speech.Insert(1, "\"stream_format\":\"sse\","), Key(Rewind));
        Assert.Contains("speech.audio.done", await GatewayTests.Success(stream));
        using var api = await host.PostAsync("/api/speech", """{"model":"rewindai/vendor/Read","text":"hello","outputFormat":"wav"}""", Key(Rewind));
        var payload = await Body(api);
        Assert.Equal("AQID", (string?)payload["audio"]!["base64"]);
        Assert.Equal("audio/wav", (string?)payload["providerMetadata"]![Rewind]!["contentType"]);
        using var viaChat = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, $"{Rewind}/vendor/Read", true).ToJsonString(), Key(Rewind));
        Assert.Contains("data:audio/wav;base64,AQID", await GatewayTests.Success(viaChat));
        var native = host.Requests.First();
        Assert.Equal("hello", (string?)native.Body!["text"]);
        Assert.Equal("my-voice", (string?)native.Body["voice"]);
        Assert.Equal("wav", (string?)native.Body["format"]);
        Assert.Equal(Future, native.Body["future"]!.ToJsonString());
        Assert.Null(native.Body["stream_format"]);
    }

    [Fact]
    public async Task Rewind_transcription_maps_multipart_and_preserves_nested_native_result_where_supported()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json(Models),
            "/v1/stt/" => FixtureHost.Json($$$$"""{"data":{"transcript":"transcribed audio","language":"en","future":{{{{Future}}}}}}"""),
            _ => Unexpected(r)
        });
        using var form = new MultipartFormDataContent { { new StringContent($"{Rewind}/vendor/Listen"), "model" },
            { new StringContent("true"), "stream" }, { new StringContent($$$$"""{"{{{{Rewind}}}}":{"future":{{{{Future}}}},"file":"invalid"}}"""), "providerOptions" } };
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var native = await host.PostFormAsync(Transcriptions, form, Key(Rewind));
        Assert.Contains("transcript.text.done", await GatewayTests.Success(native));
        Assert.Contains(Future, host.Requests.First().RawBody);
        Assert.DoesNotContain("invalid", host.Requests.First().RawBody);
        using var batch = await host.PostAsync("/api/transcriptions", """{"model":"rewindai/vendor/Listen","audio":"AQID","mediaType":"audio/wav"}""", Key(Rewind));
        var transcript = await Body(batch);
        Assert.Equal("transcribed audio", (string?)transcript["text"]);
        Assert.Equal(Future, transcript["providerMetadata"]![Rewind]!["data"]!["future"]!.ToJsonString());
        using var stream = await host.PostAsync("/api/transcriptions/stream",
            """{"model":"rewindai/vendor/Listen","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true}""", Key(Rewind));
        Assert.Contains("transcribed audio", await GatewayTests.Success(stream));
        using var viaResponses = await host.PostAsync(Responses,
            """{"model":"rewindai/vendor/Listen","input":[{"role":"user","content":[{"type":"input_file","file_data":"data:audio/wav;base64,AQID","filename":"clip.wav"}]}]}""", Key(Rewind));
        Assert.Contains("transcribed audio", await GatewayTests.Success(viaResponses));
    }

    [Fact]
    public async Task Rewind_video_references_resume_across_hosts_and_remain_bound_to_credentials()
    {
        var protection = new EphemeralDataProtectionProvider();
        string operation;
        await using (var first = await Start(r => r.Path == "/v1/videos/generate-async"
            ? FixtureHost.Json($$"""{"job":{"job_id":"job-1","status":"queued"},"future":{{Future}}}""", HttpStatusCode.Accepted) : Unexpected(r), protection))
        {
            using var started = await first.PostAsync("/api/videos", """
                {"model":"rewindai/vendor/veo-3","prompt":"move","duration":2.5,"aspectRatio":"16:9","generateAudio":false,
                "providerOptions":{"rewindai":{"future":{"nested":[null,false,3]},"model":"forged"}}}
                """, Key(Rewind));
            var result = await Body(started);
            operation = $"/api/videos/{(string?)result["operation"]}";
            Assert.DoesNotContain("job-1", operation);
            Assert.Equal(Future, result["providerMetadata"]![Rewind]!["future"]!.ToJsonString());
            var sent = Assert.Single(first.Requests);
            Assert.Equal("vendor/veo-3", (string?)sent.Body!["model"]);
            Assert.Equal("2.5s", (string?)sent.Body["duration"]);
            Assert.Equal(false, (bool?)sent.Body["generateAudio"]);
        }
        var polls = 0;
        await using var second = await Start(r => (r.Host, r.Path) switch
        {
            (AssetHost, "/test.mp4?sig=private") => Binary("video/mp4"),
            ("api.rewind.ai", "/v1/jobs/job-1") => FixtureHost.Json(Interlocked.Increment(ref polls) switch
            {
                1 => """{"job":{"state":"running","progress":42}}""",
                2 => $$$$"""{"job":{"status":"completed","result":{"video_url":"https://{{{{AssetHost}}}}/test.mp4?sig=private","future":{{{{Future}}}}}}}""",
                _ => """{"job":{"status":"failed","error":{"message":"render failed"}}}"""
            }),
            _ => Unexpected(r)
        }, protection);
        using var denied = await second.GetAsync(operation, (Key(Rewind).Item1, "other-key"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Empty(second.Requests);
        using var pending = await second.GetAsync(operation, Key(Rewind));
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var completed = await second.GetAsync(operation, Key(Rewind));
        var done = await Body(completed);
        Assert.Equal("AQID", (string?)done["videos"]![0]!["data"]);
        Assert.Equal(Future, done["providerMetadata"]![Rewind]!["job"]!["result"]!["future"]!.ToJsonString());
        Assert.DoesNotContain("sig=private", done.ToJsonString());
        Assert.False(Assert.Single(second.Requests, r => r.Host == AssetHost).Headers.ContainsKey("Authorization"));
        using var failed = await second.GetAsync(operation, Key(Rewind));
        Assert.Equal("render failed", (string?)(await Body(failed))["error"]);
    }

    private static HttpResponseMessage TextReply(FixtureHost.UpstreamRequest request, string provider)
    {
        var response = request.Stream ? FixtureHost.Sse(
            $$$$"""{"id":"chat_1","created":1,"model":"vendor/Text","choices":[{"index":0,"delta":{"role":"assistant","content":"provider reply"}}],"future_response":{{{{Future}}}}}""",
            """{"id":"chat_1","created":1,"model":"vendor/Text","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", "[DONE]")
            : FixtureHost.Json(provider == Pipe ? $$$$"""{"completion":"provider reply","raw":{{{{Batch}}}},"run":{"id":"native-run"}}""" : Batch);
        if (provider == Pipe) response.Headers.Add("lb-thread-id", "pipe-thread");
        return response;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream, IDataProtectionProvider? protection = null)
        => FixtureHost.StartAsync(upstream, configure: services =>
        {
            services.AddReByteModels().AddLangbasePipe().AddRewindAI().AddStreaikReferences();
            if (protection is not null) services.AddSingleton(protection);
        }, additionalHttpClients: [ReByte, Pipe, Rewind, Rewind + "-assets"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
    private static (string, string) Key(string id) => ($"X-{id}-Key", id + "-key");
    private static HttpResponseMessage Unexpected(FixtureHost.UpstreamRequest request)
        => throw new InvalidOperationException($"Unexpected upstream request: {request.Method} {request.Host}{request.Path}");
}
