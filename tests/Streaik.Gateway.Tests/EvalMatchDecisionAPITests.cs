using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.DecisionAPI;
using Streaik.Providers.EvalMatch;
using Streaik.Telemetry;

namespace Streaik.Gateway.Tests;

public sealed class EvalMatchDecisionAPITests
{
    private static readonly (string, string) EvalKey = ("X-Evalmatch-Key", "eval-fixture-key");
    private static readonly (string, string) DecisionKey = ("X-Decisionapi-Key", "decision-fixture-key");
    private const string Leaderboard = """
        {"leaderboard":[{"id":"local/cpu","mode":"local","byok_required":false},
        {"id":"hosted/vision","name":"Vision (Unverified)","mode":"hosted","byok_required":false,"cases_run":0},
        {"id":"evalmatch/auto","mode":"router","byok_required":false},
        {"id":"local/cpu","mode":"local","byok_required":false},
        {"id":"bare/byok","mode":"byok","byok_required":false},
        {"id":"hosted/blocked","mode":"hosted","byok_required":true},
        {"id":"hosted/unknown","mode":"hosted"}]}
        """;
    private const string Parse = "/v1/parse", Chat = "/v1/chat/completions", Api = "/api/decisions", V1 = "/v1/decisions";
    private const string Document = """
        {"model":"evalmatch/local/cpu","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"one.pdf","file_data":"https://example.test/one.pdf"}},{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}]}
        """;

