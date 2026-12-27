using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Providers.SystemOne;
using Streaik.Providers.SystemOneModels;

namespace Streaik.Gateway.Tests;

public sealed class SystemOneDecisionTests
{
    private const string Sdk = "/api/decisions";
    private const string OpenAI = "/v1/decisions";
    private static readonly (string, string) SystemKey = ("X-systemone-Key", "so_live_test_key");
    private static readonly (string, string) ModelsKey = ("X-systemonemodels-Key", "s1_pat_test_key");

    [Fact]
    public async Task Discovery_uses_the_two_public_catalogs_and_current_callable_ids()
    {
        var refresh = 0;
        await using var host = await Start(call =>
        {
            Assert.Equal("GET", call.Method);
            Assert.False(call.Headers.ContainsKey("Authorization"));
            return (call.Host, call.Path) switch
            {
                ("system-one.dev", "/v1/models") => FixtureHost.Json($$$"""
                    {"models":[{"id":"not-the-name","name":"Native/One-{{{++refresh}}}","displayName":"Caption","description":"Description",
                                "capabilities":{"inputs":["text","image"],"questions":["choice","score","noul"]}},
                               {"name":"extraction-only","capabilities":{"fields":["text"]}}]}
                    """),
                ("api.systemonemodels.ai", "/v1/systemone/models") => FixtureHost.Json("""
                    {"object":"list","data":[{"id":"org/Ready","state":"ready","summary":"Served"},
                                             {"id":"org/Cold","state":"available"},{"id":"org/Down","state":"offline"}]}
                    """),
                _ => throw new InvalidOperationException($"Unexpected discovery request: {call.Path}")
            };
        });
        foreach (var generation in new[] { 1, 2 })
        {
            using var response = await host.GetAsync("/v1/models", SystemKey, ModelsKey);
            var data = (await Read(response))["data"]!.AsArray();
            Assert.Equal(3, data.Count);
            Assert.All(data, model => Assert.Equal("decision", (string?)model!["type"]));
            Assert.Contains(data, model => (string?)model!["id"] == $"systemone/Native/One-{generation}" && (string?)model["name"] == "Caption");
            Assert.Contains(data, model => (string?)model!["id"] == "systemonemodels/org/Ready" && (string?)model["description"] == "Served");
            Assert.Contains(data, model => (string?)model!["id"] == "systemonemodels/org/Cold");
        }
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public void Configuration_credentials_use_separate_provider_keys()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SYSTEM_ONE_API_KEY"] = SystemKey.Item2,
            ["SYSTEMONE_API_KEY"] = ModelsKey.Item2
        }).Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(settings).AddSystemOne().AddSystemOneModels();
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var credentials = scope.ServiceProvider.GetRequiredService<IProviderCredentials>();
        Assert.Equal(SystemKey.Item2, credentials.GetApiKey("systemone"));
        Assert.Equal(ModelsKey.Item2, credentials.GetApiKey("systemonemodels"));
        settings["SYSTEM_ONE_API_KEY"] = null;
        Assert.Null(credentials.GetApiKey("systemone"));
    }

    [Theory]
    [InlineData(Sdk)]
    [InlineData(OpenAI)]
    public async Task System_One_passes_inline_images_and_native_answers_without_turning_credits_into_dollars(string route)
    {
        var sdk = route == Sdk;
        var choice = sdk ? "bill" : "option-1";
        var other = sdk ? "ship" : "option-0";
        await using var host = await Start(call =>
        {
            Assert.Equal(("system-one.dev", "/v1/systemone", "POST"), (call.Host, call.Path, call.Method));
            Assert.Equal("Bearer " + SystemKey.Item2, call.Headers["Authorization"]);
            Assert.Equal("operation-123", call.Headers["Idempotency-Key"]);
            var body = call.Body!;
            Assert.Equal("typesafe/Case-Sensitive", (string?)body["model"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)body["images"]![0]);
            Assert.Equal("image/webp", (string?)body["images"]![1]!["mediaType"]);
            var questions = body["questions"]!;
            Assert.Equal("choice", (string?)questions["1.team"]!["type"]);
            Assert.Equal("score", (string?)questions["urgency"]!["type"]);
            Assert.Equal("noul", (string?)questions["duplicate"]!["type"]);
            if (sdk)
            {
                Assert.Equal(9007199254740993L, (long?)body["state"]!["order"]);
                Assert.Equal("group", (string?)questions["1.team"]!["instructions"]!["selector"]);
                Assert.Null(questions["1.team"]!["criteria"]!["ship"]);
                Assert.Equal("again", (string?)questions["duplicate"]!["criteria"]!["true"]!["example"]);
            }
            else Assert.Equal("Review", (string?)body["state"]![0]!["content"]);
            var result = FixtureHost.Json($$$"""
                {"model":"served-revision","id":"model-data-not-request-id","billing":{"usd":99},
                 "answers":{"1.team":{"type":"choice","choice":"{{{choice}}}","probabilities":{"{{{choice}}}":0.8,"{{{other}}}":0.2},"confidence":0.6},
                            "urgency":{"type":"score","score":0.73,"probabilities":{"0":0.27,"1":0.73},"confidence":0.3,"legend":{"0":"Normal","1":"Urgent"}},
                            "duplicate":{"type":"noul","noul":0.8157}},
                 "usage":{"input_tokens":9,"output_tokens":null,"future_meter":5}}
                """);
            result.Headers.Add("X-Request-Id", "req_hosted");
            result.Headers.Add("X-System-One-Credits", "0");
            result.Headers.Add("X-Idempotency-Replayed", "true");
            result.Headers.Add("X-Upstream-Request-Id", "upstream-123");
            result.Headers.Add("X-Private-Value", "should_not_forward");
            return result;
        });
        var body = sdk ? """
            {"model":"systemone/typesafe/Case-Sensitive","headers":{"Idempotency-Key":"operation-123"},
             "state":[{"type":"json","value":{"order":9007199254740993}},{"type":"file","mediaType":"image/png","data":{"type":"data","data":"AQID"}}],
             "providerOptions":{"systemone":{"images":[{"mediaType":"image/webp","base64":"BAUG"}]}},
             "questions":{"1.team":{"type":"choice","instructions":{"selector":"group"},"criteria":{"bill":{"description":"Billing"},"ship":null}},
                          "urgency":{"type":"score","criteria":["Normal","Urgent"]},"duplicate":{"type":"boolean","criteria":{"true":{"example":"again"}}}}}
            """ : """
            {"model":"systemone/typesafe/Case-Sensitive","input":[{"role":"user","content":[{"type":"input_text","text":"Review"},
                 {"type":"input_image","image_url":"data:image/png;base64,AQID"}]}],"images":[{"mediaType":"image/webp","base64":"BAUG"}],
             "questions":[{"type":"choice","name":"1.team","instructions":"Choose","choices":[{"value":"true"},{"value":true}]},
                          {"type":"score","name":"urgency","instructions":"Rate","levels":[{"label":"Normal"},{"label":"Urgent"}]},
                          {"type":"predicate","name":"duplicate","instructions":"Duplicate?"}]}
            """;
        using var response = await host.PostAsync(route, body, sdk ? [SystemKey, ModelsKey] : [SystemKey, ModelsKey, ("Idempotency-Key", "operation-123")]);
        var result = await Read(response);
        var native = result["providerMetadata"]!["systemone"]!;
        Assert.Equal(5, (int?)native["usage"]!["future_meter"]);
        Assert.Null(native["usage"]!["output_tokens"]);
        Assert.Equal(99, (int?)native["billing"]!["usd"]);
        Assert.Null(result["providerMetadata"]!["gateway"]);
        var answers = result["answers"]!;
        if (sdk)
        {
            Assert.Equal("bill", (string?)answers["1.team"]!["choice"]);
            Assert.Equal(0.73, (double?)answers["urgency"]!["score"]);
            Assert.Equal(0.8157, (double?)answers["duplicate"]!["probability"]);
            Assert.Equal(9, (int?)result["usage"]!["inputTokens"]);
            Assert.Null(result["usage"]!["outputTokens"]);
            Assert.Equal("req_hosted", (string?)result["response"]!["id"]);
            Assert.Equal("true", (string?)result["response"]!["headers"]!["X-Idempotency-Replayed"]);
        }
        else
        {
            Assert.True((bool?)answers[0]!["choice"]);
            Assert.Equal(0.6, (double?)answers[0]!["confidence"]);
            Assert.Equal(0.73, (double?)answers[1]!["score"]);
            Assert.Equal(0.8157, (double?)answers[2]!["probability"]);
            Assert.Null(result["usage"]);
            Assert.Equal("0", response.Headers.GetValues("X-System-One-Credits").Single());
            Assert.Equal("true", response.Headers.GetValues("X-Idempotency-Replayed").Single());
        }
        Assert.DoesNotContain("should_not_forward", result.ToJsonString());
        Assert.False(response.Headers.Contains("X-Private-Value"));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Sdk)]
    [InlineData(OpenAI)]
    public async Task System_One_Models_uses_the_reported_billed_tokens_and_exact_public_model_rate(string route)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("api.systemonemodels.ai", call.Host);
            if (call.Method == "GET")
            {
                Assert.Equal("/v1/systemone/models", call.Path);
                Assert.False(call.Headers.ContainsKey("Authorization"));
                return FixtureHost.Json("""{"data":[{"id":"org/model","price_per_million_tokens":0.042},{"id":"org/alias","price_per_million_tokens":123}]}""");
            }
            Assert.Equal("/v1/systemone", call.Path);
            Assert.Equal("Bearer " + ModelsKey.Item2, call.Headers["Authorization"]);
            Assert.False(call.Headers.ContainsKey("Idempotency-Key"));
            Assert.Equal("org/alias", (string?)call.Body!["model"]);
            Assert.Equal("f16", (string?)call.Body["checkpoint"]);
            Assert.Equal("noul", (string?)call.Body["questions"]!["risk:1"]!["type"]);
            var first = route == Sdk ? "yes" : "option-0";
            var second = route == Sdk ? "no" : "option-1";
            Assert.Equal("choice", (string?)call.Body["questions"]!["route"]!["type"]);
            Assert.Equal("score", (string?)call.Body["questions"]!["quality"]!["type"]);
            return FixtureHost.Json($$$"""
                {"model":"org/model","checkpoint":"f16","version":"v1","answers":{"risk:1":{"type":"noul","noul":0.42},
                 "route":{"type":"choice","choice":"{{{first}}}","probabilities":{"{{{first}}}":0.8,"{{{second}}}":0.2}},
                 "quality":{"type":"score","score":0.8,"probabilities":{"0":0.2,"1":0.8},"legend":{"0":"Low","1":"High"}} },
                 "usage":{"input_tokens":12,"output_tokens":0,"billed_tokens":256,"decisions":3}}
                """);
        });
        using var response = await host.PostAsync(route, route == Sdk ? """
            {"model":"systemonemodels/org/alias","state":[{"type":"json","value":{"case":"order"}}],
             "providerOptions":{"systemonemodels":{"checkpoint":"f16"}},"questions":{"risk:1":{"type":"boolean","instructions":"Is it urgent?"},
             "route":{"type":"choice","instructions":"Route it","criteria":{"yes":null,"no":null}},
             "quality":{"type":"score","instructions":"Rate it","criteria":["Low","High"]}}}
            """ : """
            {"model":"systemonemodels/org/alias","input":"order","checkpoint":"f16",
             "questions":[{"type":"predicate","name":"risk:1","instructions":"Is it urgent?"},
             {"type":"choice","name":"route","instructions":"Route it","choices":[{"value":"yes"},{"value":"no"}]},
             {"type":"score","name":"quality","instructions":"Rate it","levels":[{"label":"Low"},{"label":"High"}]}]}
            """, SystemKey, ModelsKey, ("Idempotency-Key", "operation-123"));
        var result = await Read(response);
        Assert.Equal(0.000011m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(256, (int?)result["providerMetadata"]!["systemonemodels"]!["usage"]!["billed_tokens"]);
        Assert.Equal(3, (int?)result["providerMetadata"]!["systemonemodels"]!["usage"]!["decisions"]);
        Assert.Equal("v1", (string?)result["providerMetadata"]!["systemonemodels"]!["version"]);
        Assert.Equal(0, (int?)result["usage"]![route == Sdk ? "outputTokens" : "output_tokens"]);
        var answers = result["answers"]!;
        Assert.Equal("yes", (string?)(route == Sdk ? answers["route"] : answers[1])!["choice"]);
        Assert.Equal(0.8, (double?)(route == Sdk ? answers["quality"] : answers[2])!["score"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("null", false, false)]
    [InlineData("0", false, true)]
    [InlineData("256", true, false)]
    public async Task A_missing_meter_or_rate_is_not_a_free_request(string billed, bool lookup, bool free)
    {
        await using var host = await Start(call => call.Path switch
        {
            "/v1/systemone" => FixtureHost.Json($$$"""
                {"model":"org/alias","answers":{"flag":{"type":"noul","noul":0.5}},"usage":{"input_tokens":10,"output_tokens":0,"billed_tokens":{{{billed}}}}}
                """),
            "/v1/systemone/models" when lookup => FixtureHost.Json("""{"data":[{"id":"org/alias","price_per_million_tokens":null}]}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {call.Path}")
        });
        using var response = await host.PostAsync(Sdk, """
            {"model":"systemonemodels/org/alias","state":[],"questions":{"flag":{"type":"boolean","instructions":"Yes?"}}}
            """, ModelsKey);
        var result = await Read(response);
        Assert.Equal(free ? 0m : (decimal?)null, (decimal?)result["providerMetadata"]!["gateway"]?["cost"]);
        Assert.Equal(lookup ? 2 : 1, host.Requests.Count);
    }

    [Theory]
    [InlineData("systemone/clef", "https://example.test/receipt.png")]
    [InlineData("systemone/clef", "data:image/gif;base64,AQID")]
    [InlineData("systemonemodels/org/alias", "data:image/png;base64,AQID")]
    public async Task Unsupported_media_is_not_fetched_or_forwarded(string model, string image)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream call"));
        using var response = await host.PostAsync(OpenAI, $$$"""
            {"model":"{{{model}}}","input":[{"role":"user","content":[{"type":"input_image","image_url":"{{{image}}}"}]}],
             "questions":[{"type":"predicate","instructions":"Is this a receipt?"}]}
            """, SystemKey, ModelsKey);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("systemone/clef", 33)]
    [InlineData("systemonemodels/org/alias", 9)]
    public async Task Each_provider_enforces_its_own_question_ceiling(string model, int count)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream call"));
        var questions = Enumerable.Range(0, count).ToDictionary(i => $"q-{i}", _ => new { type = "boolean", instructions = "Yes?" });
        using var response = await host.PostAsync(Sdk, JsonSerializer.Serialize(new { model, state = Array.Empty<object>(), questions }), SystemKey, ModelsKey);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains($"at most {count - 1}", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("systemone/clef", "platform_limit")]
    [InlineData("systemonemodels/org/alias", "quota_exceeded")]
    public async Task Native_error_classification_and_retry_after_are_preserved(string model, string code)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/systemone", call.Path);
            var result = FixtureHost.Json(call.Host == "system-one.dev" ? """{"message":"Slow down"}"""
                : """{"detail":"Quota exceeded","code":"quota_exceeded","errors":[]}""", HttpStatusCode.TooManyRequests);
            if (call.Host == "system-one.dev") result.Headers.Add("X-System-One-Error-Code", code);
            result.Headers.Add("Retry-After", "30");
            return result;
        });
        using var response = await host.PostAsync(OpenAI, $$$"""
            {"model":"{{{model}}}","input":"state","questions":[{"type":"predicate","instructions":"Yes?"}]}
            """, SystemKey, ModelsKey);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("30", response.Headers.RetryAfter?.ToString());
        Assert.Contains(code, await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, services => services.AddSystemOne().AddSystemOneModels(), additionalHttpClients: ["systemone", "systemonemodels"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonNode.Parse(text)!;
    }
}
