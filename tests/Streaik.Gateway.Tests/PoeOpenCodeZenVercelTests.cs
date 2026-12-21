using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class PoeOpenCodeZenVercelTests
{
    private const string Native = "[null,false,{\"counter\":9007199254740993}]";
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string WebChat = "/api/chat";
    private static readonly (string, string) Poe = Key("poe"), Zen = Key("opencodezen"), Vercel = Key("vercel");

    [Fact]
    public async Task Discovery_keeps_native_ids_and_distinguishes_supported_modalities()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.poe.com" when request.Path == "/v1/models" => FixtureHost.Json("""
                {"data":[{"id":"Bot/Chat","owned_by":"vendor","context_window":{"context_length":8192},
                "pricing":{"prompt":"0","completion":"0.000002"}},{"id":"VendorMovie","type":"video"}]}
                """),
            "opencode.ai" when request.Path == "/zen/v1/models" => FixtureHost.Json("""
                {"data":[{"id":"gpt-fixture","owned_by":"vendor"},{"id":"jev-1.13"}]}
                """),
            "ai-gateway.vercel.sh" when request.Path == "/v1/models" && request.Headers["Authorization"] == "Bearer vercel-fixture" => FixtureHost.Json("""
                {"data":[{"id":"vendor/Text","type":"text-generation","name":"Text label"},
                {"id":"vendor/embed","type":"embedding"},{"id":"vendor/imagen-4"}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        }, builder => builder.Configuration["Providers:opencodezen:AllowKeylessModelListing"] = "true");
        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("ai-gateway.vercel.sh", host.Requests.Select(request => request.Host));
        using var response = await host.GetAsync("/v1/models", Poe, Vercel);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal(8192, (int?)models["poe/Bot/Chat"]!["context_window"]);
        Assert.Equal(0.000002m, (decimal?)models["poe/Bot/Chat"]!["pricing"]!["output"]);
        Assert.Equal("video", (string?)models["poe/VendorMovie"]!["type"]);
        Assert.Equal("language", (string?)models["opencodezen/gpt-fixture"]!["type"]);
        Assert.Equal("decision", (string?)models["opencodezen/jev-1.13"]!["type"]);
        Assert.Equal("decision", (string?)models["opencodezen/jev-1.13-free"]!["type"]);
        Assert.Equal("Text label", (string?)models["vercel/vendor/Text"]!["name"]);
        Assert.DoesNotContain("vercel/vendor/embed", models.Keys);
        Assert.DoesNotContain("vercel/vendor/imagen-4", models.Keys);
        Assert.All(host.Requests.Where(request => request.Host == "opencode.ai"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    [Theory]
    [InlineData("poe", "Bot/Chat", Chat, Chat, false)]
    [InlineData("poe", "Bot/Chat", Responses, Responses, true)]
    [InlineData("poe", "Bot/Chat", Messages, Messages, false)]
    [InlineData("poe", "Bot/Chat", WebChat, Chat, true)]
    [InlineData("opencodezen", "gpt-fixture", Chat, Chat, false)]
    [InlineData("opencodezen", "claude-fixture", Responses, Responses, false)]
    [InlineData("opencodezen", "qwen-fixture", Messages, Messages, true)]
    [InlineData("opencodezen", "gpt-fixture", WebChat, Responses, true)]
    [InlineData("opencodezen", "claude-fixture", WebChat, Messages, true)]
    [InlineData("opencodezen", "qwen-fixture", WebChat, Messages, true)]
    [InlineData("opencodezen", "deepseek-fixture", WebChat, Chat, true)]
    [InlineData("vercel", "vendor/Text", Chat, Chat, true)]
    [InlineData("vercel", "vendor/Text", Responses, Chat, false)]
    [InlineData("vercel", "vendor/Text", Responses, Chat, true)]
    [InlineData("vercel", "vendor/Text", Messages, Chat, false)]
    [InlineData("vercel", "vendor/Text", WebChat, Chat, true)]
    public async Task Text_routes_keep_native_options_and_response_metadata(string provider, string model, string route, string upstream, bool stream)
    {
        var prefix = provider == "opencodezen" ? "/zen" : "";
        await using var host = await Start(request => request.Method == "GET"
            ? FixtureHost.Json("""{"data":[{"id":"Bot/Chat","type":"language"}]}""")
            : TextReply(request with { Path = upstream }));
        var options = JsonNode.Parse($$"""{"native_option":{{Native}},"model":"spoof","stream":false,"authorization":"spoof"}""")!;
        var payload = JsonNode.Parse(route switch
        {
            WebChat => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""",
            Responses => """{"input":"hi"}""",
            Messages => """{"messages":[{"role":"user","content":"hi"}],"max_tokens":32}""",
            _ => """{"messages":[{"role":"user","content":"hi"}]}"""
        })!;
        payload["model"] = $"{provider}/{model}";
        if (route != WebChat) payload["stream"] = stream;
        if (route == WebChat) payload["providerMetadata"] = new JsonObject { [provider] = options };
        else if (provider == "vercel" && upstream != route) payload["providerOptions"] = new JsonObject { [provider] = options };
        else payload[provider] = options;

        using var response = await host.PostAsync(route, payload.ToJsonString(), Key(provider), ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(prefix + upstream, sent.Path);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal(Native, sent.Body["native_option"]!.ToJsonString());
        Assert.DoesNotContain("spoof", sent.RawBody!);
        Assert.Equal($"Bearer {provider}-fixture", sent.Headers["Authorization"]);
        if (upstream == Messages)
        {
            Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
            if (provider == "opencodezen") Assert.Equal("opencodezen-fixture", sent.Headers["x-api-key"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Zen_uses_System_One_and_preserves_choice_score_and_native_metadata(bool sdk)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("opencode.ai", request.Host);
            Assert.Equal("/inference/systemone/v1/systemone", request.Path);
            Assert.Equal("Bearer opencodezen-fixture", request.Headers["Authorization"]);
            Assert.Equal("jev-1.13", (string?)request.Body!["model"]);
            Assert.Equal("evidence", sdk ? (string?)request.Body["state"]![0]!["content"]![0]!["text"] : (string?)request.Body["state"]);
            var questions = request.Body["questions"]!;
            Assert.Equal("noul", (string?)questions[sdk ? "flag" : "question-0"]!["type"]);
            if (!sdk) Assert.Equal("true: yes", (string?)questions["question-1"]!["criteria"]!["option-0"]);
            var answers = sdk ? """{"flag":{"noul":0.8}}""" : """
                {"question-0":{"noul":0.8},
                 "question-1":{"type":"choice","choice":"option-0","confidence":0.95,"probabilities":{"option-0":0.9,"option-1":0.1}},
                 "question-2":{"type":"score","score":0.5,"confidence":0.6,"legend":{"0":"low","1":"medium","2":"high"},"probabilities":{"0":0.5,"1":0.5,"2":0}}}
                """;
            var result = FixtureHost.Json($$"""
                {"model":"jev-1.13","answers":{{answers}},"usage":{"input_tokens":7,"output_tokens":3},"trace":{"values":{{Native}} } }
                """);
            result.Headers.Add("x-request-id", "zen-fixture-decision");
            return result;
        });
        using var response = await host.PostAsync(sdk ? "/api/decisions" : "/v1/decisions", sdk ? """
            {"model":"opencodezen/jev-1.13","stateFormat":"sdk","state":[{"type":"text","text":"evidence"}],
             "questions":{"flag":{"type":"boolean","instructions":"Check"}}}
            """ : """
            {"model":"opencodezen/jev-1.13","input":"evidence","questions":[{"name":"p","type":"predicate","instructions":"Check"},
             {"name":"c","type":"choice","instructions":"Choose","choices":[{"value":true,"description":"yes"},{"value":"no"}]},
             {"name":"s","type":"score","instructions":"Score","levels":[{"label":"low"},{"label":"medium"},{"label":"high"}]}]}
            """, Zen);
        var body = await Body(response);
        Assert.Equal(Native, body["providerMetadata"]!["opencodezen"]!["trace"]!["values"]!.ToJsonString());
        if (sdk)
        {
            Assert.Equal(0.8, (double?)body["answers"]!["flag"]!["probability"]);
            Assert.Equal("zen-fixture-decision", (string?)body["response"]!["id"]);
        }
        else
        {
            Assert.Equal(10, (int?)body["usage"]!["total_tokens"]);
            Assert.True((bool?)body["answers"]![1]!["choice"]);
            Assert.Equal(0.95, (double?)body["answers"]![1]!["confidence"]);
            Assert.Equal(0.25, (double?)body["answers"]![2]!["score"]);
        }
    }

    [Fact]
    public async Task Poe_video_uses_stateless_polling_and_returns_inline_content()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("api.poe.com", request.Host);
            Assert.Equal("Bearer poe-fixture", request.Headers["Authorization"]);
            if (request.Path == "/v1/videos" && request.Method == "POST")
            {
                Assert.Equal("VendorMovie", (string?)request.Body!["model"]);
                Assert.Equal("make a movie", (string?)request.Body["prompt"]);
                Assert.Equal("AQID", (string?)request.Body["input_image"]);
                Assert.Equal(5, (int?)request.Body["seconds"]);
                Assert.Equal("720p", (string?)request.Body["size"]);
                Assert.Equal(Native, request.Body["native_option"]!.ToJsonString());
                Assert.DoesNotContain("spoof", request.RawBody!);
                return FixtureHost.Json($$"""{"id":"video-fixture","created_at":1700000000,"trace":{{Native}}}""");
            }
            if (request.Path == "/v1/videos/video-fixture")
            {
                var status = Interlocked.Increment(ref polls) switch { 1 => "in_progress", 2 => "completed", _ => "failed" };
                return FixtureHost.Json($$"""{"id":"video-fixture","status":"{{status}}","error":{"message":"render failed"},"trace":{{Native}}}""");
            }
            Assert.Equal("/v1/videos/video-fixture/content", request.Path);
            return VideoBytes();
        });
        using var start = await host.PostAsync("/api/videos", $$"""
            {"model":"poe/VendorMovie","prompt":"make a movie","duration":5,"resolution":"720p","fps":24,
             "image":{"type":"file","mediaType":"image/png","data":"data:image/png;base64,AQID"},
             "providerOptions":{"poe":{"native_option":{{Native}},"model":"spoof","prompt":"spoof","authorization":"spoof"} } }
            """, Poe);
        var job = await Body(start);
        Assert.Equal("fps", (string?)job["warnings"]![0]!["feature"]);
        Assert.Equal(Native, job["providerMetadata"]!["poe"]!["trace"]!.ToJsonString());
        var route = $"/api/videos/{(string?)job["operation"]}";
        using var wrongKey = await host.GetAsync(route, (Poe.Item1, "wrong"));
        Assert.False(wrongKey.IsSuccessStatusCode);
        using var pending = await host.GetAsync(route, Poe);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var done = await host.GetAsync(route, Poe);
        var result = await Body(done);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal("video/webm", (string?)result["videos"]![0]!["mediaType"]);
        Assert.Equal("poe/VendorMovie", (string?)result["response"]!["modelId"]);
        Assert.Equal(Native, result["providerMetadata"]!["poe"]!["trace"]!.ToJsonString());
        using var failed = await host.GetAsync(route, Poe);
        Assert.Equal("render failed", (string?)(await Body(failed))["error"]);
        Assert.Single(host.Requests, request => request.Path.EndsWith("/content", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Poe_detects_a_video_bot_from_catalog_without_relying_on_its_name()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"CustomBot","type":"video"}]}"""),
            "/v1/videos" => FixtureHost.Json("""{"id":"result"}"""),
            "/v1/videos/result" => FixtureHost.Json($$"""{"id":"result","status":"completed","trace":{{Native}}}"""),
            "/v1/videos/result/content" => VideoBytes(),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(WebChat, """
            {"model":"poe/CustomBot","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"make a movie"}]}]}
            """, Poe);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("generate_video", wire);
        Assert.Contains("tool-output-available", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains(Native, wire);
    }

    private static HttpResponseMessage TextReply(FixtureHost.UpstreamRequest request)
        => request is { Path: Messages, Stream: true }
            ? FixtureHost.Sse(FixtureHost.MessageStart, """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
                """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hello"},"future_response":true}""",
                """{"type":"content_block_stop","index":0}""", FixtureHost.MessageDelta, FixtureHost.MessageStop)
            : FixtureHost.Reply(request);

    private static HttpResponseMessage VideoBytes() => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("video/webm") } } };

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"{provider}-fixture");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream, Action<WebApplicationBuilder>? configure = null)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddPoe().AddOpenCodeZen().AddVercel(),
            configureHost: configure, additionalHttpClients: ["poe", "opencodezen", "vercel"]);
}
