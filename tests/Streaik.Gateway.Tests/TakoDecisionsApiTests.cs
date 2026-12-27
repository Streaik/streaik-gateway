using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.DecisionsAPI;
using Streaik.Providers.Tako;

namespace Streaik.Gateway.Tests;

public sealed class TakoDecisionsApiTests
{
    private const string Responses = "/v1/responses";
    private const string Chat = "/api/chat";
    private const string SdkDecision = "/api/decisions";
    private const string NativeDecision = "/v1/decisions";
    private static readonly (string, string) TakoKey = ("X-Tako-Key", "tako-fixture-secret");
    private static readonly (string, string) DecisionKey = ("X-DecisionsApi-Key", "decisions-fixture-secret");
    private static readonly (string, string) LegacyKey = ("X-DecisionApi-Key", "legacy-fixture-secret");
    private const string DecisionResult = """
        {"code":0,"message":"ok","data":{"requestId":"req_decision","creditsUsed":7,"historySaved":true,"result":{
        "model":"baseten/joey-1","answers":{"flag":{"type":"noul","noul":0.01},
        "route":{"type":"choice","choice":"option-0","probabilities":{"option-0":0.88,"option-1":0.12},"confidence":0.81},
        "priority":{"type":"score","score":1.05,"legend":{"0":"Low","1":"Medium","2":"High"},"probabilities":{"0":0,"1":0.95,"2":0.05},"confidence":0.92}},
        "usage":{"input_tokens":11,"output_tokens":2},"elapsedMs":250}}}
        """;

    [Fact]
    public async Task Discovery_uses_the_verified_catalog_and_isolates_credentials()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Static discovery must not call an upstream."));
        using var models = await host.GetAsync("/v1/models", TakoKey, DecisionKey);
        var data = JsonNode.Parse(await GatewayTests.Success(models))!["data"]!.AsArray();
        var ids = data.Select(item => (string)item!["id"]!).ToArray();
        Assert.Equal(new[] { "tako/answer", "tako/contents", "tako/search" }, ids.Where(id => id.StartsWith("tako/", StringComparison.Ordinal)).Order());
        Assert.Equal(47, ids.Count(id => id.StartsWith("decisionsapi/", StringComparison.Ordinal)));
        Assert.Contains("decisionsapi/baseten/joey-1", ids);
        Assert.Contains("decisionsapi/morph/reflex", ids);
        Assert.Contains("decisionsapi/scaledown/classify-1", ids);
        Assert.Contains("decisionsapi/convaiinnovations/laya", ids);
        Assert.Contains("decisionsapi/convaiinnovations/laya-free", ids);
        Assert.DoesNotContain("decisionsapi/meta/muse-wonder", ids);
        Assert.DoesNotContain("decisionsapi/cloudflare/clairic", ids);
        Assert.DoesNotContain("decisionsapi/perplexity/pplx-decider-v1-27b", ids);
        Assert.DoesNotContain(ids, id => id.StartsWith("decisionapi/", StringComparison.Ordinal));
        using var legacyModels = await host.GetAsync("/v1/models", LegacyKey);
        Assert.Empty(JsonNode.Parse(await GatewayTests.Success(legacyModels))!["data"]!.AsArray());

