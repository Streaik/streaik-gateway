using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class TheOldAPISyntheticTokenLabTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Images = "/v1/images/generations", Edits = "/v1/images/edits", Transcriptions = "/v1/audio/transcriptions";
    private const string Native = """{"nested":[null,0,false,{"empty":[]}]}""";
    private static readonly (string Name, string Value) TokenLab = Key("tokenlab");

    [Fact]
    public async Task Discovery_uses_the_correct_endpoints_and_preserves_catalog_fields()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("theoldllm.com", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Old","owned_by":"vendor"}]}"""),
            ("api.synthetic.new", "/v1/models") => FixtureHost.Json("""
                {"data":[{"id":"hf:vendor/Chat","name":"Synthetic Chat","hugging_face_id":"vendor/Chat","context_length":8192,
                          "max_output_length":4096,"pricing":{"prompt":"$0.000002","completion":"$0.000003"}},
                         {"id":"hf:vendor/NoContext","max_output_length":2048}]}
                """),
            ("api.tokenlab.sh", "/v1beta/models") => FixtureHost.Json("""
                {"data":[{"name":"models/vendor/Chat"},{"name":"vendor/Media","types":["speech","video","video"]}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("tokenlab/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("theoldapi"), Key("synthetic"), TokenLab);
        var models = (await Read(response))["data"]!.AsArray();
        JsonNode Model(string id) => models.Single(item => (string?)item!["id"] == id)!;
        Assert.Equal("vendor", (string?)Model("theoldapi/vendor/Old")["owned_by"]);
        Assert.Equal(8192, (int?)Model("synthetic/hf:vendor/Chat")["context_window"]);
        Assert.Equal(2048, (int?)Model("synthetic/hf:vendor/NoContext")["max_tokens"]);
        Assert.Equal("embedding", (string?)Model("synthetic/hf:nomic-ai/nomic-embed-text-v1.5")["type"]);
        Assert.Equal("language", (string?)Model("tokenlab/models/vendor/Chat")["type"]);
        Assert.Equal(new[] { "speech", "video" }, models.Where(item => (string?)item!["id"] == "tokenlab/vendor/Media")
            .Select(item => (string?)item!["type"]).Order().ToArray());
        Assert.All(host.Requests, request => Assert.StartsWith("Bearer fixture-", request.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("theoldapi", Chat, false, Chat)]
    [InlineData("theoldapi", Messages, true, Messages)]
    [InlineData("theoldapi", Responses, false, Chat)]
    [InlineData("theoldapi", Vercel, true, Chat)]
    [InlineData("synthetic", Chat, true, "/openai/v1/chat/completions")]
    [InlineData("synthetic", Messages, false, "/anthropic/v1/messages")]
    [InlineData("synthetic", Responses, true, "/openai/v1/chat/completions")]
    [InlineData("synthetic", Vercel, true, "/openai/v1/chat/completions")]
    [InlineData("tokenlab", Chat, true, Chat)]
    [InlineData("tokenlab", Messages, false, Messages)]
    [InlineData("tokenlab", Responses, false, Responses)]
    [InlineData("tokenlab", Responses, true, Responses)]
    [InlineData("tokenlab", Vercel, true, Chat)]
    public async Task Text_routes_preserve_native_json_and_select_the_correct_upstream(string provider, string route, bool stream, string endpoint)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = request.Path.Replace("/openai", "").Replace("/anthropic", "") }));
        var body = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hi"}""",
            Vercel => """{"messages":[{"id":"turn","role":"user","parts":[{"type":"text","text":"hi"}]}]}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hi"}]}""",
            _ => """{"messages":[{"role":"user","content":"hi"}]}"""
        })!.AsObject();
        body["model"] = provider + "/vendor/Model";
        body["stream"] = stream;
        var options = JsonNode.Parse(Native)!.AsObject();
        options["model"] = "ignored";
        options["api_key"] = "ignored";
        body[route == Vercel ? "providerMetadata" : "providerOptions"] = new JsonObject { [provider] = options, ["unrelated"] = new JsonObject { ["other"] = true } };
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), Key(provider == "synthetic" ? "tokenlab" : "synthetic"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route == Messages || route == Chat || route == Responses && provider == "tokenlab") Assert.Contains("future_", wire);
        var upstream = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(endpoint, upstream.Path);
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal("vendor/Model", (string?)upstream.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native)!["nested"], upstream.Body["nested"]));
        Assert.Null(upstream.Body["api_key"]);
        Assert.Null(upstream.Body["providerOptions"]);
        Assert.Null(upstream.Body["other"]);
        Assert.Equal($"Bearer fixture-{provider}", upstream.Headers["Authorization"]);
    }

    [Fact]
    public async Task Synthetic_embeddings_use_native_options_and_keep_response_metadata()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"object":"list","data":[{"index":0,"object":"embedding","embedding":[0.5]}],"usage":{"prompt_tokens":1,"total_tokens":1},
             "trace":{"nested":[null,0,false]}}
            """));
        using var result = await host.PostAsync("/api/embeddings", """
            {"model":"synthetic/hf:nomic-ai/nomic-embed-text-v1.5","values":["hello"],
             "providerOptions":{"synthetic":{"input":"ignored","native":[null,0,false]}}}
            """, Key("synthetic"));
        Assert.Equal("[null,0,false]", (await Read(result))["response"]!["body"]!["trace"]!["nested"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/openai/v1/embeddings", sent.Path);
        Assert.Equal("hello", (string?)sent.Body!["input"]![0]);
        Assert.Equal("[null,0,false]", sent.Body["native"]!.ToJsonString());
    }

    [Fact]
    public async Task TokenLab_images_poll_inline_and_keep_native_metadata_and_all_completion_events()
    {
        await using var host = await Start(request => request.Path switch
        {
            Images => FixtureHost.Json("""{"task_id":"img-1","status":"queued","poll_url":"https://api.tokenlab.sh/v1/tasks/img-1"}"""),
            "/v1/tasks/img-1" => FixtureHost.Json("""
                {"status":"completed","result":{"images":[{"url":"https://assets.example.com/image.png?sig=private"},{"b64_json":"BAUG"}]},"trace":{"attempts":[1,null]}}
                """),
            "/image.png?sig=private" => Binary("image/png"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Images, """
            {"model":"tokenlab/vendor/Image","prompt":"draw","n":2,"stream":true,"providerOptions":{"tokenlab":{"nested":[null,0,false]}}}
            """, TokenLab);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("AQID", stream);
        Assert.Contains("BAUG", stream);
        Assert.Contains("\"attempts\":[1,null]", stream);
        Assert.DoesNotContain("sig=private", stream);
        Assert.Equal("[null,0,false]", host.Requests.First().Body!["nested"]!.ToJsonString());
        Assert.Null(host.Requests.First().Body!["stream"]);
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task TokenLab_images_support_primitive_references_and_native_multipart_edits()
    {
        await using var host = await Start(request => request.Path == Edits
            ? FixtureHost.Json("""{"data":[{"b64_json":"AQID"}]}""") : throw new InvalidOperationException(request.Path));
        using var primitive = await host.PostAsync("/api/images", """
            {"model":"tokenlab/vendor/Image","prompt":"edit","files":[{"type":"file","data":"AQID","mediaType":"image/png"}],"aspectRatio":"1:1"}
            """, TokenLab);
        Assert.Contains("AQID", await GatewayTests.Success(primitive));
        Assert.Equal("data:image/png;base64,AQID", (string?)host.Requests.First().Body!["images"]![0]);
        Assert.Equal("1:1", (string?)host.Requests.First().Body!["aspect_ratio"]);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("tokenlab/vendor/Image"), "model");
        form.Add(new StringContent("edit"), "prompt");
        form.Add(new StringContent("""{"tokenlab":{"nested":[null,0,false],"model":"ignored"}}"""), "providerMetadata");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image", "input.png");
        using var native = await host.PostFormAsync(Edits, form, TokenLab);
        Assert.Contains("AQID", await GatewayTests.Success(native));
        Assert.Contains("input.png", host.Requests.Last().RawBody);
        Assert.Contains("[null,0,false]", host.Requests.Last().RawBody);
        Assert.DoesNotContain("ignored", host.Requests.Last().RawBody);
    }

    [Fact]
    public async Task TokenLab_audio_supports_Vercel_batch_and_OpenAI_SSE()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/speech" => Binary("audio/wav"),
            Transcriptions => FixtureHost.Json("""{"transcription":"hello","language":"nl","trace":{"stages":[1,null]}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"tokenlab/vendor/Voice","text":"hi","voice":"v","language":"nl","instructions":"slowly","providerOptions":{"tokenlab":{"native":false}}}
            """, TokenLab);
        Assert.Equal("AQID", (string?)(await Read(speech))["audio"]!["base64"]);
        Assert.Equal("nl", (string?)host.Requests.Last().Body!["language"]);
        Assert.Equal("slowly", (string?)host.Requests.Last().Body!["instructions"]);
        Assert.False((bool?)host.Requests.Last().Body!["native"]);
        using var speechStream = await host.PostAsync("/v1/audio/speech", """
            {"model":"tokenlab/vendor/Voice","input":"hi","voice":"v","stream_format":"sse"}
            """, TokenLab);
        Assert.Contains("speech.audio.done", await GatewayTests.Success(speechStream));
        Assert.Null(host.Requests.Last().Body!["stream_format"]);

        using var transcription = await host.PostAsync("/api/transcriptions", """
            {"model":"tokenlab/vendor/STT","audio":"AQID","mediaType":"audio/wav","providerOptions":{"tokenlab":{"hints":["word",null]}}}
            """, TokenLab);
        var result = await Read(transcription);
        Assert.Equal("hello", (string?)result["text"]);
        Assert.Equal("[1,null]", result["providerMetadata"]!["tokenlab"]!["trace"]!["stages"]!.ToJsonString());
        Assert.Contains("[\"word\",null]", host.Requests.Last().RawBody);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("tokenlab/vendor/STT"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var transcriptionStream = await host.PostFormAsync(Transcriptions, form, TokenLab);
        var events = await GatewayTests.Success(transcriptionStream);
        Assert.Contains("transcript.text.done", events);
        Assert.Contains("hello", events);
    }

    [Fact]
    public async Task TokenLab_video_reports_progress_and_inlines_results_without_forwarding_credentials()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/videos/generations" => FixtureHost.Json("""{"task_id":"vid-1","status":"queued","poll_url":"/v1/tasks/vid-1"}"""),
            "/v1/tasks/vid-1" when Interlocked.Increment(ref polls) == 1 => FixtureHost.Json("""{"status":"running","progress":42}"""),
            "/v1/tasks/vid-1" => FixtureHost.Json("""{"status":"done","output":{"video_url":"https://assets.example.com/video.mp4?sig=private"}}"""),
            "/video.mp4?sig=private" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"tokenlab/vendor/Video","prompt":"animate","duration":4,"image":{"type":"file","data":"AQID","mediaType":"image/png"},
             "providerOptions":{"tokenlab":{"nested":[null,0,false],"model":"ignored"}}}
            """, TokenLab);
        var operation = (string)(await Read(start))["operation"]!;
        Assert.Equal("data:image/png;base64,AQID", (string?)host.Requests.First().Body!["image"]);
        Assert.Equal("vendor/Video", (string?)host.Requests.First().Body!["model"]);
        using var pending = await host.GetAsync($"/api/videos/{operation}", TokenLab);
        Assert.Equal(42, (int?)(await Read(pending))["providerMetadata"]!["tokenlab"]!["response"]!["progress"]);
        using var completed = await host.GetAsync($"/api/videos/{operation}", TokenLab);
        var result = await Read(completed);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.DoesNotContain("sig=private", result.ToJsonString());
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task TokenLab_rejects_an_untrusted_poll_destination_without_following_it()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"task_id":"vid-1","status":"queued","poll_url":"https://assets.example.com/v1/tasks/vid-1"}
            """));
        using var response = await host.PostAsync("/api/videos", """{"model":"tokenlab/vendor/Video","prompt":"animate"}""", TokenLab);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(host.Requests);
    }

    private static (string Name, string Value) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddTheOldAPI().AddSynthetic().AddTokenLab(),
            additionalHttpClients: ["theoldapi", "synthetic", "tokenlab", "tokenlab-assets"]);
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
}
