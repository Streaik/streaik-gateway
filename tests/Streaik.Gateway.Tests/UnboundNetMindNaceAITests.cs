using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Streaik.Providers.NaceAI;
using Streaik.Providers.NetMind;

namespace Streaik.Gateway.Tests;

public sealed class UnboundNetMindNaceAITests
{
    private static readonly (string, string) Unbound = ("X-Unbound-Key", "fixture-unbound");
    private static readonly (string, string) NetMind = ("X-NetMind-Key", "fixture-netmind");
    private static readonly (string, string) Nace = ("X-NaceAI-Key", "fixture-naceai");
    private const string NetMindCatalog = """
        {"data":{"models":[{"model_name":"vendor/Model","model_type":"chat","model_exhibition_config":{"title":"Fixture","context":"32K"},
          "billing_metadata":{"usd_input_token_price_unit":"2","usd_output_token_price_unit":4}},
          {"model_name":"vendor/Canvas","model_type":"image"},{"model_name":"vendor/Reader","model_type":"audio"},
          {"model_name":"vendor/Motion","model_type":"video"},{"model_name":"vendor/Vector","model_type":"embedding"}]}}
        """;

    [Fact]
    public async Task Discovery_keeps_native_ids_and_does_not_send_keys_to_the_public_catalog()
    {
        await using var host = await Start(request => request.Host switch
        {
            "platform-api.netmind.ai" => Catalog(request),
            "console.nace.ai" => FixtureHost.Json("""{"models":[{"name":"drex-max"},{"name":"drex-old","description":"Retired version"}]}"""),
            "api.getunbound.ai" => FixtureHost.Reply(request),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Unbound, NetMind, Nace);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal(32000, (int?)models["netmind/vendor/Model"]!["context_window"]);
        Assert.Equal("speech", (string?)models["netmind/vendor/Reader"]!["type"]);
        Assert.Equal("embedding", (string?)models["netmind/vendor/Vector"]!["type"]);
        Assert.Equal("decision", (string?)models["naceai/drex-max"]!["type"]);
        Assert.DoesNotContain("naceai/drex-old", models.Keys);
        Assert.Equal("fixture", (string?)models["unbound/vendor/Model"]!["owned_by"]);
        Assert.Equal("Bearer fixture-unbound", host.Requests.Single(request => request.Host == "api.getunbound.ai").Headers["Authorization"]);
        Assert.Equal("Bearer fixture-naceai", host.Requests.Single(request => request.Host == "console.nace.ai").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("unbound", "/v1/chat/completions", false)]
    [InlineData("unbound", "/v1/responses", true)]
    [InlineData("unbound", "/v1/messages", false)]
    [InlineData("unbound", "/api/chat", true)]
    [InlineData("netmind", "/v1/chat/completions", true)]
    [InlineData("netmind", "/v1/responses", false)]
    [InlineData("netmind", "/v1/messages", true)]
    [InlineData("netmind", "/api/chat", true)]
    public async Task Chat_bridges_preserve_nested_native_metadata(string provider, string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "platform-api.netmind.ai") return Catalog(request);
            Assert.Equal(provider == "netmind" ? "api.netmind.ai" : "api.getunbound.ai", request.Host);
            Assert.Equal(provider == "netmind" ? "/inference-api/openai/chat/completions" : "/v1/chat/completions", request.Path);
            Assert.Equal($"Bearer fixture-{provider}", request.Headers["Authorization"]);
            Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
            Assert.Equal("[null,0,false]", request.Body["native_shape"]!.ToJsonString());
            Assert.False(request.Body.AsObject().ContainsKey("authorization"));
            Assert.Equal(stream, request.Stream);
            return FixtureHost.Reply(request with { Path = "/v1/chat/completions" });
        });
        var request = GatewayTests.Request(route, provider + "/vendor/Model", stream);
        var native = JsonNode.Parse("""{"native_shape":[null,0,false],"model":"other","authorization":"other"}""");
        if (route == "/api/chat") request["providerMetadata"] = new JsonObject { [provider] = native };
        else request[provider] = native;
        using var response = await host.PostAsync(route, request.ToJsonString(), NetMind, Unbound, Nace);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
    }

    [Fact]
    public async Task NetMind_media_embeds_inline_and_uses_native_variation_speech_and_video_transports()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "platform-api.netmind.ai") return Catalog(request);
            if (request.Host == "assets.example")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return Asset("video/mp4");
            }
            Assert.Equal("Bearer fixture-netmind", request.Headers["Authorization"]);
            return (request.Method, request.Path) switch
            {
                ("POST", "/inference-api/openai/images/generations" or "/inference-api/openai/images/variations" or "/inference-api/openai/images/edits")
                    => FixtureHost.Json("""{"data":[{"b64_json":"AQID","diagnostic":{"layers":[null,0]}}]}"""),
                ("POST", "/inference-api/openai/audio/speech") => Asset("audio/wav"),
                ("POST", "/inference-api/openai/embeddings") => FixtureHost.Json("""{"object":"list","model":"vendor/Vector","data":[{"object":"embedding","embedding":[0.25,0.5],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2},"diagnostics":{"batch":true}}"""),
                ("POST", "/v1/generation") => FixtureHost.Json("""{"generation_id":"job-12","status":"pending","diagnostic":{"queue":0}}"""),
                ("GET", "/v1/generation/job-12") => FixtureHost.Json("""{"id":"job-12","status":"completed","model":"vendor/Motion","result":{"data":[{"url":"https://assets.example/output.mp4?token=private-token"}]}}"""),
                ("DELETE", "/v1/generation/job-12") => FixtureHost.Json("{}"),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var generated = await host.PostAsync("/v1/images/generations", """{"model":"netmind/vendor/Canvas","prompt":"draw","netmind":{"fx":{"mode":false}}}""", NetMind);
        Assert.Equal("[null,0]", (await Body(generated))["providerMetadata"]!["netmind"]!["data"]![0]!["diagnostic"]!["layers"]!.ToJsonString());
        using var edited = await host.PostAsync("/v1/images/edits", """{"model":"netmind/vendor/Canvas","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}""", NetMind);
        Assert.Equal("AQID", (string?)(await Body(edited))["data"]![0]!["b64_json"]);
        using var variation = await host.PostAsync("/api/images", """
            {"model":"netmind/vendor/Canvas","prompt":"vary","files":[{"type":"file","mediaType":"image/png","data":"AQID"}],
             "providerOptions":{"netmind":{"diagnostic":[null,0,false]}}}
            """, NetMind);
        Assert.Contains("AQID", await GatewayTests.Success(variation));
        Assert.Contains("[null,0,false]", host.Requests.Single(request => request.Path.EndsWith("/variations", StringComparison.Ordinal)).RawBody!);

        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"netmind/vendor/Reader","input":"read","response_format":"wav","netmind":{"style":{"kind":null}}}""", NetMind);
        speech.EnsureSuccessStatusCode();
        Assert.Equal("audio/wav", speech.Content.Headers.ContentType!.MediaType);
        Assert.Contains("{\"kind\":null}", host.Requests.Last().RawBody!);
        using var speechChat = await host.PostAsync("/api/chat", """
            {"model":"netmind/vendor/Reader","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"read"}]}],
             "providerMetadata":{"netmind":{"voice":"native-voice","response_format":"wav","future":[null,false]}}}
            """, NetMind);
        Assert.Contains("synthesize_speech", await GatewayTests.Success(speechChat));
        var audioBody = host.Requests.Last().RawBody!;
        Assert.Contains("native-voice", audioBody);
        Assert.Contains("[null,false]", audioBody);
        using var embedding = await host.PostAsync("/v1/embeddings", """{"model":"netmind/vendor/Vector","input":"embed"}""", NetMind);
        Assert.Equal("[0.25,0.5]", (await Body(embedding))["data"]![0]!["embedding"]!.ToJsonString());

        using var start = await host.PostAsync("/api/videos", """
            {"model":"netmind/vendor/Motion","prompt":"draw","providerOptions":{"netmind":{"fx":{"enabled":false},"model":"wrong"}}}
            """, NetMind);
        var startBody = await Body(start);
        Assert.Equal(0, (int?)startBody["providerMetadata"]!["netmind"]!["generation"]!["diagnostic"]!["queue"]);
        var videoStart = host.Requests.Last().Body!;
        Assert.Equal("vendor/Motion", (string?)videoStart["model"]);
        Assert.False((bool?)videoStart["config"]!["fx"]!["enabled"]);
        using var poll = await host.GetAsync("/api/videos/" + (string?)startBody["operation"], NetMind);
        var video = await Body(poll);
        Assert.Equal("AQID", (string?)video["videos"]![0]!["data"]);
        Assert.DoesNotContain("private-token", video.ToJsonString());
        Assert.Equal("DELETE", host.Requests.Last().Method);
    }

    [Fact]
    public async Task Nace_documents_keep_upload_tokens_separate_and_return_native_job_metadata()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/upload")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                Assert.Equal("one-time", request.Headers["X-Upload-Token"]);
                Assert.Contains("sample.pdf", request.RawBody!);
                return FixtureHost.Json("""{"result":{"file":{"file_id":"file-1"}}}""");
            }
            Assert.Equal("Bearer fixture-naceai", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey("X-Upload-Token"));
            if (request.Path.StartsWith("/v1/documents/parse", StringComparison.Ordinal))
            {
                Assert.Equal("high", (string?)request.Body!["parse_mode"]);
                Assert.Equal("file-1", (string?)request.Body["source"]!["file_id"]);
                Assert.Equal("[false,null]", request.Body["ocr"]!["future_values"]!.ToJsonString());
                Assert.True(request.Headers.ContainsKey("Idempotency-Key"));
                return FixtureHost.Json("""{"job_id":"doc-1","status":"running"}""", HttpStatusCode.Accepted);
            }
            return request.Path switch
            {
                "/v1/documents/upload-grants" => FixtureHost.Json("""{"result":{"upload_url":"/upload","token":"one-time","workspace_id":"ws-1"}}"""),
                "/v1/documents/jobs/doc-1" => FixtureHost.Json("""{"job_id":"doc-1","status":"succeeded","result":{"document":{"markdown":"Parsed sample"},"future_values":[null,false]}}"""),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"naceai/parse-high","input":[{"role":"user","content":[{"type":"input_file","filename":"sample.pdf","file_data":"data:application/pdf;base64,AQID"}]}],
             "naceai":{"ocr":{"future_values":[false,null]}}}
            """, Nace);
        var body = await Body(response);
        Assert.Contains("Parsed sample", body["output"]!.ToJsonString());
        Assert.Equal("[null,false]", body["providerMetadata"]!["naceai"]!["jobs"]![0]!["result"]!["future_values"]!.ToJsonString());
        Assert.DoesNotContain("one-time", body.ToJsonString());
    }

    [Theory]
    [InlineData("/api/chat", """{"model":"naceai/parse","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet","url":"https://example.com/report.xlsx"}]}]}""")]
    [InlineData("/v1/chat/completions", """{"model":"naceai/parse","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"report.xlsx","file_data":"https://example.com/report.xlsx"}}]}]}""")]
    [InlineData("/v1/messages", """{"model":"naceai/parse","max_tokens":32,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"url","url":"https://example.com/report.xlsx"}}]}]}""")]
    public async Task Nace_documents_keep_file_links_across_chat_adapters(string route, string payload)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/documents/parse?wait_seconds=60", request.Path);
            Assert.Equal("https://example.com/report.xlsx", (string?)request.Body!["source"]!["url"]);
            return FixtureHost.Json("""{"job_id":"doc-1","status":"succeeded","result":{"document":{"markdown":"Parsed sheet"}}}""");
        });
        using var response = await host.PostAsync(route, payload, Nace);
        Assert.Contains("Parsed sheet", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Nace_browser_can_resume_by_native_id_and_keeps_raw_completion()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer fixture-naceai", request.Headers["Authorization"]);
            if (request.Method == "POST")
            {
                Assert.Equal("https://example.com/", (string?)request.Body!["start_url"]);
                Assert.Equal("[null,false]", request.Body["artifacts"]!["future"]!.ToJsonString());
            }
            else Assert.Equal("/v1/browser/runs/run-1", request.Path);
            return FixtureHost.Json("""{"id":"run-1","status":"succeeded","answer_text":"Example heading","steps":[{"future":null}]}""");
        });
        using var start = await host.PostAsync("/api/chat", """
            {"model":"naceai/browser-run","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Read the example heading"}]}],
             "providerMetadata":{"naceai":{"start_url":"https://example.com/","artifacts":{"future":[null,false]}}}}
            """, Nace);
        var ui = await GatewayTests.Success(start);
        Assert.Contains("Example heading", ui);
        Assert.Contains("run-1", ui);
        Assert.Contains("tool-output-available", ui);
        using var resume = await host.PostAsync("/v1/responses", """{"model":"naceai/browser-run","input":"Show me the result","stream":true,"naceai":{"run_id":"run-1"}}""", Nace);
        var response = await GatewayTests.Success(resume);
        Assert.Contains("response.completed", response);
        Assert.Contains("\"future\":null", response);
        Assert.Single(host.Requests, request => request.Method == "POST");
    }

    [Theory]
    [InlineData("/api/decisions", """{"model":"naceai/drex-max","state":[{"type":"text","text":"Review"}],"questions":{"q":{"type":"boolean","instructions":"Check it"}},"providerOptions":{"naceai":{"trace":{"mode":false}}}}""", "q")]
    [InlineData("/v1/decisions", """{"model":"naceai/drex-max","input":"Review","questions":[{"type":"predicate","instructions":"Check it"}],"naceai":{"trace":{"mode":false}}}""", "question-0")]
    public async Task Nace_decisions_preserve_native_request_and_response(string route, string payload, string key)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/systemone", request.Path);
            Assert.Equal("drex-max", (string?)request.Body!["model"]);
            Assert.Equal("noul", (string?)request.Body["questions"]![key]!["type"]);
            Assert.False((bool?)request.Body["trace"]!["mode"]);
            return FixtureHost.Json($$"""{"model":"drex-max","answers":{"{{key}}":{"noul":0.75} },"usage":{"input_tokens":3,"output_tokens":1},"diagnostic":[null,false]}""");
        });
        using var result = await host.PostAsync(route, payload, Nace);
        var wire = await GatewayTests.Success(result);
        Assert.Contains("0.75", wire);
        Assert.Contains("[null,false]", wire);
    }

    private static HttpResponseMessage Catalog(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("POST", request.Method);
        Assert.Equal("/inference/queryModelList", request.Path);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        return FixtureHost.Json(NetMindCatalog);
    }

    private static HttpResponseMessage Asset(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddUnbound().AddNetMind().AddNaceAI().AddStreaikReferences(),
            additionalHttpClients: ["unbound", "netmind", "netmind-catalog", "netmind-assets", "naceai", "naceai-uploads"]);
}