    [Fact]
    public async Task Discovery_is_public_live_and_does_not_expose_byok_or_benchmark_based_filters()
    {
        var fetches = 0;
        await using var host = await Start(call =>
        {
            Assert.Equal(("GET", "evalmatch.com", "/api/leaderboard.json"), (call.Method, call.Host, call.Path));
            Assert.False(call.Headers.ContainsKey("Authorization"));
            return FixtureHost.Json(++fetches == 1 ? Leaderboard : Leaderboard.Replace("hosted/vision", "hosted/next"));
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Equal(new[] { "evalmatch/local/cpu", "evalmatch/hosted/vision", "evalmatch/evalmatch/auto" }, (await Models(anonymous)).Keys);
        using var both = await host.GetAsync("/v1/models", DecisionKey, EvalKey);
        var models = await Models(both);
        Assert.DoesNotContain("evalmatch/hosted/vision", models.Keys);
        Assert.Equal("Vision (Unverified)", (string?)models["evalmatch/hosted/next"]!["name"]);
        Assert.Equal(new[] { "jaredpalmer/kev-4b", "laya-auto", "laya-english", "laya-multilingual", "liquid/d1", "respan/span-01", "respan/span-01-lite",
            "togethercomputer/tev1-4b-experimental", "typesafe/jev-1.13", "upstage/solar-decide" },
            models.Where(item => item.Key.StartsWith("decisionapi/") && (string?)item.Value!["type"] == "decision").Select(item => item.Key[12..]).Order(StringComparer.Ordinal));
        Assert.Equal(8192, (int?)models["decisionapi/jaredpalmer/kev-4b"]!["context_window"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Ocr_accepts_link_and_inline_image_preserves_receipts_and_sums_reported_cost(bool hasKey, bool stream)
    {
        var posts = 0;
        await using var host = await Start(call =>
        {
            if (call.Method == "GET") return FixtureHost.Json(Leaderboard);
            Assert.Equal(("evalmatch.com", Parse), (call.Host, call.Path));
            Assert.Equal(hasKey ? "Bearer " + EvalKey.Item2 : null, call.Headers.GetValueOrDefault("Authorization"));
            Assert.Equal("local/cpu", (string?)call.Body!["model"]);
            if (++posts == 1)
            {
                Assert.Equal("https://example.test/one.pdf", (string?)call.Body["pdf_url"]);
                Assert.Null(call.Body["pdf_base64"]);
                return FixtureHost.Json("""{"run_id":"em_a","preset":"parse_markdown","cleared":true,"cleared_by":"local/cpu","output":{"markdown":"# heading","text":"raw text"},"usage":{"input_tokens":3,"output_tokens":2},"total_charged_usd":0,"future":[null,9]}""");
            }
            Assert.Equal("AQID", (string?)call.Body["pdf_base64"]);
            Assert.Null(call.Body["pdf_url"]);
            return FixtureHost.Json("""{"run_id":"em_b","cleared":true,"cleared_by":"local/cpu","output":{"text":"scan text"},"usage":{"input_tokens":5,"output_tokens":1},"total_charged_usd":0.0025}""");
        });
        var body = Document.Insert(1, stream ? "\"stream\":true," : "");
        using var response = await host.PostAsync(Chat, body, hasKey ? [EvalKey, DecisionKey] : [DecisionKey]);
        var result = await GatewayTests.Success(response);
        foreach (var value in new[] { "# heading", "scan text", "em_a", "em_b", "0.0025", "\"prompt_tokens\":8" }) Assert.Contains(value, result);
        Assert.DoesNotContain(EvalKey.Item2, result);
        Assert.Equal(2, posts);
    }

    [Theory]
    [InlineData("/api/chat", """{"model":"evalmatch/local/cpu","messages":[{"id":"one","role":"user","parts":[{"type":"file","mediaType":"application/pdf","url":"data:application/pdf;base64,AQID"}]}]}""")]
    [InlineData("/v1/responses", """{"model":"evalmatch/local/cpu","input":[{"role":"user","content":[{"type":"input_file","filename":"one.pdf","file_data":"data:application/pdf;base64,AQID"}]}]}""")]
    [InlineData("/v1/messages", """{"model":"evalmatch/local/cpu","max_tokens":100,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"base64","media_type":"application/pdf","data":"AQID"}}]}]}""")]
    public async Task Ocr_bridges_documents_and_records_cost_without_fabricated_token_counts(string route, string payload)
    {
        var writer = new ReceiptWriter();
        await using var host = await FixtureHost.StartAsync(call =>
        {
            if (call.Method == "GET") return FixtureHost.Json(Leaderboard);
            Assert.Equal(Parse, call.Path);
            Assert.Equal("AQID", (string?)call.Body!["pdf_base64"]);
            return FixtureHost.Json("""{"run_id":"em_client","cleared":true,"cleared_by":"local/cpu","output":{"markdown":"# OCR sample"},"total_charged_usd":0}""");
        }, services => services.AddEvalMatch().AddSingleton<IUsageWriter>(writer).AddSingleton<IUsageUserIdResolver, ReceiptUser>().AddSingleton<UsageRecorder>(),
            additionalHttpClients: ["evalmatch"], configureApp: app => app.Use((context, next) =>
            {
                context.User = new(new ClaimsIdentity([], "fixture"));
                return next(context);
            }));
        using var response = await host.PostAsync(route, payload);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("# OCR sample", wire);
        Assert.Contains("em_client", wire);
        Assert.Contains("\"cost\":0", wire);
        if (route == "/api/chat") Assert.Contains("evalmatch_parse", wire);
        var row = await writer.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(route, row.Endpoint);
        Assert.Equal("evalmatch", row.Provider);
        Assert.Equal(0m, row.Cost);
        Assert.Null(row.InputTokens);
        Assert.Null(row.OutputTokens);
    }

    [Theory]
    [InlineData("local/cpu", true, HttpStatusCode.BadGateway)]
    [InlineData("evalmatch/auto", true, HttpStatusCode.OK)]
    [InlineData("evalmatch/auto", false, HttpStatusCode.UnprocessableEntity)]
    public async Task Ocr_rejects_uncleared_documents_and_pinned_fallback_without_polling(string model, bool cleared, HttpStatusCode status)
    {
        await using var host = await Start(call => call.Method == "GET" ? FixtureHost.Json(Leaderboard) : FixtureHost.Json(cleared
            ? """{"run_id":"em_a","cleared":true,"cleared_by":"hosted/vision","output":{"text":"scan text"}}"""
            : """{"run_id":"em_a","cleared":false,"cleared_by":"none","output":null}"""));
        var document = JsonNode.Parse(Document)!;
        document["model"] = "evalmatch/" + model;
        document["messages"]![0]!["content"]!.AsArray().RemoveAt(1);
        using var response = await host.PostAsync(Chat, document.ToJsonString());
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(new[] { "/api/leaderboard.json", Parse }, host.Requests.Select(call => call.Path));
        if (status == HttpStatusCode.OK) Assert.DoesNotContain("\"cost\"", await GatewayTests.Success(response));
        var options = JsonNode.Parse(Document)!;
        options["messages"]![0]!["content"] = "No file";
        using var invalid = await host.PostAsync(Chat, options.ToJsonString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(Api)]
    [InlineData(V1)]
    public async Task Decisions_translate_choices_scores_and_noul_and_preserve_usage_routing_and_charged_credits(string route)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(("POST", "decisionapi.org", "/v1/systemone"), (call.Method, call.Host, call.Path));
            Assert.Equal("Bearer " + DecisionKey.Item2, call.Headers["Authorization"]);
            Assert.Equal("logical-123", call.Headers["Idempotency-Key"]);
            Assert.Equal("laya-auto", (string?)call.Body!["model"]);
            Assert.Equal("Evidence", (string?)call.Body["state"]);
            Assert.Equal("noul", (string?)call.Body["questions"]!["flag"]!["type"]);
            var choices = call.Body["questions"]!["route"]!["criteria"]!.AsObject().Select(pair => pair.Key).ToArray();
            return FixtureHost.Json($$$$$"""
                {"code":0,"message":"ok","data":{"requestId":"req_native","historySaved":true,"creditsUsed":7,"result":{
                "model":"laya-auto","routing":{"model":"laya-english"},"answers":{
                "flag":{"type":"noul","noul":0.18},"route":{"type":"choice","choice":"{{{{{choices[0]}}}}}","probabilities":{"{{{{{choices[0]}}}}}":0.8,"{{{{{choices[1]}}}}}":0.2}},
                "score":{"type":"score","score":1.8,"probabilities":{"0":0.02,"1":0.16,"2":0.82}}},"usage":{"input_tokens":11,"output_tokens":2,"future":9}}}}
                """);
        });
        var payload = route == Api ? """
            {"model":"decisionapi/laya-auto","state":[{"type":"text","text":"Evidence"}],"questions":{
            "flag":{"type":"boolean","instructions":"Flag?"},"route":{"type":"choice","instructions":"Route?","criteria":{"yes":"yes","no":"no"}},
            "score":{"type":"score","instructions":"Score?","criteria":["Low","Medium","High"]}}}
            """ : """
            {"model":"decisionapi/laya-auto","input":"Evidence","questions":[{"type":"predicate","name":"flag","instructions":"Flag?"},
            {"type":"choice","name":"route","instructions":"Route?","choices":[{"value":true,"description":"Yes"},{"value":"true","description":"Other"}]},
            {"type":"score","name":"score","instructions":"Score?","levels":[{"label":"Low"},{"label":"Medium"},{"label":"High"}]}]}
            """;
        using var response = await host.PostAsync(route, payload, DecisionKey, EvalKey, ("Idempotency-Key", "logical-123"));
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(0.0007m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal("laya-english", (string?)result["providerMetadata"]!["decisionapi"]!["data"]!["result"]!["routing"]!["model"]);
        Assert.Equal(11, (int?)result["usage"]![route == Api ? "inputTokens" : "input_tokens"]);
        if (route == V1) Assert.True((bool?)result["answers"]![1]!["choice"]);
        else Assert.Equal("req_native", (string?)result["response"]!["id"]);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.OK, HttpStatusCode.BadGateway)]
    public async Task Decision_errors_preserve_message_code_and_retry_after_without_retrying(HttpStatusCode upstream, HttpStatusCode expected)
    {
        await using var host = await Start(call =>
        {
            Assert.Matches("^[a-f0-9]{32}$", call.Headers["Idempotency-Key"]);
            var response = FixtureHost.Json("""{"code":-1,"message":"Try later"}""", upstream);
            response.Headers.TryAddWithoutValidation("Retry-After", "7");
            return response;
        });
        using var error = await host.PostAsync(Api, """
            {"model":"decisionapi/jev-latest","state":[{"type":"text","text":"Evidence"}],"questions":{"flag":{"type":"boolean","instructions":"Flag?"}}}
            """, DecisionKey);
        Assert.Equal(expected, error.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), error.Headers.RetryAfter?.Delta);
        var body = await error.Content.ReadAsStringAsync();
        Assert.Contains("Try later", body);
        Assert.Contains("-1", body);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Span_and_Tev_limits_and_serialized_size_are_enforced_before_network()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("respan/span-01-lite", (string?)call.Body!["model"]);
            Assert.Equal("tool", (string?)call.Body["state"]!["input"]![0]!["role"]);
            return FixtureHost.Json("""{"code":0,"data":{"creditsUsed":1,"result":{"model":"respan/span-01-lite","answers":{"pass":{"type":"noul","noul":0.95}}}}}""");
        });
        var span = JsonNode.Parse("""
            {"model":"decisionapi/respan/span-01-lite","state":[{"type":"json","value":{"input":[{"role":"tool","content":"Tool output"}],"output":{"role":"assistant","content":"Response"}}}],
             "questions":{"pass":{"type":"boolean","instructions":"Good?"}}}
            """)!;
        using var success = await host.PostAsync(Api, span.ToJsonString(), DecisionKey);
        Assert.Contains("0.0001", await GatewayTests.Success(success));
        span["state"]![0]!["value"]!["output"]!["role"] = "user";
        using var invalidSpan = await host.PostAsync(Api, span.ToJsonString(), DecisionKey);
        Assert.Equal(HttpStatusCode.BadRequest, invalidSpan.StatusCode);
        var tev = JsonNode.Parse("""
            {"model":"decisionapi/togethercomputer/tev1-4b-experimental","state":[{"type":"text","text":"Evidence"}],"questions":{"route":{"type":"choice","instructions":"Route?","criteria":{}}}}
            """)!;
        var criteria = tev["questions"]!["route"]!["criteria"]!.AsObject();
        for (var i = 0; i < 21; i++) criteria[$"option-{i}"] = "Option";
        using var invalidTev = await host.PostAsync(Api, tev.ToJsonString(), DecisionKey);
        Assert.Equal(HttpStatusCode.BadRequest, invalidTev.StatusCode);
        criteria.Remove("option-20");
        tev["state"]![0]!["text"] = new string('a', 32768);
        using var tooLarge = await host.PostAsync(Api, tev.ToJsonString(), DecisionKey);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Single(host.Requests);
    }

    private static async Task<Dictionary<string, JsonNode?>> Models(HttpResponseMessage response) =>
        JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond) => FixtureHost.StartAsync(respond,
        services => services.AddEvalMatch().AddDecisionAPI(), configureHost: host => host.Configuration["Providers:evalmatch:AllowKeylessModelListing"] = "true",
        additionalHttpClients: ["evalmatch", "decisionapi"]);

    private sealed class ReceiptUser : IUsageUserIdResolver
    {
        public string? Resolve(ClaimsPrincipal? principal) => "fixture-user";
    }

    private sealed class ReceiptWriter : IUsageWriter
    {
        internal TaskCompletionSource<UsageRecord> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WriteAsync(UsageRecord record, CancellationToken ct)
        {
            First.TrySetResult(record);
            return Task.CompletedTask;
        }
    }
}
