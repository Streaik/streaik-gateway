using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class ConcentrateClauddyAzerionTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string WebChat = "/api/chat";
    private const string Tasks = "/v1/contents/generations/tasks";
    private static readonly (string, string) Clauddy = Key("clauddy");
    private static readonly (string, string) Azerion = Key("azerion");

    [Fact]
    public async Task Models_use_native_discovery_and_explicitly_configured_public_catalogs()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Host switch
        {
            "api.concentrate.ai" => FixtureHost.Json("""[{"slug":"vendor/Model","name":"Public model","description":"A model"},{"name":"missing slug"}]"""),
            "clauddy.com" => FixtureHost.Json("""{"data":[{"id":"gemini-3-pro-image-preview","owned_by":"google"}]}"""),
            "api.azerion.ai" => FixtureHost.Json("""{"data":[{"id":"gpt-oss-120b"},{"id":"bytedance-seedance-2-0"},{"id":"seedream-4"},{"id":"tts-1"},{"id":"google-veo-3-1"}]}"""),
            _ => throw new InvalidOperationException(request.Host)
        }, concentrateClauddyAzerion: true,
            configureHost: builder => builder.Configuration["Providers:concentrate:AllowKeylessModelListing"] = "true");
        using var anonymous = await host.GetAsync("/v1/models");
        var one = Assert.Single((await Json(anonymous))["data"]!.AsArray());
        Assert.Equal("concentrate/vendor/Model", (string?)one!["id"]);
        Assert.Equal("Public model", (string?)one["name"]);
        Assert.Equal("A model", (string?)one["description"]);
        Assert.False(Assert.Single(host.Requests).Headers.ContainsKey("Authorization"));

        using var authenticated = await host.GetAsync("/v1/models", Clauddy, Azerion);
        var models = (await Json(authenticated))["data"]!.AsArray().ToDictionary(x => (string)x!["id"]!);
        Assert.Equal("image", (string?)models["clauddy/gemini-3-pro-image-preview"]!["type"]);
        Assert.Equal("google", (string?)models["clauddy/gemini-3-pro-image-preview"]!["owned_by"]);
        Assert.Equal("video", (string?)models["azerion/bytedance-seedance-2-0"]!["type"]);
        Assert.Equal("image", (string?)models["azerion/seedream-4"]!["type"]);
        Assert.Equal("speech", (string?)models["azerion/tts-1"]!["type"]);
        Assert.NotNull(models["azerion/gpt-oss-120b"]!["pricing"]);
        Assert.DoesNotContain("azerion/google-veo-3-1", models.Keys);
        Assert.Equal("Bearer clauddy-fixture", host.Requests.Single(r => r.Host == "clauddy.com").Headers["Authorization"]);
        Assert.Equal("Bearer azerion-fixture", host.Requests.Single(r => r.Host == "api.azerion.ai").Headers["Authorization"]);
    }

    public static IEnumerable<object[]> TextCases()
        => from provider in new[] { "concentrate", "clauddy", "azerion" }
           from route in new[] { Chat, Responses, Messages, WebChat }
           from stream in route == WebChat ? new[] { true } : new[] { false, true }
           select new object[] { provider, route, stream };

    [Theory]
    [MemberData(nameof(TextCases))]
    public async Task Text_uses_the_expected_native_protocol_and_keeps_extensions(string provider, string route, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(FixtureHost.Reply, concentrateClauddyAzerion: true);
        var request = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        var options = JsonNode.Parse("""{"model":"unauthorized-model","stream":"wrong","extension_probe":{"values":[null,0,false],"extra":null},"api_key":"untrusted"}""");
        if (route == WebChat) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider), ("anthropic-version", "2023-06-01"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(provider switch { "clauddy" => "clauddy.com", "concentrate" => "api.concentrate.ai", _ => "api.azerion.ai" }, sent.Host);
        Assert.Equal(provider == "azerion" ? Chat : route == WebChat ? Responses : route, sent.Path);
        Assert.Equal($"Bearer {provider}-fixture", sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("[null,0,false]", sent.Body["extension_probe"]!["values"]!.ToJsonString());
        Assert.True(sent.Body["extension_probe"]!.AsObject().ContainsKey("extra"));
        Assert.False(sent.Body.AsObject().ContainsKey("api_key"));
        if (sent.Path == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        if (sent.Path is Chat or Responses) Assert.Contains("future_response", wire);
    }

    [Fact]
    public async Task Concentrate_inference_does_not_accept_another_providers_key()
    {
        await using var host = await FixtureHost.StartAsync(concentrateClauddyAzerion: true);
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "concentrate/model", false).ToJsonString(), Clauddy);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Clauddy_generates_json_and_emits_a_completion_per_image()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"created":12,"data":[{"b64_json":"AQID","quality_score":0},{"b64_json":"BAUG"}],"detail":{"extensions":[null,{"flag":false}]}}
            """), concentrateClauddyAzerion: true);
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"clauddy/gpt-image-2","prompt":"draw","stream":true,"n":2,"clauddy":{"model":"other","prompt":"other","stream":true,"experiment":{"flag":false,"value":null}}}
            """, Clauddy);
        var wire = await GatewayTests.Success(response);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(2, wire.Split("event: image_generation.completed").Length - 1);
        Assert.Contains("AQID", wire);
        Assert.Contains("BAUG", wire);
        Assert.Contains("quality_score", wire);
        Assert.Contains("extensions", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.clauddy.com", sent.Host);
        Assert.Equal("/v1/images/generations", sent.Path);
        Assert.Equal("Bearer clauddy-fixture", sent.Headers["Authorization"]);
        Assert.Equal("gpt-image-2", (string?)sent.Body!["model"]);
        Assert.Equal("draw", (string?)sent.Body["prompt"]);
        Assert.False(sent.Body.AsObject().ContainsKey("stream"));
        Assert.True(sent.Body["experiment"]!.AsObject().ContainsKey("value"));
    }

    [Fact]
    public async Task Clauddy_edits_forward_files_mask_and_native_multipart_fields()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"data":[{"b64_json":"AQID"}],"native":{"ok":false}}"""), concentrateClauddyAzerion: true);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("clauddy/gpt-image-2"), "model");
        form.Add(new StringContent("Edit it"), "prompt");
        form.Add(new StringContent("high"), "input_fidelity");
        form.Add(new StringContent("""{"extra":{"p":[false,null]}}"""), "clauddy");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image", "source.png");
        form.Add(new ByteArrayContent([3, 2, 1]) { Headers = { ContentType = new("image/png") } }, "mask", "mask.png");
        using var response = await host.PostFormAsync("/v1/images/edits", form, Clauddy);
        Assert.False((bool)(await Json(response))["providerMetadata"]!["clauddy"]!["native"]!["ok"]!);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.clauddy.com", sent.Host);
        Assert.Equal("/v1/images/edits", sent.Path);
        Assert.Contains("image[]", sent.RawBody);
        Assert.Contains("mask.png", sent.RawBody);
        Assert.Contains("input_fidelity", sent.RawBody);
        Assert.Contains("{\"p\":[false,null]}", sent.RawBody);
    }

    [Fact]
    public async Task Clauddy_gemini_edits_are_chat_requests_with_inline_image_output()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"choices":[{"message":{"content":"![result](data:image/webp;base64,AQID)"}}],"native":{"flags":[0,null]},"usage":{"prompt_tokens":4,"completion_tokens":2,"total_tokens":6}}
            """), concentrateClauddyAzerion: true);
        using var response = await host.PostAsync("/api/images", """
            {"model":"clauddy/gemini-3-pro-image-preview","prompt":"Edit","files":[{"type":"url","url":"https://example.org/source.png"}],"providerOptions":{"clauddy":{"modalities":["image"],"messages":[]}}}
            """, Clauddy);
        var output = await Json(response);
        Assert.Contains("AQID", (string?)output["images"]![0]);
        Assert.Equal(4, (int?)output["usage"]!["inputTokens"]);
        var native = output["providerMetadata"]!["clauddy"]!;
        Assert.DoesNotContain("AQID", native.ToJsonString());
        Assert.Equal("[0,null]", native["native"]!["flags"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.clauddy.com", sent.Host);
        Assert.Equal(Chat, sent.Path);
        Assert.Equal("https://example.org/source.png", (string?)sent.Body!["messages"]![0]!["content"]![1]!["image_url"]!["url"]);
        Assert.Equal("image", (string?)sent.Body["modalities"]![0]);
    }

    [Fact]
    public async Task Azerion_image_edit_uses_json_generation_with_multiple_references()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"data":[{"b64_json":"AQID","diagnostic":[null,1]}],"native":{"mode":"edit"}}"""), concentrateClauddyAzerion: true);
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"azerion/seedream-4","prompt":"Edit","images":[{"image_url":"data:image/png;base64,AQID"},{"image_url":"https://example.org/file.png"}],"azerion":{"seed":18,"image":"ignored","response_format":"url","style":{"name":"example"}}}
            """, Azerion);
        Assert.Equal("edit", (string?)(await Json(response))["providerMetadata"]!["azerion"]!["native"]!["mode"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/images/generations", sent.Path);
        Assert.Equal("b64_json", (string?)sent.Body!["response_format"]);
        Assert.Equal(18, (int?)sent.Body["seed"]);
        Assert.Equal("example", (string?)sent.Body["style"]!["name"]);
        Assert.Equal("https://example.org/file.png", (string?)sent.Body["image"]![1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Azerion_binary_speech_supports_audio_and_openai_sse(bool stream)
    {
        await using var host = await FixtureHost.StartAsync(_ => Binary("audio/wav"), concentrateClauddyAzerion: true);
        using var response = await host.PostAsync("/v1/audio/speech", $$$"""
            {"model":"azerion/tts-1","input":"hello","voice":"example","response_format":"wav","stream_format":"{{{(stream ? "sse" : "audio")}}}","azerion":{"experiment":{"enabled":false},"input":"wrong","stream":true}}
            """, Azerion);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        if (stream)
        {
            var output = await response.Content.ReadAsStringAsync();
            Assert.Contains("speech.audio.delta", output);
            Assert.Contains("AQID", output);
            Assert.Contains("speech.audio.done", output);
        }
        else Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/audio/speech", sent.Path);
        Assert.Equal("hello", (string?)sent.Body!["input"]);
        Assert.Equal("example", (string?)sent.Body["voice"]);
        Assert.False((bool)sent.Body["experiment"]!["enabled"]!);
        Assert.False(sent.Body.AsObject().ContainsKey("stream"));
    }

    [Fact]
    public async Task Azerion_video_polls_and_delivers_without_exposing_signed_urls_or_credentials()
    {
        var polls = 0;
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            Tasks => FixtureHost.Json("""{"task_id":"task_123","status":"queued","native":{"retained":[null,0]}}"""),
            Tasks + "/task_123" when ++polls == 1 => FixtureHost.Json("""{"status":"running","native":{"progress":0}}"""),
            Tasks + "/task_123" when polls == 2 => FixtureHost.Json("""{"status":"success","data":[{"url":"https://cdn.example.org/out.mp4?signature=secret","mime_type":"video/mp4","native":{"value":false}}]}"""),
            Tasks + "/task_123" => FixtureHost.Json("""{"status":"failed","error":{"message":"render failed for azerion-fixture","code":"render"}}"""),
            "/out.mp4?signature=secret" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        }, configure: services => services.AddStreaikReferences(), concentrateClauddyAzerion: true);
        using var started = await host.PostAsync("/api/videos", """
            {"model":"azerion/bytedance-seedance-2-0","prompt":"animate","duration":5,"providerOptions":{"azerion":{"model":"wrong","content":[],"duration":99,"native":{"enabled":false}}}}
            """, Azerion);
        var result = await Json(started);
        Assert.Equal("[null,0]", result["providerMetadata"]!["azerion"]!["native"]!["retained"]!.ToJsonString());
        var operation = $"/api/videos/{(string?)result["operation"]}";
        using var pending = await host.GetAsync(operation, Azerion);
        Assert.Equal("pending", (string?)(await Json(pending))["status"]);
        using var complete = await host.GetAsync(operation, Azerion);
        var done = await Json(complete);
        Assert.Equal("completed", (string?)done["status"]);
        Assert.Equal("AQID", (string?)done["videos"]![0]!["data"]);
        Assert.False((bool)done["providerMetadata"]!["azerion"]!["data"]![0]!["native"]!["value"]!);
        Assert.DoesNotContain("signature=secret", done.ToJsonString());
        using var failed = await host.GetAsync(operation, Azerion);
        var error = await Json(failed);
        Assert.Contains("render failed", (string?)error["error"]);
        Assert.DoesNotContain("azerion-fixture", error.ToJsonString());
        var create = host.Requests.First();
        Assert.Equal("animate", (string?)create.Body!["content"]![0]!["text"]);
        Assert.Equal(5, (int?)create.Body["duration"]);
        Assert.False((bool)create.Body["native"]!["enabled"]!);
        var delivery = Assert.Single(host.Requests, request => request.Host == "cdn.example.org");
        Assert.False(delivery.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Azerion_video_is_rejected_on_messages_without_an_upstream_call()
    {
        await using var host = await FixtureHost.StartAsync(concentrateClauddyAzerion: true);
        using var response = await host.PostAsync(Messages, GatewayTests.Request(Messages, "azerion/seedance-2", false).ToJsonString(), Azerion);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"{provider}-fixture");
    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Binary(string mediaType) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mediaType) } }
    };
}
