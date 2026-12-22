using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.Radient;
using Streaik.Providers.ScalixWorld;
using Streaik.Providers.SimpleLLM;

namespace Streaik.Gateway.Tests;

public sealed class ScalixWorldRadientSimpleLLMTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string RadientHost = "api.radienthq.com";
    private const string Native = """{"nested":[null,false,9007199254740993,{"空":[]}]}""";

    [Fact]
    public async Task Discovers_native_models_and_does_not_send_other_providers_credentials()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.scalix.world" when request.Path == "/v1/ai/models" => FixtureHost.Json("""
                {"data":[{"id":"vendor/model","owned_by":"vendor","context_window":16000,"max_output_tokens":1234}]}
                """),
            "api.simplellm.eu" when request.Path == "/v1/models" => FixtureHost.Json("""{"data":[{"id":"lab/chat","owned_by":"lab"}]}"""),
            RadientHost when request.Path == "/v1/models" => RadientCatalog(),
            _ => FixtureHost.Reply(request)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("radient/image", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("scalixworld"), Key("radient"), Key("simplellm"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal(16000, (int?)models["scalixworld/vendor/model"]!["context_window"]);
        Assert.Equal(1234, (int?)models["scalixworld/vendor/model"]!["max_tokens"]);
        Assert.Equal("lab", (string?)models["simplellm/lab/chat"]!["owned_by"]);
        Assert.Equal("language", (string?)models["simplellm/lab/chat"]!["type"]);
        Assert.Equal("image", (string?)models["radient/image"]!["type"]);
        Assert.Equal("transcription", (string?)models["radient/vendor/listen"]!["type"]);
        Assert.Equal("speech", (string?)models["radient/vendor/speak"]!["type"]);
        Assert.Equal(0.0000001m, (decimal?)models["radient/vendor/model"]!["pricing"]!["input_cache_read"]);
        foreach (var (provider, hostname) in new[] { ("scalixworld", "api.scalix.world"), ("simplellm", "api.simplellm.eu"), ("radient", RadientHost) })
        {
            var sent = Assert.Single(host.Requests, request => request.Host == hostname);
            Assert.Equal("Bearer " + Key(provider).Item2, sent.Headers["Authorization"]);
            Assert.DoesNotContain(sent.Headers.Keys, header => header.EndsWith("-Key", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData("scalixworld", Chat, false)]
    [InlineData("scalixworld", Responses, true)]
    [InlineData("scalixworld", Messages, false)]
    [InlineData("scalixworld", Vercel, true)]
    [InlineData("simplellm", Chat, true)]
    [InlineData("simplellm", Responses, false)]
    [InlineData("simplellm", Messages, true)]
    [InlineData("simplellm", Vercel, true)]
    [InlineData("radient", Chat, false)]
    [InlineData("radient", Responses, true)]
    [InlineData("radient", Messages, true)]
    [InlineData("radient", Vercel, true)]
    public async Task Chat_bridges_preserve_scoped_options_and_result_metadata(string provider, string route, bool stream)
    {
        await using var host = await Start(request => request.Path == "/v1/models" ? RadientCatalog() : TextReply(request.Stream));
        var input = GatewayTests.Request(route, provider + "/vendor/model", stream);
        var options = new JsonObject { ["vendor_config"] = JsonNode.Parse(Native), ["model"] = "forged", ["stream"] = !stream, ["authorization"] = "forged" };
        if (route == Vercel) input["providerMetadata"] = new JsonObject { [provider] = options };
        else input[provider] = options;
        using var response = await host.PostAsync(route, input.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.Contains("vendor_trace", wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(provider == "scalixworld" ? "/v1/ai/chat/completions" : Chat, sent.Path);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("Bearer " + Key(provider).Item2, sent.Headers["Authorization"]);
        Assert.Equal("vendor/model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"] ?? false);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), sent.Body["vendor_config"]));
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
    }

    [Fact]
    public async Task Radient_polls_image_job_and_inlines_all_batch_outputs_without_sending_key_to_cdn()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (RadientHost, "/v1/images/generate") => FixtureHost.Json("""{"status":"queued","request_id":"r/42"}"""),
            (RadientHost, "/v1/images/status?request_id=r%2F42") => FixtureHost.Json("""
                {"status":"COMPLETED","trace":{"stages":[null,false,9007199254740993]},"apiKey":"fixture-radient",
                 "images":[{"url":"https://assets.example/r.png?signature=private"},{"url":"data:image/png;base64,BAUG"}]}
                """),
            ("assets.example", "/r.png?signature=private") => Asset("image/png"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/images/generations", $$"""
            {"model":"radient/image","prompt":"draw","n":2,"stream":true,"size":"1024x1024",
             "radient":{"native":{{Native}},"prompt":"forged","num_images":1,"sync_mode":false} }
            """, Key("radient"));
        var wire = await GatewayTests.Success(response);
        var images = GatewayTests.StreamParts(wire).Where(frame => (string?)frame["type"] == "image_generation.completed").ToArray();
        Assert.Equal(new[] { "AQID", "BAUG" }, images.Select(frame => (string?)frame["b64_json"]));
        Assert.Equal(9007199254740993L, (long?)images[0]["providerMetadata"]!["radient"]!["trace"]!["stages"]![2]);
        Assert.DoesNotContain("signature=private", wire);
        Assert.DoesNotContain("fixture-radient", wire);
        var post = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("square_hd", (string?)post.Body!["image_size"]);
        Assert.Equal("draw", (string?)post.Body["prompt"]);
        Assert.Equal(2, (int?)post.Body["num_images"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), post.Body["native"]));
        Assert.DoesNotContain("Authorization", Assert.Single(host.Requests, r => r.Host == "assets.example").Headers.Keys);
    }

    [Fact]
    public async Task Radient_translates_image_edits_and_rejects_masks_before_upstream()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"status":"completed","images":[{"url":"data:image/png;base64,AQID"}],"trace":{"step":1}}
            """));
        using var response = await host.PostAsync("/api/images", """
            {"model":"radient/image","prompt":"edit","aspectRatio":"3:4","seed":42,
             "files":[{"type":"file","data":"AQID","mediaType":"image/png"}],"providerOptions":{"radient":{"future":{"value":false}}}}
            """, Key("radient"));
        var body = await Body(response);
        Assert.Contains("AQID", body["images"]![0]!.ToJsonString());
        Assert.Equal(1, (int?)body["providerMetadata"]!["radient"]!["trace"]!["step"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("data:image/png;base64,AQID", "portrait_4_3", 42),
            ((string?)sent.Body!["source_url"], (string?)sent.Body["image_size"], (int?)sent.Body["seed"]));
        Assert.False((bool?)sent.Body["future"]!["value"]);
        using var invalid = await host.PostAsync("/v1/images/edits", """
            {"model":"radient/image","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}],
             "mask":{"image_url":"data:image/png;base64,AQID"}}
            """, Key("radient"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Radient_speech_preserves_options_and_frames_buffered_audio()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/speech", request.Path);
            var audio = Asset("audio/wav");
            audio.Headers.TryAddWithoutValidation("x-request-id", "speak-1");
            return audio;
        });
        using var response = await host.PostAsync("/api/speech", $$"""
            {"model":"radient/vendor/speak","text":"hi","voice":"native-voice","outputFormat":"wav","providerOptions":{"radient":{"vendor_config":{{Native}} } } }
            """, Key("radient"));
        Assert.Contains("speak-1", await GatewayTests.Success(response));
        using var streamed = await host.PostAsync("/v1/audio/speech", """
            {"model":"radient/vendor/speak","input":"hi","voice":"native-voice","response_format":"wav","stream_format":"sse"}
            """, Key("radient"));
        var output = await GatewayTests.Success(streamed);
        Assert.Contains("AQID", output);
        Assert.Contains("speech.audio.done", output);
        Assert.All(host.Requests, request =>
        {
            Assert.False(request.Stream);
            Assert.Equal("vendor/speak", (string?)request.Body!["model"]);
            Assert.Equal("native-voice", (string?)request.Body["voice"]);
            Assert.Null(request.Body["stream_format"]);
        });
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), host.Requests.First().Body!["vendor_config"]));
    }

    [Fact]
    public async Task Radient_transcription_keeps_native_diagnostics_on_multipart_and_catalog_routed_chat()
    {
        await using var host = await Start(request => request.Path == "/v1/models" ? RadientCatalog() : FixtureHost.Json("""
            {"text":"hello transcript","language":"en","duration":1.25,"diagnostics":{"trace":[false,null,9007199254740993]},"authorization":"secret"}
            """));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("radient/vendor/listen"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent($$"""{"radient":{"provider":"lab","vendor_config":{{Native}},"file":"forged"} }"""), "providerOptions");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var multipart = await host.PostFormAsync("/v1/audio/transcriptions", form, Key("radient"));
        var native = await GatewayTests.Success(multipart);
        Assert.Contains("transcript.text.done", native);
        Assert.Contains("9007199254740993", native);
        Assert.DoesNotContain("secret", native);
        using var chat = await host.PostAsync(Vercel, """
            {"model":"radient/vendor/listen","providerMetadata":{"radient":{"provider":"second-lab"}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"file","url":"data:audio/wav;base64,AQID","mediaType":"audio/wav"}]}]}
            """, Key("radient"));
        var ui = await GatewayTests.Success(chat);
        Assert.Contains("hello transcript", ui);
        Assert.Contains("diagnostics", ui);
        var uploads = host.Requests.Where(request => request.Method == "POST").ToArray();
        Assert.Equal(2, uploads.Length);
        Assert.All(uploads, request => Assert.Equal("/v1/transcriptions", request.Path));
        Assert.Contains("9007199254740993", uploads[0].RawBody);
        Assert.DoesNotContain("forged", uploads[0].RawBody);
        Assert.Contains("second-lab", uploads[1].RawBody);
    }

    [Fact]
    public async Task Radient_failed_image_job_does_not_download_or_echo_upstream_secret()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"status":"FAILED","error":"private message"}"""));
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"radient/image","prompt":"draw"}""", Key("radient"));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("private message", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    private static HttpResponseMessage TextReply(bool stream)
    {
        const string trace = """{"nested":[null,false,9007199254740993]}""";
        return stream ? FixtureHost.Sse($$"""
            {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/model","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}],"vendor_trace":{{trace}}}
            """, "[DONE]") : FixtureHost.Json($$"""
            {"id":"chat_1","object":"chat.completion","created":1,"model":"vendor/model","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"vendor_trace":{{trace}}}
            """);
    }

    private static HttpResponseMessage RadientCatalog() => FixtureHost.Json("""
        {"data":[{"id":"vendor/model","context_length":8192,"pricing":{"prompt":"0.000002","completion":"0.000004","input_cache_read":"0.0000001"}},
         {"id":"vendor/listen","type":"stt"},{"id":"vendor/speak","type":"tts"}]}
        """);

    private static HttpResponseMessage Asset(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
    private static (string, string) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddScalixWorld().AddRadient().AddSimpleLLM(),
            additionalHttpClients: ["scalixworld", "radient", "radient-assets", "simplellm"]);
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
