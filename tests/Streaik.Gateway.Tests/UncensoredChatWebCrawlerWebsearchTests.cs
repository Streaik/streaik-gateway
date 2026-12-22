using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Streaik.Providers.UncensoredChat;
using Streaik.Providers.WebCrawlerAPI;
using Streaik.Providers.WebsearchAPI;

namespace Streaik.Gateway.Tests;

public sealed class UncensoredChatWebCrawlerWebsearchTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string CrawlModel = "webcrawlerapi/openai/gpt-5.4-mini", SearchModel = "websearchapi/WebSearch", ScrapeModel = "websearchapi/WebScraper";
    private static readonly (string, string) Uncensored = ("X-UncensoredChat-Key", "uncensored-fixture"),
        Crawl = ("X-WebCrawlerAPI-Key", "crawler-fixture"), Search = ("X-WebsearchAPI-Key", "search-fixture");

    [Fact]
    public async Task Models_are_credential_gated_and_require_no_upstream_discovery()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected catalog HTTP call"));
        using var anonymous = await host.GetAsync("/v1/models");
        var noKey = await GatewayTests.Success(anonymous);
        foreach (var id in new[] { "uncensoredchat/", "webcrawlerapi/", "websearchapi/" }) Assert.DoesNotContain(id, noKey);
        using var authenticated = await host.GetAsync("/v1/models", Uncensored, Crawl, Search);
        var models = (await Body(authenticated))["data"]!.AsArray();
        foreach (var id in new[] { "uncensoredchat/uncensored-v2", CrawlModel, SearchModel, ScrapeModel })
            Assert.Contains(models, m => (string?)m?["id"] == id && (string?)m["type"] == "language");
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task UncensoredChat_uses_native_chat_and_keeps_raw_options(string route, bool stream)
    {
        await using var host = await Start(r => FixtureHost.Reply(r with { Path = Chat }));
        var request = GatewayTests.Request(route, "uncensoredchat/uncensored-v2", stream);
        SetOptions(request, route, "uncensoredchat", """{"future":{"nested":[false,null]},"authorization":"ignored","model":"ignored","stream":false}""");
        using var response = await host.PostAsync(route, request.ToJsonString(), Uncensored);
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        Assert.Contains("future_response", body);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("uncensored.chat", "/api/v1/chat/completions"), (sent.Host, sent.Path));
        Assert.Equal("Bearer " + Uncensored.Item2, sent.Headers["Authorization"]);
        Assert.Equal("uncensored-v2", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(stream, (bool?)sent.Body["stream"] ?? false);
        Assert.Null(sent.Body["authorization"]);
        Assert.True(JsonNode.DeepEquals(sent.Body["future"]!["nested"], JsonNode.Parse("[false,null]")));
    }

    [Fact]
    public async Task WebCrawlerAPI_submits_once_polls_and_reports_progress_cost_and_sources()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/agent" => FixtureHost.Json("""{"id":"job-12","status":"queued","position":4}"""),
            "/v1/agent/job/job-12" => FixtureHost.Json("""
                {"id":"job-12","status":"done","success":true,"balance_used_usd":"0.012", "urls":["https://example.com/doc"],"data":{"answer":"crawl answer","items":[null,2]},"trace":{"future":[false,null]}}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        var request = GatewayTests.Request(Vercel, CrawlModel, true);
        SetOptions(request, Vercel, "webcrawlerapi", """
            {"max_spend_usd":0.05,"seed_urls_only":false,"urls":["https://example.com/seed"],"output_schema":{"type":"object"},"future":{"nested":[1,null]},"model":"ignored","stream":true}
            """);
        using var response = await host.PostAsync(Vercel, request.ToJsonString(), Crawl);
        var sse = await GatewayTests.Success(response);
        Assert.Contains("crawl answer", sse);
        Assert.Contains(GatewayTests.ProviderProgress(sse, "webcrawlerapi"), m => (string?)m["raw"]?["status"] == "queued");
        Assert.Equal("https://example.com/doc", (string?)GatewayTests.Part(sse, "source-url")["url"]);
        var finish = GatewayTests.Part(sse, "finish")["messageMetadata"]!;
        Assert.Equal(0.012m, (decimal?)finish["providerMetadata"]?["gateway"]?["cost"]);
        var metadata = finish["providerMetadata"]!["webcrawlerapi"]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[false,null]"), metadata["raw"]!["trace"]!["future"]));
        Assert.Equal(2, (int?)metadata["structured_output"]!["items"]![1]);
        Assert.Equal(new[] { ("POST", "/v1/agent"), ("GET", "/v1/agent/job/job-12") }, host.Requests.Select(r => (r.Method, r.Path)));
        Assert.All(host.Requests, r => Assert.Equal("Bearer " + Crawl.Item2, r.Headers["Authorization"]));
        var body = host.Requests.First().Body!;
        Assert.Equal("openai/gpt-5.4-mini", (string?)body["model"]);
        Assert.Equal("user: hello", (string?)body["prompt"]);
        Assert.Equal(0.05m, (decimal?)body["max_spend_usd"]);
        Assert.False((bool?)body["seed_urls_only"]);
        Assert.Equal("https://example.com/seed", (string?)body["urls"]![0]);
        Assert.Equal("object", (string?)body["output_schema"]!["type"]);
        Assert.Equal(1, (int?)body["future"]!["nested"]![0]);
        Assert.Null(body["stream"]);
    }

    [Fact]
    public async Task WebCrawlerAPI_requires_a_budget_and_preserves_a_failed_terminal_result()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"id":"failed-job","status":"failed","error_reason":"Budget exhausted","future":{"attempt":2}}"""));
        using var invalid = await host.PostAsync(Responses, $$$"""{"model":"{{{CrawlModel}}}","input":"test","webcrawlerapi":{"max_spend_usd":0}}""", Crawl);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(host.Requests);
        using var failed = await host.PostAsync(Responses, $$$"""{"model":"{{{CrawlModel}}}","input":"test","webcrawlerapi":{"max_spend_usd":0.01}}""", Crawl);
        var result = await Body(failed);
        Assert.Equal("failed", (string?)result["status"]);
        Assert.Equal("Budget exhausted", (string?)result["error"]!["message"]);
        Assert.Equal(2, (int?)result["providerMetadata"]!["webcrawlerapi"]!["raw"]!["future"]!["attempt"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task WebCrawlerAPI_does_not_poll_after_the_request_is_cancelled()
    {
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(r =>
        {
            if (r.Method != "POST") throw new InvalidOperationException(r.Path);
            submitted.TrySetResult();
            return FixtureHost.Json("""{"id":"queued-job","status":"queued"}""");
        });
        using var message = new HttpRequestMessage(HttpMethod.Post, Responses)
        {
            Content = JsonContent.Create(new { model = CrawlModel, input = "hello", stream = true, webcrawlerapi = new { max_spend_usd = 0.01m } })
        };
        message.Headers.TryAddWithoutValidation(Crawl.Item1, Crawl.Item2);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = host.Client.SendAsync(message, cancel.Token);
        await submitted.Task.WaitAsync(cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Task.Delay(TimeSpan.FromMilliseconds(2200));
        Assert.Equal("POST", Assert.Single(host.Requests).Method);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task WebsearchAPI_preserves_citations_credit_headers_and_raw_JSON_across_protocols(string route, bool stream)
    {
        await using var host = await Start(_ =>
        {
            var reply = FixtureHost.Json("""
                {"answer":"search answer","organic":[{"url":"https://example.com/doc","title":"Docs","description":"Snippet","futureSource":[1,null]}],"futureResult":{"flags":[false,null]}}
                """);
            reply.Headers.Add("X-Credits-Consumed", "2");
            return reply;
        });
        var input = GatewayTests.Request(route, SearchModel, stream);
        SetOptions(input, route, "websearchapi", """{"includeContent":false,"future":{"nested":[false,null]},"query":"ignore me","authorization":"ignore me","stream":true}""");
        using var response = await host.PostAsync(route, input.ToJsonString(), Search);
        var body = await GatewayTests.Success(response);
        Assert.Contains("search answer", body);
        Assert.Contains("https://example.com/doc", body);
        Assert.Contains("futureSource", body);
        Assert.Contains("futureResult", body);
        Assert.Contains("X-Credits-Consumed", body);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.websearchapi.ai", "/ai-search"), (sent.Host, sent.Path));
        Assert.Equal("Bearer " + Search.Item2, sent.Headers["Authorization"]);
        Assert.False(sent.Stream);
        Assert.Equal("hello", (string?)sent.Body!["query"]);
        Assert.False((bool?)sent.Body["includeContent"]);
        Assert.True((bool?)sent.Body["includeAnswer"]);
        Assert.Null(sent.Body["stream"]);
        Assert.Null(sent.Body["authorization"]);
        Assert.True(JsonNode.DeepEquals(sent.Body["future"]!["nested"], JsonNode.Parse("[false,null]")));
    }

    [Theory]
    [InlineData(Chat, "annotations")]
    [InlineData(Messages, "web_search_result_location")]
    [InlineData(Responses, "url_citation")]
    [InlineData(Vercel, "source-url")]
    public async Task WebScraper_keeps_URL_attachments_in_order_and_returns_inline_screenshots(string route, string citationType)
    {
        await using var host = await Start(r => (r.Host, r.Path, (string?)r.Body?["url"]) switch
        {
            ("api.websearchapi.ai", "/scrape", "https://example.com/first") => FixtureHost.Json("""
                {"data":{"url":"https://example.com/first","title":"First","content":"https://assets.example.com/image.png?token=asset-token","future":[null,7]}}
                """),
            ("assets.example.com", "/image.png?token=asset-token", null) => Png(),
            ("api.websearchapi.ai", "/scrape", "https://example.com/second") => Png(),
            _ => throw new InvalidOperationException(r.Path)
        });
        var input = ScrapeRequest(route, "https://example.com/first", "https://example.com/second");
        SetOptions(input, route, "websearchapi", """{"returnFormat":"screenshot"}""");
        using var response = await host.PostAsync(route, input.ToJsonString(), Search);
        var body = await GatewayTests.Success(response);
        Assert.Contains(citationType, body);
        Assert.Contains("data:image/png;base64,AQID", body);
        Assert.DoesNotContain("asset-token", body);
        Assert.Contains("future", body);
        if (route == Vercel) Assert.Equal(2, GatewayTests.StreamParts(body).Count(p => (string?)p["type"] == "file"));
        Assert.Equal(new[] { "POST", "GET", "POST" }, host.Requests.Select(r => r.Method));
        Assert.DoesNotContain("Authorization", host.Requests.ElementAt(1).Headers.Keys);
    }

    [Fact]
    public async Task Failed_scrape_does_not_emit_partial_success_or_spend_credits_on_later_urls()
    {
        await using var host = await Start(r => (string?)r.Body!["url"] switch
        {
            "https://example.com/first" => FixtureHost.Json("""{"data":{"content":"partial scrape"}}"""),
            "https://example.com/second" => FixtureHost.Json("""{"code":429,"error":"response failed"}"""),
            _ => throw new InvalidOperationException("Unexpected later scrape call")
        });
        var input = ScrapeRequest(Responses, "https://example.com/first", "https://example.com/second", "https://example.com/third");
        input["stream"] = true;
        using var response = await host.PostAsync(Responses, input.ToJsonString(), Search);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("partial scrape", body);
        Assert.DoesNotContain("response.completed", body);
        Assert.Equal(2, host.Requests.Count);
    }

    private static JsonObject ScrapeRequest(string route, params string[] urls)
    {
        var request = GatewayTests.Request(route, ScrapeModel, route == Vercel);
        var parts = new JsonArray(urls.Select(url => (JsonNode)(route switch
        {
            Chat => new JsonObject { ["type"] = "file", ["file"] = new JsonObject { ["file_url"] = url } },
            Messages => new JsonObject { ["type"] = "document", ["source"] = new JsonObject { ["type"] = "url", ["url"] = url } },
            Vercel => new JsonObject { ["type"] = "file", ["mediaType"] = "text/html", ["url"] = url },
            _ => new JsonObject { ["type"] = "input_file", ["file_url"] = url }
        })).ToArray());
        if (route == Responses) request["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = parts });
        else request["messages"]![0]![route == Vercel ? "parts" : "content"] = parts;
        return request;
    }

    private static void SetOptions(JsonObject request, string route, string id, string json)
    {
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [id] = JsonNode.Parse(json) };
        else request[id] = JsonNode.Parse(json);
    }

    private static HttpResponseMessage Png()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return response;
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddUncensoredChat().AddWebCrawlerAPI().AddWebsearchAPI(),
            additionalHttpClients: ["uncensoredchat", "webcrawlerapi", "websearchapi", "websearchapi-assets"]);
}
