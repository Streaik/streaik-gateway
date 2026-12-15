using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.SandAI;
using Streaik.Providers.ZeroG;

namespace Streaik.Gateway.Tests;

public sealed class ZeroGSandAITests
{
    private const string VideoRoute = "/api/videos";
    private const string NativePath = "/v2/generations";
    private const string ArkPath = "/compatible/ark/api/v3/contents/generations/tasks";
    private const string Job = "9223372036854775807";
    private const string Asset = "9007199254740993";
    private static readonly (string, string) Sand = ("x-sandai-key", "sand-fixture");
    private static readonly (string, string) ZeroG = ("x-zerog-key", "zerog-fixture");
    private static readonly (string, string) Provider = ("X-0G-Provider-Identity", "aliyun");

    [Fact]
    public async Task ZeroG_discovers_models_without_upstream_auth_and_preserves_chat_options_and_trace()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"glm-5.2","type":"chatbot","context_length":1048576,"supported_parameters":["tools","reasoning_effort"]},{"id":"custom/img","type":"text-to-image"},{"id":"custom/asr","type":"speech-to-text"}]}"""),
            "/v1/chat/completions" when request.Stream => FixtureHost.Sse("""
                {"id":"chat_1","model":"glm-5.2","created":1,"choices":[{"index":0,"delta":{"reasoning_content":"thinking"}}]}
                """, """
                {"id":"chat_1","model":"glm-5.2","created":1,"choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}],"x_0g_trace":{"request_id":"trace-1","billing":{"total_cost":"10000000000"}}}
                """, "[DONE]"),
            "/v1/chat/completions" => FixtureHost.Json("""
                {"id":"chat_1","model":"glm-5.2","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"hello","reasoning_content":"thinking"},"finish_reason":"stop"}],"x_0g_trace":{"request_id":"trace-1"}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var models = await host.GetAsync("/v1/models", ZeroG, Sand);
        var list = (await Read(models))["data"]!.AsArray();
        Assert.Contains(list, item => (string?)item?["id"] == "zerog/custom/img" && (string?)item["type"] == "image");
        Assert.Contains(list, item => (string?)item?["id"] == "zerog/custom/asr" && (string?)item["type"] == "transcription");
        Assert.Contains(list, item => (string?)item?["id"] == "sandai/magi-2" && (string?)item["type"] == "video");
        Assert.DoesNotContain("Authorization", Assert.Single(host.Requests).Headers.Keys);

        using var chat = await host.PostAsync("/v1/chat/completions", """
            {"model":"zerog/glm-5.2","messages":[{"role":"user","content":"hello"}],"verify_tee":true,"tools":[{"type":"0g:web_search"}],
             "providerOptions":{"zerog":{"chat_template_kwargs":{"enable_thinking":false}}}}
            """, ZeroG, Provider, ("X-0G-Provider-Trust-Mode", "verified"));
        var result = await Read(chat);
        Assert.Equal("trace-1", (string?)result["x_0g_trace"]!["request_id"]);
        Assert.Equal("thinking", (string?)result["choices"]![0]!["message"]!["reasoning_content"]);
        var sent = host.Requests.Last();
        Assert.Equal("router-api.0g.ai", sent.Host);
        Assert.Equal("Bearer zerog-fixture", sent.Headers["Authorization"]);
        Assert.Equal("aliyun", sent.Headers[Provider.Item1]);
        Assert.Equal("verified", sent.Headers["X-0G-Provider-Trust-Mode"]);
        Assert.Equal("glm-5.2", (string?)sent.Body!["model"]);
        Assert.Equal("0g:web_search", (string?)sent.Body["tools"]![0]!["type"]);
        Assert.True((bool?)sent.Body["verify_tee"]);
        Assert.False((bool?)sent.Body["chat_template_kwargs"]!["enable_thinking"]);

        using var stream = await host.PostAsync("/api/chat", """
            {"model":"zerog/glm-5.2","messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"Hello"}]}]}
            """, ZeroG);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("thinking", wire);
        Assert.Contains("x_0g_trace", wire);
        Assert.Contains("10000000000", wire);
    }

    [Fact]
    public async Task ZeroG_async_images_use_provider_pinned_polling_and_return_nested_base64()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/async/images/generations" => Retry("""{"jobId":"image-job","status":"pending","provider_address":"0x123"}"""),
            "/v1/async/jobs/image-job?provider_address=0x123" => ++polls == 1 ? Retry("""{"status":"running"}""") : FixtureHost.Json("""
                {"status":"completed","data":{"created":1777023898,"data":[{"b64_json":"AQID","url":"https://cdn.example/image.png"}]},"x_0g_trace":{"request_id":"image-trace"}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/images/generations", """
            {"model":"zerog/custom/img","prompt":"paint","size":"1024x1024","n":1,"providerOptions":{"zerog":{"async":true,"verify_tee":true}}}
            """, ZeroG, Provider);
        var body = await Read(response);
        Assert.Equal("AQID", (string?)body["data"]![0]!["b64_json"]);
        Assert.Null(body["data"]![0]!["url"]);
        Assert.Equal("image-trace", (string?)body["x_0g_trace"]!["request_id"]);
        var sent = host.Requests.First();
        Assert.Equal("b64_json", (string?)sent.Body!["response_format"]);
        Assert.False(sent.Body.AsObject().ContainsKey("async"));
        Assert.All(host.Requests, request => Assert.Equal("aliyun", request.Headers[Provider.Item1]));
        Assert.Equal(2, polls);

        static HttpResponseMessage Retry(string json)
        {
            var result = FixtureHost.Json(json);
            result.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return result;
        }
    }

    [Fact]
    public async Task ZeroG_transcription_places_tee_in_query_not_multipart()
    {
        await using var host = await Start(request => request.Path == "/v1/audio/transcriptions?verify_tee=true"
            ? FixtureHost.Json("""{"text":"spoken","x_0g_trace":{"tee_verified":true}}""") : throw new InvalidOperationException(request.Path));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("zerog/whisper-large-v3"), "model");
        form.Add(new StringContent("json"), "response_format");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "audio.wav");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions?verify_tee=true", form, ZeroG, Provider);
        Assert.True((bool?)(await Read(native))["x_0g_trace"]!["tee_verified"]);
        using var batch = await host.PostAsync("/api/transcriptions", """
            {"model":"zerog/whisper-large-v3","audio":"AQID","mediaType":"audio/wav","providerOptions":{"zerog":{"verify_tee":true,"language":"en"}}}
            """, ZeroG, Provider);
        Assert.Equal("spoken", (string?)(await Read(batch))["text"]);
        Assert.All(host.Requests, request =>
        {
            Assert.DoesNotContain("verify_tee", request.RawBody);
            Assert.Contains("whisper-large-v3", request.RawBody);
            Assert.Equal("aliyun", request.Headers[Provider.Item1]);
        });
    }

    [Fact]
    public async Task ZeroG_discovers_image_route_in_chat_and_uses_sync_for_a_sync_model()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"custom/img","type":"text-to-image","async_supported":false}]}"""),
            "/v1/images/generations" => FixtureHost.Json("""
                {"created":1,"data":[{"b64_json":"AQID"}],"x_0g_trace":{"request_id":"sync-image-trace"}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"zerog/custom/img","messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"Paint"}]}],
             "providerMetadata":{"zerog":{"verify_tee":true}}}
            """, ZeroG);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("sync-image-trace", wire);
        var call = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("custom/img", (string?)call.Body!["model"]);
        Assert.True((bool?)call.Body["verify_tee"]);
    }

    [Fact]
    public async Task Sand_returns_inline_video_and_cleans_only_temp_assets_at_terminal_status()
    {
        var polls = 0;
        var deletes = 0;
        await using var host = await Start(request => (request.Method, request.Path) switch
        {
            ("GET", "/frame.png?sig=private") => Media("image/png"),
            ("POST", "/v1/assets") => FixtureHost.Json($$"""{"id":{{Asset}}}"""),
            ("POST", NativePath) => FixtureHost.Json($$"""{"id":"{{Job}}"}""", HttpStatusCode.Accepted),
            ("GET", NativePath + "/" + Job) => ++polls == 1 ? FixtureHost.Json($$"""{"id":"{{Job}}","status":"processing"}""")
                : FixtureHost.Json($$$"""{"id":"{{{Job}}}","status":"succeeded","output":{"videoUrl":"https://cdn.example/video.mp4?sig=private","width":1920}}"""),
            ("GET", "/video.mp4?sig=private") => Media("video/mp4"),
            ("DELETE", "/v1/assets/" + Asset) => new HttpResponseMessage(++deletes == 1 ? HttpStatusCode.OK : HttpStatusCode.NotFound),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var start = await host.PostAsync(VideoRoute, """
            {"model":"sandai/magi-2","duration":5,"aspectRatio":"16:9",
             "providerOptions":{"sandai":{"generateAudio":false,"seed":4294967295,"parts":[{"type":"text","text":"Animate"},
               {"type":"reference_image","image":{"url":"https://cdn.example/frame.png?sig=private"}},
               {"type":"reference_audio","audio":{"assetId":"13"}}]}}}
            """, Sand);
        var submitted = await Read(start);
        var operation = (string)submitted["operation"]!;
        Assert.StartsWith("sandai/", operation);
        Assert.DoesNotContain(Job, operation);
        Assert.DoesNotContain(Asset, operation);
        Assert.Equal(TimeSpan.FromSeconds(10), start.Headers.RetryAfter?.Delta);
        var upload = Assert.Single(host.Requests, request => request.Path == "/v1/assets");
        Assert.Contains("reference.png", upload.RawBody);
        var create = host.Requests.Last().Body!;
        Assert.Equal(4294967295L, (long?)create["seed"]);
        Assert.False((bool?)create["generateAudio"]);
        Assert.Equal(Asset, (string?)create["parts"]![1]!["image"]!["assetId"]);
        Assert.Equal("13", (string?)create["parts"]![2]!["audio"]!["assetId"]);

        using var wrong = await host.GetAsync($"{VideoRoute}/{operation}", (Sand.Item1, "wrong"));
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        using var pending = await host.GetAsync($"{VideoRoute}/{operation}", Sand);
        Assert.Equal("pending", (string?)(await Read(pending))["status"]);
        Assert.Equal(0, deletes);
        using var completed = await host.GetAsync($"{VideoRoute}/{operation}", Sand);
        var raw = await GatewayTests.Success(completed);
        var done = JsonNode.Parse(raw)!;
        Assert.Equal("sandai/magi-2", (string?)done["response"]!["modelId"]);
        Assert.Equal("AQID", (string?)done["videos"]![0]!["data"]);
        Assert.Equal(1920, (int?)done["providerMetadata"]!["sandai"]!["output"]!["width"]);
        Assert.DoesNotContain("cdn.example", raw);
        Assert.Equal(1, deletes);
        using var replay = await host.GetAsync($"{VideoRoute}/{operation}", Sand);
        Assert.Equal("completed", (string?)(await Read(replay))["status"]);
        Assert.Equal(2, deletes);
        Assert.All(host.Requests.Where(request => request.Host == "cdn.example"), request => Assert.Empty(request.Headers));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("expired")]
    public async Task Sand_Ark_frame_roles_and_terminal_cleanup(string status)
    {
        await using var host = await Start(request => (request.Method, request.Path) switch
        {
            ("POST", "/v1/assets") => FixtureHost.Json($$"""{"id":{{Asset}}}"""),
            ("POST", ArkPath) => FixtureHost.Json($$"""{"id":"{{Job}}"}"""),
            ("GET", ArkPath + "/" + Job) => FixtureHost.Json($$"""{"id":"{{Job}}","status":"{{status}}"}"""),
            ("DELETE", "/v1/assets/" + Asset) => new HttpResponseMessage(HttpStatusCode.OK),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var start = await host.PostAsync(VideoRoute, """
            {"model":"sandai/magi-2","frameImages":[{"frameType":"first_frame","image":{"type":"file","mediaType":"image/png","data":"AQID"}},
                {"frameType":"last_frame","image":{"type":"url","url":"asset://19","mediaType":"image/png"}}],
             "providerOptions":{"sandai":{"duration":8,"aspectRatio":"1:1","enhancePrompt":false}}}
            """, Sand);
        var operation = (string)(await Read(start))["operation"]!;
        var body = host.Requests.Last().Body!;
        Assert.Equal("1:1", (string?)body["ratio"]);
        Assert.False((bool?)body["enhance_prompt"]);
        Assert.Equal("first_frame", (string?)body["content"]![0]!["role"]);
        Assert.Equal("asset://" + Asset, (string?)body["content"]![0]!["image_url"]!["url"]);
        Assert.Equal("last_frame", (string?)body["content"]![1]!["role"]);
        using var done = await host.GetAsync($"{VideoRoute}/{operation}", Sand);
        Assert.Equal("error", (string?)(await Read(done))["status"]);
        Assert.Equal("/v1/assets/" + Asset, Assert.Single(host.Requests, request => request.Method == "DELETE").Path);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task Sand_only_cleans_after_definitive_create_rejection_and_never_resubmits(HttpStatusCode status, bool deletes)
    {
        await using var host = await Start(request => (request.Method, request.Path) switch
        {
            ("POST", "/v1/assets") => FixtureHost.Json($$"""{"id":{{Asset}}}"""),
            ("POST", NativePath) => FixtureHost.Json("""{"error":{"message":"Create rejected"}}""", status),
            ("DELETE", "/v1/assets/" + Asset) => new HttpResponseMessage(HttpStatusCode.OK),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var result = await host.PostAsync(VideoRoute, """
            {"model":"sandai/magi-2","prompt":"animate","inputReferences":[{"type":"file","mediaType":"image/png","data":"AQID"}]}
            """, Sand);
        Assert.False(result.IsSuccessStatusCode);
        Assert.Single(host.Requests, request => request.Path == NativePath);
        Assert.Equal(deletes, host.Requests.Any(request => request.Method == "DELETE"));
    }

    [Fact]
    public async Task Sand_still_cleans_after_terminal_status_when_delivery_fails()
    {
        await using var host = await Start(request => (request.Method, request.Path) switch
        {
            ("POST", "/v1/assets") => FixtureHost.Json($$"""{"id":{{Asset}}}"""),
            ("POST", NativePath) => FixtureHost.Json($$"""{"id":"{{Job}}"}"""),
            ("GET", NativePath + "/" + Job) => FixtureHost.Json($$$"""{"id":"{{{Job}}}","status":"succeeded","output":{"videoUrl":"https://cdn.example/video.mp4?secret=private"}}"""),
            ("GET", "/video.mp4?secret=private") => FixtureHost.Json("""{"error":"secret=private"}""", HttpStatusCode.Forbidden),
            ("DELETE", "/v1/assets/" + Asset) => new HttpResponseMessage(HttpStatusCode.OK),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var result = await host.PostAsync(VideoRoute, """
            {"model":"sandai/magi-2","prompt":"animate","inputReferences":[{"type":"file","mediaType":"image/png","data":"AQID"}]}
            """, Sand);
        var operation = (string)(await Read(result))["operation"]!;
        using var failure = await host.GetAsync($"{VideoRoute}/{operation}", Sand);
        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);
        Assert.DoesNotContain("secret=private", await failure.Content.ReadAsStringAsync());
        Assert.Equal("/v1/assets/" + Asset, Assert.Single(host.Requests, request => request.Method == "DELETE").Path);
    }

    private static HttpResponseMessage Media(string type) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(type) } } };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddZeroG().AddSandAI(),
            additionalHttpClients: ["zerog", "sandai", "sandai-assets"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
