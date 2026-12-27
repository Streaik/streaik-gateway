using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.DecisionNode;
using Streaik.Providers.Veralens;

namespace Streaik.Gateway.Tests;

public sealed class DecisionNodeVeralensTests
{
    private const string DecisionModel = "decisionnode/decisionnode-flash";
    private const string VeraModel = "veralens/vera-1.0-high";
    private const string Chat = "/v1/chat/completions";
    private const string Vercel = "/api/chat";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Submit = "/api/v1/jobs/create";
    private const string Poll = "/api/v1/jobs/V1StGXR8_Z5jdHi6B/get";
    private const string Pending = """
        {"status":"success","data":{"id":"V1StGXR8_Z5jdHi6B","status":"pending","usage":{"cost":0.0021,"inputTokens":null,"outputTokens":null},"output":null}}
        """;
    private static readonly (string, string) DecisionKey = ("X-DecisionNode-Key", "decision-fixture-key");
    private static readonly (string, string) VeraKey = ("X-Veralens-Key", "veralens-fixture-key");

    [Theory]
    [InlineData("/api/decisions", "urgency")]
    [InlineData("/v1/decisions", "0")]
    public async Task SystemOne_retains_native_score_legend_model_and_booked_cost(string route, string id)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/systemone", call.Path);
            Assert.Equal("Bearer " + DecisionKey.Item2, call.Headers["Authorization"]);
            Assert.Equal("decisionnode-flash", (string?)call.Body!["model"]);
            Assert.Equal("routine", (string?)call.Body["questions"]![id]!["criteria"]![0]);
            if (route == "/api/decisions")
            {
                Assert.Equal("scan", (string?)call.Body["state"]!["photo"]);
                Assert.Equal("AQID", (string?)call.Body["assets"]!["scan"]!["data_base64"]);
                Assert.Equal("data:image/png;base64,BAUG", (string?)call.Body["images"]![0]);
                Assert.Equal("scan", (string?)call.Body["questions"]![id]!["instructions"]!["referTo"]);
            }
            else
            {
                Assert.Equal("text", (string?)call.Body["state"]![0]!["type"]);
                Assert.Equal("image_url", (string?)call.Body["state"]![1]!["type"]);
                Assert.Equal("data:image/png;base64,AQID", (string?)call.Body["state"]![1]!["image_url"]);
            }
            var response = FixtureHost.Json($$$"""
                {"model":"decisionnode-flash-0.9.1-rc1","answers":{"{{{id}}}":{"type":"score","score":2.05,"confidence":0.65,
                 "legend":{"0":"routine","1":"today","2":"urgent","3":"critical"},"probabilities":{"0":0.02,"1":0.11,"2":0.67,"3":0.20} } },
                 "usage":{"input_tokens":61,"output_tokens":0,"cost":{"usd":0.000002135,"model_usd":0.000002135,"boosters_usd":0,"free_tier":false} } }
                """);
            response.Headers.Add("x-request-id", "req_fixture");
            response.Headers.Add("x-decisionnode-image-tokens", "23");
            return response;
        });
        var body = route == "/api/decisions" ? """
            {"model":"decisionnode/decisionnode-flash","state":[{"type":"json","value":{"photo":"scan"}}],"questions":{"urgency":{"type":"score",
             "instructions":{"referTo":"scan"},"criteria":["routine","today","urgent","critical"]}},"providerOptions":{"decisionnode":{
             "assets":{"scan":{"type":"image","data_base64":"AQID"}},"images":["data:image/png;base64,BAUG"]}}}
            """ : """
            {"model":"decisionnode/decisionnode-flash","input":[{"role":"user","content":[{"type":"input_text","text":"Rate urgency"},
             {"type":"input_image","image_url":"data:image/png;base64,AQID"}]}],"questions":[{"type":"score","name":"urgency",
             "instructions":"Rate urgency","levels":[{"label":"routine"},{"label":"today"},{"label":"urgent"},{"label":"critical"}]}]}
            """;
        using var response = await host.PostAsync(route, body, DecisionKey);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        var metadata = result["providerMetadata"]!;
        Assert.Equal(0.000002135m, (decimal?)metadata["gateway"]!["cost"]);
        Assert.Equal("decisionnode-flash-0.9.1-rc1", (string?)metadata["decisionnode"]!["model"]);
        Assert.Equal("critical", (string?)metadata["decisionnode"]!["answers"]![id]!["legend"]!["3"]);
        Assert.Equal(61, (int?)metadata["decisionnode"]!["usage"]!["input_tokens"]);
        var answer = route == "/api/decisions" ? result["answers"]![id]! : result["answers"]![0]!;
        Assert.Equal(2.05, (double?)answer["score"]);
        if (route == "/v1/decisions") Assert.Equal(0.65, (double?)answer["confidence"]);
        else Assert.Equal("23", (string?)result["response"]!["headers"]!["x-decisionnode-image-tokens"]);
    }

    [Fact]
    public async Task SystemOne_preserves_native_choice_confidence_and_distinct_choice_values()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/systemone", call.Path);
            Assert.Equal("noul", (string?)call.Body!["questions"]!["1"]!["type"]);
            return FixtureHost.Json("""
                {"model":"decisionnode-flash-0.9.1-rc1","answers":{"0":{"type":"choice","choice":"1","confidence":0.99,
                "probabilities":{"0":0.0,"1":1.0}},"1":{"type":"noul","noul":0.5}},"usage":{"input_tokens":62,"output_tokens":0,"cost":{"usd":0}}}
                """);
        });
        using var response = await host.PostAsync("/v1/decisions", """
            {"model":"decisionnode/decisionnode-flash","input":"decision","questions":[{"type":"choice","instructions":"Choose one",
              "choices":[{"value":"true"},{"value":true}]},{"type":"predicate","instructions":"Is it true?"}]}
            """, DecisionKey);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.True((bool?)result["answers"]![0]!["choice"]);
        Assert.Equal("true", (string?)result["answers"]![0]!["probabilities"]![0]!["value"]);
        Assert.Equal(0.99, (double?)result["answers"]![0]!["confidence"]);
        Assert.Equal(0.5, (double?)result["answers"]![1]!["probability"]);
        Assert.Equal(0m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task DecisionNode_lists_hosted_models_and_Veralens_uses_the_static_catalog()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/models", call.Path);
            Assert.Equal("Bearer " + DecisionKey.Item2, call.Headers["Authorization"]);
            return FixtureHost.Json("""
                {"models":[{"name":"decisionnode-flash","display_name":"DecisionNode Flash","alias":"decisionnode-flash","context_tokens":65536},
                {"name":"decisionnode-flash-0.9.1-rc1","alias":"decisionnode-flash"},
                {"name":"decisionnode-flash@acme/example","fine_tuned":true},{"name":"decisionnode-edge"}]}
                """);
        });
        using var response = await host.GetAsync("/v1/models", DecisionKey, VeraKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(DecisionModel, wire);
        Assert.Contains(DecisionModel + "-0.9.1-rc1", wire);
        Assert.DoesNotContain("decisionnode-edge", wire);
        Assert.DoesNotContain("@acme", wire);
        Assert.Contains(VeraModel, wire);
        Assert.Contains("veralens/vera-1.0-low", wire);
        Assert.Single(host.Requests, call => call.Host is "api.decisionnode.com" or "veralens.ai");
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(Vercel)]
    public async Task Veralens_forwards_schema_unchanged_and_surfaces_only_settled_usage(string route)
    {
        const string schema = """
            {"type":"object","properties":{"merchant":{"$ref":"#/$defs/name"}},"required":["merchant"],"$defs":{"name":{"type":"string"}}}
            """;
        await using var host = await Start(call =>
        {
            Assert.Equal("Bearer " + VeraKey.Item2, call.Headers["Authorization"]);
            if (call.Path == Submit)
            {
                Assert.Equal("POST", call.Method);
                Assert.Equal("vera-1.0-high", (string?)call.Body!["engine"]);
                Assert.Equal("json", (string?)call.Body["target"]);
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(schema), call.Body["schema"]));
                Assert.Equal("document", (string?)call.Body["sources"]![0]!["type"]);
                Assert.Equal("data:application/pdf;base64,AQID", (string?)call.Body["sources"]![0]!["data"]);
                Assert.Equal("image", (string?)call.Body["sources"]![1]!["type"]);
                Assert.Equal("supporting context", (string?)call.Body["sources"]![2]!["data"]);
                return FixtureHost.Json(Pending, HttpStatusCode.Created);
            }
            Assert.Equal("GET", call.Method);
            Assert.Equal(Poll, call.Path);
            return FixtureHost.Json("""
                {"status":"success","data":{"id":"V1StGXR8_Z5jdHi6B","status":"completed","target":"json","model":"vera-1.0-high",
                "sources":{"images":1,"texts":1,"documents":1},"usage":{"cost":0.0031,"inputTokens":812,"outputTokens":44},
                "output":"{\"merchant\":\"Acme\"}","durationMs":2100}}
                """);
        });
        using var response = await host.PostAsync(route, Extraction(route, schema), VeraKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Acme", wire);
        Assert.Contains("0.0031", wire);
        Assert.Contains("812", wire);
        Assert.Contains("44", wire);
        Assert.Contains("V1StGXR8_Z5jdHi6B", wire);
        Assert.DoesNotContain("0.0021", wire);
        if (route == Vercel)
        {
            Assert.Contains("veralens_extract", wire);
            Assert.Contains("structuredContent", wire);
            Assert.Contains("providerExecuted", wire);
        }
        else if (route == Chat)
            Assert.Equal("{\"merchant\":\"Acme\"}", (string?)JsonNode.Parse(wire)!["choices"]![0]!["message"]!["content"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Veralens_defaults_to_Markdown_and_handles_a_refunded_failure_without_a_reason(bool failed)
    {
        var polls = 0;
        await using var host = await Start(call =>
        {
            if (call.Path == Submit)
            {
                Assert.Equal("markdown", (string?)call.Body!["target"]);
                Assert.Null(call.Body["schema"]);
                Assert.Equal("Read the invoice", (string?)call.Body["global_prompt"]);
                Assert.Equal("text", (string?)call.Body["sources"]![0]!["type"]);
                Assert.Equal("Invoice body", (string?)call.Body["sources"]![0]!["data"]);
                return FixtureHost.Json(Pending, HttpStatusCode.Created);
            }
            Assert.Equal(Poll, call.Path);
            if (!failed && Interlocked.Increment(ref polls) == 1)
            {
                var rateLimit = FixtureHost.Json("""{"status":"error","error_code":"rate_limit_exceeded"}""", HttpStatusCode.TooManyRequests);
                rateLimit.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return rateLimit;
            }
            return FixtureHost.Json(failed ? """
                {"status":"success","data":{"id":"V1StGXR8_Z5jdHi6B","status":"failed","usage":{"cost":0.0021},"output":null}}
                """ : """
                {"status":"success","data":{"id":"V1StGXR8_Z5jdHi6B","status":"completed","target":"markdown","model":"vera-1.0-high",
                "usage":{"cost":0,"inputTokens":8,"outputTokens":4},"output":"\"# Invoice\\n\\nPaid\""}}
                """);
        });
        using var response = await host.PostAsync(Chat, """
            {"model":"veralens/vera-1.0-high","messages":[{"role":"system","content":"Read the invoice"},{"role":"user","content":"Invoice body"}]}
            """, VeraKey);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("0.0021", wire);
        if (failed)
        {
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.Contains("balance hold was refunded", wire);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("# Invoice\n\nPaid", (string?)JsonNode.Parse(wire)!["choices"]![0]!["message"]!["content"]);
            Assert.Equal(2, polls);
        }
        Assert.Single(host.Requests, call => call.Path == Submit);
    }

    [Theory]
    [InlineData(true, 529, "overloaded_error")]
    [InlineData(false, 400, "insufficient_balance")]
    public async Task Upstream_status_error_code_and_retry_after_survive(bool decision, int code, string diagnostic)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(decision ? "/v1/systemone" : Submit, call.Path);
            var response = FixtureHost.Json(decision ? """{"detail":{"error_type":"overloaded_error","message":"No ready capacity."}}"""
                : """{"status":"error","error_code":"insufficient_balance","message":"Add balance."}""", (HttpStatusCode)code);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(4));
            return response;
        });
        using var result = decision ? await host.PostAsync("/api/decisions", $$"""
            {"model":"{{DecisionModel}}","state":[{"type":"text","text":"test"}],"questions":{"ready":{"type":"boolean","instructions":"Ready?"} } }
            """, DecisionKey) : await host.PostAsync(Chat, """
            {"model":"veralens/vera-1.0-high","messages":[{"role":"user","content":"Invoice"}]}
            """, VeraKey);
        Assert.Equal(code, (int)result.StatusCode);
        Assert.Equal(diagnostic, (string?)JsonNode.Parse(await result.Content.ReadAsStringAsync())!["error"]!["code"]);
        Assert.Equal(TimeSpan.FromSeconds(4), result.Headers.RetryAfter?.Delta);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Cancelling_a_Veralens_request_does_not_poll_or_resubmit()
    {
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(call =>
        {
            Assert.Equal(Submit, call.Path);
            submitted.SetResult();
            return FixtureHost.Json(Pending, HttpStatusCode.Created);
        });
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat) { Content = new StringContent("""
            {"model":"veralens/vera-1.0-high","messages":[{"role":"user","content":"Invoice"}]}
            """, Encoding.UTF8, "application/json") };
        request.Headers.Add(VeraKey.Item1, VeraKey.Item2);
        var pending = host.Client.SendAsync(request, ct.Token);
        await submitted.Task.WaitAsync(ct.Token);
        await ct.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var _ = await pending; });
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Expiring_the_Veralens_polling_budget_returns_gateway_timeout_without_booking_the_hold()
    {
        var clock = new JobClock();
        await using var host = await Start(call =>
        {
            Assert.Equal(Submit, call.Path);
            return FixtureHost.Json(Pending, HttpStatusCode.Created);
        }, clock);
        var pending = host.PostAsync(Chat, """
            {"model":"veralens/vera-1.0-high","messages":[{"role":"user","content":"Invoice"}]}
            """, VeraKey);
        await clock.PollScheduled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Expire!();
        using var result = await pending;
        Assert.Equal(HttpStatusCode.GatewayTimeout, result.StatusCode);
        var error = await result.Content.ReadAsStringAsync();
        Assert.Contains("did not finish within the request budget", error);
        Assert.DoesNotContain("0.0021", error);
        Assert.Single(host.Requests);
    }

    private static string Extraction(string route, string schema)
    {
        const string pdf = "data:application/pdf;base64,AQID";
        const string image = "data:image/png;base64,BAUG";
        return route switch
        {
            Chat => $$$"""
                {"model":"{{{VeraModel}}}","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"one.pdf","file_data":"{{{pdf}}}"}},
                 {"type":"image_url","image_url":{"url":"{{{image}}}"}},{"type":"text","text":"supporting context"}]}],
                 "response_format":{"type":"json_schema","json_schema":{"name":"invoice","schema":{{{schema}}} } } }
                """,
            Responses => $$$"""
                {"model":"{{{VeraModel}}}","input":[{"role":"user","content":[{"type":"input_file","filename":"one.pdf","file_data":"{{{pdf}}}"},
                 {"type":"input_image","image_url":"{{{image}}}"},{"type":"input_text","text":"supporting context"}]}],
                 "text":{"format":{"type":"json_schema","name":"invoice","schema":{{{schema}}} } } }
                """,
            Messages => $$$"""
                {"model":"{{{VeraModel}}}","max_tokens":100,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"base64","media_type":"application/pdf","data":"AQID"}},
                 {"type":"image","source":{"type":"base64","media_type":"image/png","data":"BAUG"}},{"type":"text","text":"supporting context"}]}],
                 "output_config":{"format":{"type":"json_schema","schema":{{{schema}}} } } }
                """,
            _ => $$$"""
                {"model":"{{{VeraModel}}}","messages":[{"id":"latest","role":"user","parts":[{"type":"file","filename":"one.pdf","mediaType":"application/pdf","url":"{{{pdf}}}"},
                 {"type":"file","mediaType":"image/png","url":"{{{image}}}"},{"type":"text","text":"supporting context"}]}],
                 "response_format":{"type":"json_schema","name":"invoice","schema":{{{schema}}} } }
                """
        };
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream, TimeProvider? clock = null)
        => FixtureHost.StartAsync(upstream, services =>
        {
            if (clock is not null) services.AddSingleton(clock);
            services.AddDecisionNode().AddVeralens();
        }, additionalHttpClients: ["decisionnode", "veralens"]);

    private sealed class JobClock : TimeProvider
    {
        public TaskCompletionSource PollScheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? Expire { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromMinutes(5)) Expire = () => callback(state);
            else PollScheduled.TrySetResult();
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
    }
}
