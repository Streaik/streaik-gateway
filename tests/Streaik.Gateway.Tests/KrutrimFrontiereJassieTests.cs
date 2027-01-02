using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.FrontiereAI;
using Streaik.Providers.JassieAI;
using Streaik.Providers.Krutrim;

namespace Streaik.Gateway.Tests;

public sealed class KrutrimFrontiereJassieTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Catalog = "/api/v1/models", FrontiereHost = "getfrontiereai.eu";
    private const string FrontiereModels = """
        {"data":[{"id":"vendor/chat","type":"chat"},{"id":"vendor/vector","type":"embeddings"},
                 {"id":"vendor/canvas","type":"image","name":"Canvas","owned_by":"vendor"},{"id":"vendor/canvas","type":"image"}]}
        """;
    private static readonly (string, string) Krutrim = ("X-Krutrim-Key", "krutrim-fixture");
    private static readonly (string, string) Frontiere = ("X-FrontiereAI-Key", "frontiere-fixture");
    private static readonly (string, string) Jassie = ("X-JassieAI-Key", "jassie-fixture");

    [Fact]
    public async Task Discovers_only_implemented_models_without_sending_credentials_to_the_public_catalog()
    {
        await using var host = await Start(request => request.Path == Catalog ? FixtureHost.Json(FrontiereModels) : throw new InvalidOperationException(request.Path));
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("frontiereai/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Krutrim, Frontiere, Jassie);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("language", (string?)models["krutrim/Krutrim-spectre-v2"]!["type"]);
        Assert.Equal("language", (string?)models["jassieai/jassie-bolt"]!["type"]);
        Assert.True(models.ContainsKey("jassieai/jassie-code"));
        Assert.Equal("image", (string?)models["jassieai/jassie-pixel"]!["type"]);
        Assert.Equal("video", (string?)models["jassieai/jassie-cinema"]!["type"]);
        Assert.Equal("speech", (string?)models["jassieai/jassie-beat"]!["type"]);
        Assert.Equal("embedding", (string?)models["frontiereai/vendor/vector"]!["type"]);
        Assert.Equal("image", (string?)models["frontiereai/vendor/canvas"]!["type"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(FrontiereHost, sent.Host);
        Assert.DoesNotContain("Authorization", sent.Headers.Keys);
    }

    [Theory]
    [InlineData("krutrim", Chat, false)]
    [InlineData("krutrim", Messages, true)]
    [InlineData("krutrim", Responses, false)]
    [InlineData("krutrim", Vercel, true)]
    [InlineData("frontiereai", Chat, true)]
    [InlineData("frontiereai", Messages, false)]
    [InlineData("frontiereai", Responses, true)]
    [InlineData("frontiereai", Vercel, true)]
    public async Task Compatible_chat_reuses_adapters_and_round_trips_native_json(string provider, string route, bool stream)
    {
        await using var host = await Start(request => request.Path == Catalog ? FixtureHost.Json(FrontiereModels) : FixtureHost.Reply(request with { Path = Chat }));
        var krutrim = provider == "krutrim";
        var nativeModel = krutrim ? "Mistral-7B-Instruct" : "vendor/chat";
        var credential = krutrim ? Krutrim : Frontiere;
        var turn = GatewayTests.Request(route, $"{provider}/{nativeModel}", stream).AsObject();
        var native = JsonNode.Parse("""{"trace":{"mixed":[true,null,{"v":2}]},"model":"wrong","stream":false,"api_key":"wrong"}""");
        if (route == Vercel) turn["providerMetadata"] = new JsonObject { [provider] = native };
        else turn[provider] = native;
        using var response = await host.PostAsync(route, turn.ToJsonString(), credential, ("X-Unrelated-Key", "do-not-forward"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(krutrim ? Chat : "/api" + Chat, sent.Path);
        Assert.Equal("Bearer " + credential.Item2, sent.Headers["Authorization"]);
        Assert.DoesNotContain("X-Unrelated-Key", sent.Headers.Keys);
        if (krutrim) Assert.Equal("false", sent.Headers["X-Krutrim-Cloud-Async"]);
        Assert.Equal(nativeModel, (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.True(JsonNode.DeepEquals(native!["trace"], sent.Body["trace"]));
        Assert.Null(sent.Body["api_key"]);
    }

    [Fact]
    public async Task Frontiere_embeddings_preserve_the_native_model_and_scoped_options()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"object":"list","model":"vendor/vector","data":[{"object":"embedding","index":0,"embedding":[0.5,1]}],
             "usage":{"prompt_tokens":1,"total_tokens":1},"audit":{"future":[null,true]}}
            """));
        using var response = await host.PostAsync("/v1/embeddings", """
            {"model":"frontiereai/vendor/vector","input":"hello","frontiereai":{"task":{"flags":[false,null]}}}
            """, Frontiere);
        var native = await Body(response);
        Assert.Equal("frontiereai/vendor/vector", (string?)native["model"]);
        Assert.Equal("[0.5,1]", native["data"]![0]!["embedding"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/embeddings", sent.Path);
        Assert.Equal("vendor/vector", (string?)sent.Body!["model"]);
        Assert.Equal("[false,null]", sent.Body["task"]!["flags"]!.ToJsonString());

        using var vercel = await host.PostAsync("/api/embeddings", """
            {"model":"frontiereai/vendor/vector","values":["hello"],"providerOptions":{"frontiereai":{"task":{"flags":[false,null]}}}}
            """, Frontiere);
        var wrapped = await Body(vercel);
        Assert.Equal("[null,true]", wrapped["response"]!["body"]!["audit"]!["future"]!.ToJsonString());
        Assert.Equal("[false,null]", host.Requests.Last().Body!["task"]!["flags"]!.ToJsonString());
    }

    [Fact]
    public async Task Frontiere_inlines_assets_without_auth_and_retains_image_metadata()
    {
        await using var host = await Start(request => request.Host == FrontiereHost
            ? FixtureHost.Json("""
                {"created":1,"data":[{"url":"https://media.example.test/one.png?signature=private","diagnostics":{"flags":[null,true]}}],"trace":{"id":"image-fixture"}}
                """) : new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } } });
        using var response = await host.PostAsync("/api/images", """
            {"model":"frontiereai/vendor/canvas","prompt":"draw this","seed":12,"aspectRatio":"1:1",
             "providerOptions":{"frontiereai":{"future":{"nested":[1,null]},"model":"wrong"}}}
            """, Frontiere);
        var body = await Body(response);
        Assert.Contains("AQID", body["images"]!.ToJsonString());
        var metadata = body["providerMetadata"]!["frontiereai"]!.ToJsonString();
        Assert.Contains("diagnostics", metadata);
        Assert.DoesNotContain("signature=private", body.ToJsonString());
        Assert.Equal(new[] { "seed", "aspectRatio" }, body["warnings"]!.AsArray().Select(warning => (string?)warning!["feature"]));
        var sent = host.Requests.ToArray();
        Assert.Equal(2, sent.Length);
        Assert.Equal("/api/v1/images/generations", sent[0].Path);
        Assert.Equal("vendor/canvas", (string?)sent[0].Body!["model"]);
        Assert.Equal("[1,null]", sent[0].Body!["future"]!["nested"]!.ToJsonString());
        Assert.Equal("Bearer frontiere-fixture", sent[0].Headers["Authorization"]);
        Assert.Equal("media.example.test", sent[1].Host);
        Assert.DoesNotContain("Authorization", sent[1].Headers.Keys);
    }

    [Fact]
    public async Task Frontiere_routes_catalog_image_models_and_frames_completed_events_for_JSON_and_multipart_edits()
    {
        await using var host = await Start(request => request.Path == Catalog ? FixtureHost.Json(FrontiereModels) : FixtureHost.Json("""
            {"created":1,"data":[{"b64_json":"AQID"}],"trace":{"id":"edit-fixture"}}
            """));
        using var viaChat = await host.PostAsync(Vercel, """
            {"model":"frontiereai/vendor/canvas","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"draw"}]}]}
            """, Frontiere);
        Assert.Contains("AQID", await GatewayTests.Success(viaChat));

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"frontiereai/vendor/canvas","prompt":"adjust", "images":[{"image_url":"https://example.test/input.png"}],
             "mask":{"image_url":"https://example.test/mask.png"},"stream":true,"frontiereai":{"trace":{"x":[1,null]}}}
            """, Frontiere);
        var wire = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", wire);
        Assert.Contains("edit-fixture", wire);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("frontiereai/vendor/canvas"), "model");
        form.Add(new StringContent("adjust"), "prompt");
        form.Add(new ByteArrayContent([1,2,3]) { Headers = { ContentType = new("image/png") } }, "image[]", "image.png");
        form.Add(new ByteArrayContent([4,5,6]) { Headers = { ContentType = new("image/png") } }, "mask", "mask.png");
        using var upload = await host.PostFormAsync("/v1/images/edits", form, Frontiere);
        Assert.Contains("AQID", await GatewayTests.Success(upload));

        var edits = host.Requests.Where(request => request.Path == "/api/v1/images/edits").ToArray();
        Assert.Equal(2, edits.Length);
        Assert.Equal("https://example.test/input.png", (string?)edits[0].Body!["images"]![0]!["image_url"]);
        Assert.Equal("https://example.test/mask.png", (string?)edits[0].Body!["mask"]!["image_url"]);
        Assert.Null(edits[0].Body!["stream"]);
        Assert.Contains("image[]", edits[1].RawBody);
        Assert.Contains("mask.png", edits[1].RawBody);
        Assert.Contains("vendor/canvas", edits[1].RawBody);
    }

    [Theory]
    [InlineData(Chat, false, "jassie-code", "generate-code", "jassie-code")]
    [InlineData(Responses, false, "jassie-bolt", "generate-text", "jassie-bolt")]
    [InlineData(Responses, true, "jassie-bolt", "generate-text", "jassie-bolt")]
    [InlineData(Messages, true, "jassie-bolt", "generate-text", "jassie-bolt")]
    [InlineData(Vercel, true, "jassie-bolt", "generate-text", "jassie-bolt")]
    public async Task Jassie_uses_its_native_text_and_code_paths_with_reasoning_citations_and_metadata(string route, bool stream, string model, string path, string nativeModel)
    {
        const string message = """{"type":"text","content":"native answer","request_id":"jassie-1","chunks":4,"sources":[{"url":"https://example.test/source","title":"Source","snippet":"original"}],"extra":{"a":[null,true]}}""";
        await using var host = await Start(_ => stream ? Ndjson("""{"type":"think","content":"a thought","request_id":"jassie-1"}""", message, "[DONE]")
            : FixtureHost.Json(message));
        var turn = GatewayTests.Request(route, $"jassieai/{model}", stream).AsObject();
        var native = JsonNode.Parse("""{"new_option":{"mixed":[false,null]},"model":"wrong","stream":false,"authorization":"wrong"}""");
        if (route == Vercel) turn["providerMetadata"] = new JsonObject { ["jassieai"] = native };
        else turn["jassieai"] = native;
        using var response = await host.PostAsync(route, turn.ToJsonString(), Jassie, Frontiere);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("native answer", wire);
        Assert.Contains("original", wire);
        Assert.Contains("extra", wire);
        if (stream) Assert.Contains("a thought", wire);
        if (route == Vercel) Assert.Contains("source-url", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/" + path, sent.Path);
        Assert.Equal("Bearer jassie-fixture", sent.Headers["Authorization"]);
        Assert.Equal(nativeModel, (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        Assert.True(JsonNode.DeepEquals(native!["new_option"], sent.Body["new_option"]));
        Assert.Null(sent.Body["authorization"]);
    }

    [Fact]
    public async Task Jassie_replays_Vercel_reasoning_and_maps_media_inputs_without_changing_contracts()
    {
        await using var host = await Start(request => request.Body!["stream"]!.GetValue<bool>()
            ? Ndjson("""{"type":"text","content":"done"}""") : FixtureHost.Json("""{"type":"text","content":"done"}"""));
        using var replay = await host.PostAsync(Vercel, """
            {"model":"jassieai/jassie-bolt","messages":[
              {"id":"u","role":"user","parts":[{"type":"text","text":"first"}]},
              {"id":"a","role":"assistant","parts":[{"type":"reasoning","text":"prior thought"},{"type":"text","text":"prior answer"}]},
              {"id":"u2","role":"user","parts":[{"type":"text","text":"next"}]}]}
            """, Jassie);
        Assert.Contains("done", await GatewayTests.Success(replay));
        var previous = host.Requests.Single().Body!["messages"]![1]!["content"]!.GetValue<string>();
        Assert.Contains("prior thought", previous);
        Assert.Contains("prior answer", previous);

        using var media = await host.PostAsync(Chat, """
            {"model":"jassieai/jassie-bolt","max_completion_tokens":64,"messages":[{"role":"user","content":[
              {"type":"text","text":"describe"},{"type":"image_url","image_url":{"url":"https://example.test/p.png"}},
              {"type":"video_url","video_url":{"url":"https://example.test/v.mp4"}}]}]}
            """, Jassie);
        Assert.Contains("done", await GatewayTests.Success(media));
        var sent = host.Requests.Last().Body!;
        Assert.Equal(64, (int?)sent["maxTokens"]);
        Assert.Equal("https://example.test/p.png", (string?)sent["image"]);
        Assert.Equal("https://example.test/v.mp4", (string?)sent["video"]);
    }

    [Fact]
    public async Task Jassie_Code_uses_native_completions_for_function_tools()
    {
        await using var host = await Start(request => FixtureHost.Reply(request));
        using var response = await host.PostAsync(Chat, """
            {"model":"jassieai/jassie-code","messages":[{"role":"user","content":"hello"}],
             "tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}
            """, Jassie);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/chat/completions", sent.Path);
        Assert.Equal("lookup", (string?)sent.Body!["tools"]![0]!["function"]!["name"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("url")]
    public async Task Jassie_generation_returns_inline_images_without_asset_urls(string? format)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/generate-image" => FixtureHost.Json("""{"taskId":"job","imageUrl":"https://media.example.test/p.webp?token=private","width":1024,"height":768}"""),
            "/p.webp?token=private" => Asset("image/webp"),
            _ => throw new InvalidOperationException(request.Path)
        });
        var payload = new JsonObject { ["model"] = "jassieai/jassie-pixel", ["prompt"] = "landscape" };
        if (format is not null) payload["response_format"] = format;
        using var response = await host.PostAsync("/v1/images/generations", payload.ToJsonString(), Jassie);
        var wire = await GatewayTests.Success(response);
        var body = JsonNode.Parse(wire)!;
        var image = Assert.Single(body["data"]!.AsArray())!.AsObject();
        Assert.Equal("AQID", (string?)image["b64_json"]);
        Assert.False(image.ContainsKey("url"));
        Assert.Equal("webp", (string?)body["output_format"]);
        Assert.Equal("1024x768", (string?)body["size"]);
        Assert.DoesNotContain("media.example.test", wire);
        Assert.DoesNotContain("token=private", wire);
        var download = Assert.Single(host.Requests, request => request.Host == "media.example.test");
        Assert.DoesNotContain("Authorization", download.Headers.Keys);
    }

    [Fact]
    public async Task Jassie_does_not_fall_back_to_an_expired_image_url()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/generate-image" => FixtureHost.Json("""{"imageUrl":"https://media.example.test/expired.png?token=private"}"""),
            "/expired.png?token=private" => new HttpResponseMessage(HttpStatusCode.Gone),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"jassieai/jassie-pixel","prompt":"landscape","response_format":"url"}
            """, Jassie);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Contains(host.Requests, request => request.Path == "/expired.png?token=private");
        var wire = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("media.example.test", wire);
        Assert.DoesNotContain("token=private", wire);
    }

    [Theory]
    [InlineData("jassie-pixel", false, "/v1/generate-image")]
    [InlineData("jassie-pixel-x", true, "/v2/generate-image")]
    public async Task Jassie_uses_native_image_paths_and_downloads_the_result(string model, bool poll, string path)
    {
        const string ready = """{"taskId":"job","status":"succeeded","imageUrl":"https://media.example.test/p.png?token=private","width":1024,"height":768}""";
        await using var host = await Start(request => request.Path switch
        {
            var value when value == path => FixtureHost.Json(poll ? """{"taskId":"job","status":"pending"}""" : ready),
            "/v2/generate-image/job" => FixtureHost.Json(ready),
            "/p.png?token=private" => Asset("image/png"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"jassieai/{{model}}","prompt":"adjust","images":[{"image_url":"https://example.test/in.png"}],
             "jassieai":{"aspectRatio":"4:3","resolution":"2K"} }
            """, Jassie);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.DoesNotContain("media.example.test", wire);
        Assert.DoesNotContain("token=private", wire);
        var sent = host.Requests.ToArray();
        Assert.Equal(poll ? 3 : 2, sent.Length);
        Assert.Equal("https://example.test/in.png", (string?)sent[0].Body!["image"]);
        Assert.Equal("4:3", (string?)sent[0].Body!["aspectRatio"]);
        Assert.Equal("2K", (string?)sent[0].Body!["resolution"]);
        Assert.DoesNotContain("Authorization", sent[^1].Headers.Keys);
    }

    [Fact]
    public async Task Jassie_video_returns_pending_then_completed_and_supports_native_references()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/generate-video" => FixtureHost.Json("""{"taskId":"movie","status":"pending"}"""),
            "/v1/generate-video/movie" => FixtureHost.Json(++polls == 1 ? """{"status":"running"}"""
                : """{"status":"succeeded","videoUrl":"https://media.example.test/movie.mp4"}"""),
            "/movie.mp4" => Asset("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"jassieai/jassie-cinema","prompt":"animate","duration":8,"resolution":"1080p",
             "providerOptions":{"jassieai":{"references":[{"type":"audio","url":"https://example.test/ref.wav"}],"aspectRatio":"adaptive"}}}
            """, Jassie);
        var operation = (string)(await Body(start))["operation"]!;
        using var first = await host.GetAsync($"/api/videos/{operation}", Jassie);
        Assert.Equal("pending", (string?)(await Body(first))["status"]);
        using var second = await host.GetAsync($"/api/videos/{operation}", Jassie);
        var completed = await Body(second);
        Assert.Equal("completed", (string?)completed["status"]);
        Assert.Equal("AQID", (string?)completed["videos"]![0]!["data"]);
        var payload = host.Requests.First().Body!;
        Assert.Equal(8, (int?)payload["duration"]);
        Assert.Equal("1080P", (string?)payload["resolution"]);
        Assert.Equal("adaptive", (string?)payload["aspectRatio"]);
        Assert.Equal("audio", (string?)payload["references"]![0]!["type"]);
    }

    [Theory]
    [InlineData("completed", true)]
    [InlineData("cancelled", false)]
    public async Task Jassie_Beat_forwards_tags_duration_and_lyrics_on_the_speech_route(string status, bool success)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/generate-music" => FixtureHost.Json($$"""{"taskId":"song","status":"{{status}}","musicUrl":"https://media.example.test/song.mp3"}"""),
            "/song.mp3" => Asset("audio/mpeg"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"jassieai/jassie-beat","input":"original lyric","jassieai":{"tags":"lo-fi, piano","duration":75,"seed":3}}
            """, Jassie);
        Assert.Equal(success, response.IsSuccessStatusCode);
        if (success) Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        var payload = host.Requests.First().Body!;
        Assert.Equal("lo-fi, piano", (string?)payload["tags"]);
        Assert.Equal(75, (int?)payload["duration"]);
        Assert.Equal(3, (int?)payload["seed"]);
        Assert.Equal("original lyric", (string?)payload["lyrics"]);
        Assert.Null(payload["input"]);
    }

    private static HttpResponseMessage Asset(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddKrutrim().AddFrontiereAI().AddJassieAI(),
            additionalHttpClients: ["krutrim", "frontiereai", "frontiereai-media-delivery", "jassieai", "jassieai-assets"]);

    [Fact]
    public async Task Jassie_retains_the_legacy_structured_output_data_part()
    {
        await using var host = await Start(_ => Ndjson("""{"type":"text","content":"{\"answer\":42}"}"""));
        using var response = await host.PostAsync(Vercel, """
            {"model":"jassieai/jassie-bolt","response_format":{"type":"json_schema","json_schema":{"name":"answer","schema":{"type":"object"}}},
             "messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"respond with JSON"}]}]}
            """, Jassie);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"type\":\"data-answer\",\"data\":{\"answer\":42}", wire);
    }

    private static HttpResponseMessage Ndjson(params string[] lines) => new(HttpStatusCode.OK)
        { Content = new StringContent(string.Join('\n', lines), Encoding.UTF8, "application/x-ndjson") };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