        const string body = """
            {"model":"decisionsapi/typesafe/jev-1.13","state":[{"type":"text","text":"Evidence"}],"questions":{"flag":{"type":"boolean","instructions":"Flag?"}}}
            """;
        using var wrong = await host.PostAsync(SdkDecision, body, LegacyKey);
        Assert.False(wrong.IsSuccessStatusCode);
        using var removed = await host.PostAsync(SdkDecision, body.Replace("decisionsapi/", "decisionapi/", StringComparison.Ordinal), DecisionKey, LegacyKey);
        Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(SdkDecision)]
    [InlineData(NativeDecision)]
    public async Task Decisions_translate_all_three_questions_images_and_actual_credits(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("POST", "decisions-api.dev", "/v1/systemone"), (request.Method, request.Host, request.Path));
            Assert.Equal("Bearer " + DecisionKey.Item2, request.Headers["Authorization"]);
            Assert.Equal("logical-123", request.Headers["Idempotency-Key"]);
            Assert.Equal("baseten/joey-1", (string?)request.Body!["model"]);
            Assert.Equal("noul", (string?)request.Body["questions"]!["flag"]!["type"]);
            Assert.Equal(3, request.Body["questions"]!["priority"]!["criteria"]!.AsArray().Count);
            Assert.Equal("text", (string?)request.Body["state"]![0]!["type"]);
            Assert.Equal("image_url", (string?)request.Body["state"]![1]!["type"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)request.Body["state"]![1]!["image_url"]!["url"]);
            Assert.DoesNotContain(LegacyKey.Item2, request.Headers.Values);
            return FixtureHost.Json(DecisionResult);
        });
        var body = route == SdkDecision ? """
            {"model":"decisionsapi/baseten/joey-1","state":[{"type":"text","text":"Evidence"},
            {"type":"file","mediaType":"image/png","data":{"type":"data","data":"AQID"}}],"questions":{
            "flag":{"type":"boolean","instructions":"Flag?"},"route":{"type":"choice","instructions":"Route?","criteria":{"option-0":"Billing","option-1":"Other"}},
            "priority":{"type":"score","instructions":"Priority?","criteria":["Low","Medium","High"]}}}
            """ : """
            {"model":"decisionsapi/baseten/joey-1","input":[{"role":"user","content":[{"type":"input_text","text":"Evidence"},
            {"type":"input_image","image_url":"data:image/png;base64,AQID"}]}],"questions":[{"name":"flag","type":"predicate","instructions":"Flag?"},
            {"name":"route","type":"choice","instructions":"Route?","choices":[{"value":true,"description":"Billing"},{"value":"true","description":"Other"}]},
            {"name":"priority","type":"score","instructions":"Priority?","levels":[{"label":"Low"},{"label":"Medium"},{"label":"High"}]}]}
            """;
        using var response = await host.PostAsync(route, body, DecisionKey, LegacyKey, ("Idempotency-Key", "logical-123"));
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(0.0007m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(7, (int?)result["providerMetadata"]!["decisionsapi"]!["data"]!["creditsUsed"]);
        Assert.Equal(11, (int?)result["usage"]![route == SdkDecision ? "inputTokens" : "input_tokens"]);
        var answers = result["answers"]!;
        Assert.Equal(0.01, (double?)(route == SdkDecision ? answers["flag"] : answers[0])!["probability"]);
        Assert.Equal(1.05, (double?)(route == SdkDecision ? answers["priority"] : answers[2])!["score"]);
        if (route == NativeDecision)
        {
            Assert.True((bool?)answers[1]!["choice"]);
            Assert.Equal(0.81, (double?)answers[1]!["confidence"]);
            Assert.Equal(0.92, (double?)answers[2]!["confidence"]);
        }
        else Assert.Equal("req_decision", (string?)result["response"]!["id"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Decisions_validate_model_limits_and_forward_retry_after_without_retrying()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("morph/reflex", (string?)request.Body!["model"]);
            Assert.Equal("https://example.com/image.png", (string?)request.Body["images"]![0]!["url"]);
            Assert.Matches("^[a-f0-9]{32}$", request.Headers["Idempotency-Key"]);
            var response = FixtureHost.Json("""{"code":429,"message":"Wait"}""", HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", "7");
            return response;
        });
        var payload = JsonNode.Parse("""
            {"model":"decisionsapi/scaledown/classify-1","state":[{"type":"json","value":{"case":"test"}}],"questions":{"flag":{"type":"boolean","instructions":"Flag?"}},
            "providerOptions":{"decisionsapi":{"images":[{"url":"https://example.com/image.png"}]}}}
            """)!;
        using var unsupported = await host.PostAsync(SdkDecision, payload.ToJsonString(), DecisionKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        payload["model"] = "decisionsapi/morph/reflex";
        using var malformed = await host.PostAsync(SdkDecision, payload.ToJsonString(), DecisionKey, ("Idempotency-Key", "invalid"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var limited = await host.PostAsync(SdkDecision, payload.ToJsonString(), DecisionKey);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), limited.Headers.RetryAfter?.Delta);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Chat, true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/chat/completions", true)]
    public async Task Tako_search_preserves_results_and_reported_cost_on_existing_routes(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("POST", "tako.com", "/api/v3/search"), (request.Method, request.Host, request.Path));
            Assert.Equal(TakoKey.Item2, request.Headers["X-API-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.False((bool?)request.Body!["sources"]!["data"]!["variable_cost"]);
            Assert.NotNull(request.Body["sources"]!["web"]);
            return FixtureHost.Json("""
                {"request_id":"req_search","cards":[{"title":"Market data","webpage_url":"https://tako.com/card/test","placeholder":{"reason":"not_served","withheld_source":"Variable source"}}],
                 "web_results":[{"title":"Source","url":"https://example.com/source","snippet":"Excerpt"}],"usage":{"total_cost_usd":0.004,"compute":{"cost_usd":0.004}}}
                """);
        });
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "tako/search", stream).ToJsonString(), TakoKey, DecisionKey);
        var body = await GatewayTests.Success(response);
        Assert.Contains("0.004", body);
        Assert.Contains("https://example.com/source", body);
        Assert.Contains("Variable source", body);
        Assert.DoesNotContain(TakoKey.Item2, body);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Tako_answer_preserves_structured_output_failure_and_web_only_settings()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/answer", request.Path);
            Assert.Null(request.Body!["sources"]!["data"]);
            Assert.Equal(2, (int?)request.Body["sources"]!["web"]!["count"]);
            Assert.Equal("object", (string?)request.Body["output_schema"]!["type"]);
            return FixtureHost.Json("""
                {"request_id":"req_answer","answer":"The grounded answer.","structured_output_error":{"code":"validation_failed","message":"Missing evidence"}}
                """);
        });
        var payload = JsonNode.Parse("""
            {"model":"tako/answer","input":"Question","tako":{"sources":{"web":{"count":2}}},
             "text":{"format":{"type":"json_schema","name":"result","schema":{"type":"object"}}}}
            """)!;
        using var response = await host.PostAsync(Responses, payload.ToJsonString(), TakoKey);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("The grounded answer.", (string?)body["output"]![0]!["content"]![0]!["text"]);
        Assert.Equal("validation_failed", (string?)body["providerMetadata"]!["tako"]!["structured_output_error"]!["code"]);
        Assert.Null(body["metadata"]?["gateway"]);
        payload["tako"]!["effort"] = "instant";
        using var invalid = await host.PostAsync(Responses, payload.ToJsonString(), TakoKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Tako_contents_allows_web_extraction_and_unbilled_card_quotes_but_requires_paid_card_opt_in()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/contents", request.Path);
            Assert.Null(request.Body!["variable_cost"]);
            Assert.Equal("inline", (string?)request.Body["mode"]);
            if ((bool?)request.Body["quote_only"] == true)
                return FixtureHost.Json("""
                    {"request_id":"quote","contents":[{"source_url":"https://tako.com/card/test","delivery":"quote","cost":0.5}],"usage":{"total_cost_usd":0.5}}
                    """);
            return FixtureHost.Json("""
                {"request_id":"export","contents":[{"source_url":"https://example.com/page","delivery":"inline","data":"Extracted text","cost":0.01}],"usage":{"total_cost_usd":0.01}}
                """);
        });
        var payload = JsonNode.Parse("""{"model":"tako/contents","input":"https://tako.com./card/test","tako":{}}""")!;
        using var blocked = await host.PostAsync(Responses, payload.ToJsonString(), TakoKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        Assert.Empty(host.Requests);
        payload["tako"]!["quote_only"] = true;
        using var quote = await host.PostAsync(Responses, payload.ToJsonString(), TakoKey);
        var quoteBody = JsonNode.Parse(await GatewayTests.Success(quote))!;
        Assert.Equal(0.5m, (decimal?)quoteBody["providerMetadata"]!["tako"]!["contents"]![0]!["cost"]);
        Assert.Null(quoteBody["metadata"]?["gateway"]);
        payload["tako"]!["quote_only"] = false;
        payload["tako"]!["variable_cost"] = true;
        using var paid = await host.PostAsync(Responses, payload.ToJsonString(), TakoKey);
        Assert.Contains("Extracted text", await GatewayTests.Success(paid));
        payload["tako"]!.AsObject().Clear();
        payload["input"] = "https://example.com/page";
        using var web = await host.PostAsync(Responses, payload.ToJsonString(), TakoKey);
        var webBody = JsonNode.Parse(await GatewayTests.Success(web))!;
        Assert.Equal(0.01m, (decimal?)webBody["metadata"]?["gateway"]?["cost"]);
        Assert.Equal(3, host.Requests.Count);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, services => services.AddTako().AddDecisionsApi(),
            additionalHttpClients: ["tako", "decisionsapi"]);
}
