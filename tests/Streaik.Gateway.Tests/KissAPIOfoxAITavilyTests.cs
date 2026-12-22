using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.KissAPI;
using Streaik.Providers.OfoxAI;
using Streaik.Providers.Tavily;

namespace Streaik.Gateway.Tests;

public sealed class KissAPIOfoxAITavilyTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Image = "/v1/images/generations";
    private const string OfoxCatalog = """{"data":[{"id":"vendor/Model","context_length":64000},{"id":"vendor/paint","type":"image"}]}""";
    private const string Future = """[null,false,{"precision":12345678901234567890.12345}]""";

    [Fact]
    public async Task Models_use_the_correct_catalog_and_never_authenticate_a_public_listing()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.kissapi.ai" => FixtureHost.Reply(request),
            "api.ofox.ai" => FixtureHost.Json(OfoxCatalog),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Read(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var listed = await host.GetAsync("/v1/models", Key("kissapi"), Key("ofoxai"), Key("tavily"));
        var catalog = (await Read(listed))["data"]!.AsArray().ToDictionary(x => (string)x!["id"]!);
        Assert.Equal("language", (string?)catalog["kissapi/vendor/Model"]!["type"]);
        Assert.Equal("image", (string?)catalog["ofoxai/vendor/paint"]!["type"]);
        Assert.Equal(64000, (int?)catalog["ofoxai/vendor/Model"]!["context_window"]);
        foreach (var model in new[] { "auto", "mini", "pro", "crawl", "extract" }) Assert.Contains("tavily/" + model, catalog.Keys);
        Auth(host.Requests.Single(x => x.Host == "api.kissapi.ai"), "kissapi");
        Assert.Empty(host.Requests.Single(x => x.Host == "api.ofox.ai").Headers);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("kissapi", Chat, false, Chat)]
    [InlineData("kissapi", Responses, true, Chat)]
    [InlineData("kissapi", Messages, false, Messages)]
    [InlineData("kissapi", Messages, true, Messages)]
    [InlineData("kissapi", Vercel, true, Chat)]
    [InlineData("ofoxai", Chat, true, Chat)]
    [InlineData("ofoxai", Responses, false, Responses)]
    [InlineData("ofoxai", Responses, true, Responses)]
    [InlineData("ofoxai", Messages, true, "/anthropic/v1/messages")]
    [InlineData("ofoxai", Vercel, true, Responses)]
    public async Task Text_routes_keep_native_options_and_routing_controls(string provider, string route, bool stream, string upstream)
    {
        await using var host = await Start(request => request.Method == "GET" ? FixtureHost.Json(OfoxCatalog)
            : FixtureHost.Reply(request with { Path = upstream.EndsWith(Messages, StringComparison.Ordinal) ? Messages : upstream }));
        var payload = GatewayTests.Request(route, provider + "/vendor/Model", stream);
        var options = JsonNode.Parse($$"""{"model":"forged","stream":false,"authorization":"forged","future":{{Future}}}""");
        if (route == Vercel) payload["providerMetadata"] = new JsonObject { [provider] = options };
        else payload[provider] = options;
        using var response = await host.PostAsync(route, payload.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route != Vercel && (route == upstream || provider == "ofoxai" && route == Messages))
            Assert.Contains(route == Messages && stream ? "future_content" : "future_response", wire);
        var request = Assert.Single(host.Requests, x => x.Method == "POST");
        Assert.Equal(upstream, request.Path);
        Assert.Equal(provider == "kissapi" ? "api.kissapi.ai" : "api.ofox.ai", request.Host);
        Auth(request, provider);
        Assert.Equal(stream, request.Stream);
        Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
        Assert.Equal(Future, request.Body["future"]!.ToJsonString());
        Assert.Null(request.Body["authorization"]);
        if (route == Messages) Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Ofox_images_inline_downloads_without_gateway_or_provider_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            Image => FixtureHost.Json("""{"data":[{"url":"https://assets.example.com/image.png?access=private","diagnostic":{"items":[null,true]}}],"trace":"future"}"""),
            "/image.png?access=private" => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/images", """
            {"model":"ofoxai/vendor/paint","prompt":"draw","providerOptions":{"ofoxai":{"future":[null,true],"model":"bad","authorization":"bad"}}}
            """, Key("ofoxai"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("diagnostic", wire);
        Assert.DoesNotContain("access=private", wire);
        var request = host.Requests.Single(x => x.Path == Image);
        Auth(request, "ofoxai");
        Assert.Equal("vendor/paint", (string?)request.Body!["model"]);
        Assert.Equal("[null,true]", request.Body["future"]!.ToJsonString());
        Assert.Null(request.Body["response_format"]);
        Assert.Empty(host.Requests.Single(x => x.Host == "assets.example.com").Headers);
    }

    [Fact]
    public async Task Ofox_catalog_classified_images_route_from_Vercel_without_a_text_request()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(OfoxCatalog),
            Image => FixtureHost.Json("""{"data":[{"b64_json":"AQID"}],"native":[null,true]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "ofoxai/vendor/paint", true).ToJsonString(), Key("ofoxai"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("native", wire);
        Assert.Equal(new[] { "/v1/models", Image }, host.Requests.Select(x => x.Path));
    }

    [Fact]
    public async Task Tavily_polls_with_usage_and_preserves_structured_output_sources_and_metadata()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/research" => FixtureHost.Json("""{"request_id":"r-1"}"""),
            "/research/r-1?include_usage=true" when Interlocked.Increment(ref polls) == 1 => FixtureHost.Json("""{"status":"in_progress"}"""),
            "/research/r-1?include_usage=true" => FixtureHost.Json("""
                {"status":"completed","content":{"answer":42},"sources":[{"url":"https://example.com/report","title":"Report","rank":1}],
                 "usage":{"input_tokens":8,"output_tokens":3,"credits":4},"native":{"flags":[false,null]},"api_key":"tavily-fixture"}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"tavily/pro","input":"research it","text":{"format":{"type":"json_schema","name":"report","schema":{"type":"object"}}},
             "providerOptions":{"tavily":{"include_usage":true,"future":[null,false],"model":"bad","stream":true}}}
            """, Key("tavily"));
        var body = await Read(response);
        Assert.Equal("r-1", (string?)body["id"]);
        Assert.Equal("{\"answer\":42}", (string?)body["output"]![0]!["content"]![0]!["text"]);
        Assert.Equal("https://example.com/report", (string?)body["output"]![0]!["content"]![0]!["annotations"]![0]!["url"]);
        Assert.Equal("[false,null]", body["providerMetadata"]!["tavily"]!["native"]!["flags"]!.ToJsonString());
        Assert.Equal(4, (int?)body["providerMetadata"]!["tavily"]!["usage"]!["credits"]);
        Assert.DoesNotContain("tavily-fixture", body.ToJsonString());
        var publish = host.Requests.Single(x => x.Method == "POST");
        Assert.Equal("pro", (string?)publish.Body!["model"]);
        Assert.Equal("research it", (string?)publish.Body["input"]);
        Assert.Equal("object", (string?)publish.Body["output_schema"]!["type"]);
        Assert.False((bool)publish.Body["stream"]!);
        Assert.Null(publish.Body["include_usage"]);
        Assert.Equal(2, polls);
        Assert.All(host.Requests, request => Auth(request, "tavily"));
    }

    [Theory]
    [InlineData(Responses, "response.completed")]
    [InlineData(Chat, "chat.completion.chunk")]
    [InlineData(Messages, "citations_delta")]
    [InlineData(Vercel, "source-url")]
    public async Task Tavily_research_stream_converts_lifecycle_and_sources(string route, string terminal)
    {
        await using var host = await Start(_ => FixtureHost.Sse(
            """{"id":"research-1","choices":[{"index":0,"delta":{"tool_calls":{"type":"tool_call","tool_call":[{"id":"tool_1","name":"search","query":"topic"}]}}}]}""",
            """{"id":"research-1","choices":[{"index":0,"delta":{"tool_calls":{"type":"tool_response","tool_response":[{"id":"tool_1","name":"search","sources":[{"url":"https://example.com/report","title":"Report","rank":1}]}]}}}]}""",
            """{"id":"research-1","choices":[{"index":0,"delta":{"content":"from Tavily"},"finish_reason":"stop"}]}""",
            """{"id":"research-1","choices":[],"usage":{"credits":3},"future":[null,true]}""", "[DONE]"));
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "tavily/mini", true).ToJsonString(), Key("tavily"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("from Tavily", wire);
        Assert.Contains(terminal, wire);
        if (route is Vercel or Responses)
        {
            Assert.Contains("tool_1", wire);
            Assert.Contains("credits", wire);
        }
        Auth(Assert.Single(host.Requests), "tavily");
    }

    [Theory]
    [InlineData("crawl", "/crawl", "url")]
    [InlineData("extract", "/extract", "urls")]
    public async Task Tavily_web_tasks_use_buffered_native_endpoints_and_keep_failed_results(string model, string path, string field)
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"request_id":"page","results":[{"url":"https://example.com/","raw_content":"page text"}],
             "failed_results":[{"url":"https://example.com/private","error":"not available"}]}
            """));
        var payload = GatewayTests.Request(Responses, "tavily/" + model, true);
        payload["tavily"] = JsonNode.Parse("""{"urls":["https://example.com/","https://example.com/"],"future":[null,true]}""");
        using var response = await host.PostAsync(Responses, payload.ToJsonString(), Key("tavily"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("page text", wire);
        Assert.Contains("failed_results", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(path, sent.Path);
        Assert.False(sent.Stream);
        Assert.Null(sent.Body!["stream"]);
        Assert.NotNull(sent.Body[field]);
    }

    [Fact]
    public async Task Tavily_truncated_research_is_not_reported_as_success()
    {
        await using var host = await Start(_ => FixtureHost.Sse("""{"id":"job","choices":[{"delta":{"content":"partial"}}]}"""));
        using var response = await host.PostAsync(Responses, """{"model":"tavily/auto","input":"question","stream":true}""", Key("tavily"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("response.failed", wire);
        Assert.DoesNotContain("response.completed", wire);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Vercel)]
    public async Task Tavily_translates_schema_requests_on_compatibility_routes(string route)
    {
        await using var host = await Start(_ => FixtureHost.Sse("""
            {"id":"job","choices":[{"delta":{"content":{"value":1}},"finish_reason":"stop"}]}
            """, "[DONE]"));
        var body = GatewayTests.Request(route, "tavily/auto", true);
        var schema = JsonNode.Parse("""{"type":"object"}""")!;
        if (route == Messages) body["output_config"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = schema } };
        else if (route == Chat) body["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = "report", ["schema"] = schema } };
        else body["response_format"] = new JsonObject { ["type"] = "json_schema", ["name"] = "report", ["schema"] = schema };
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("tavily"));
        var wire = await GatewayTests.Success(response);
        Assert.Equal("object", (string?)Assert.Single(host.Requests).Body!["output_schema"]!["type"]);
        Assert.Contains("value", wire);
        if (route == Vercel) Assert.Contains("data-report", wire);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddKissAPI().AddOfoxAI().AddTavily(),
            additionalHttpClients: ["kissapi", "ofoxai", "ofoxai-assets", "tavily"]);

    private static (string, string) Key(string id) => id switch
    { "kissapi" => ("X-KissAPI-Key", "kissapi-fixture"), "ofoxai" => ("X-OfoxAI-Key", "ofoxai-fixture"), _ => ("X-Tavily-Key", "tavily-fixture") };

    private static void Auth(FixtureHost.UpstreamRequest request, string provider)
    {
        Assert.Equal("Bearer " + Key(provider).Item2, request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey(Key(provider).Item1));
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
