using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class LLM7JigsawStackCodebaseTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private static readonly (string, string) LLM7 = ("X-LLM7-Key", "llm7-fixture");
    private static readonly (string, string) Jigsaw = ("X-JigsawStack-Key", "jigsaw-fixture");
    private static readonly (string, string) Codebase = ("X-Codebase-Key", "codebase-fixture");

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddLLM7().AddJigsawStack().AddCodebase(),
            additionalHttpClients: ["llm7", "jigsawstack", "codebase"]);

    [Fact]
    public async Task Catalog_uses_native_ids_and_does_not_send_credentials_to_public_llm7_lookup()
    {
        await using var host = await Start(call => call.Host switch
        {
            "api.llm7.io" => FixtureHost.Json("""[{"id":"vendor/Model","owned_by":"llm7-test"}]"""),
            "codebase.design" => FixtureHost.Json("""{"models":[{"id":"vendor/model","name":"Fixture","available":true},{"id":"auto","available":true},{"id":"disabled","available":false}]}"""),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var response = await host.GetAsync("/v1/models", LLM7, Jigsaw, Codebase);
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        foreach (var id in new[] { "llm7/vendor/Model", "jigsawstack/summary/text", "jigsawstack/summary/points", "jigsawstack/web/search",
            "jigsawstack/web/deep_research", "jigsawstack/translate/nl", "jigsawstack/translate/zu", "codebase/build/auto", "codebase/build/vendor/model" })
            Assert.Equal("language", (string?)models[id]!["type"]);
        Assert.DoesNotContain("codebase/build/disabled", models.Keys);
        Assert.Equal("llm7-test", (string?)models["llm7/vendor/Model"]!["owned_by"]);
        Assert.All(host.Requests, call => Assert.False(call.Headers.ContainsKey("Authorization")));
        var llm = Assert.Single(host.Requests, call => call.Host == "api.llm7.io");
        Assert.Equal("/v1/models", llm.Path);
        Assert.False(llm.Headers.ContainsKey("x-api-key"));
        var builds = Assert.Single(host.Requests, call => call.Host == "codebase.design");
        Assert.Equal("/api/v1/models", builds.Path);
        Assert.Equal(Codebase.Item2, builds.Headers["x-api-key"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Web, true)]
    public async Task LLM7_routes_text_and_preserves_native_extension_fields(string route, bool stream)
    {
        await using var host = await Start(call => FixtureHost.Reply(call));
        var request = Request(route, "llm7/vendor/Model", stream);
        if (route == Web) request["providerMetadata"] = JsonNode.Parse("""{"llm7":{"future":{"nested":[null,false]},"model":"spoof","stream":false}}""");
        else request["llm7"] = JsonNode.Parse("""{"future":{"nested":[null,false]},"model":"spoof","stream":false}""");
        using var response = await host.PostAsync(route, request.ToJsonString(), LLM7, Codebase, Jigsaw);
        var body = await Success(response);
        Assert.Contains("hello", body);
        Assert.Contains("future_response", body);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(("api.llm7.io", Chat, stream), (upstream.Host, upstream.Path, upstream.Stream));
        Assert.Equal("Bearer " + LLM7.Item2, upstream.Headers["Authorization"]);
        Assert.False(upstream.Headers.ContainsKey(Codebase.Item1));
        Assert.False(upstream.Headers.ContainsKey(Jigsaw.Item1));
        Assert.Equal("vendor/Model", (string?)upstream.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"nested":[null,false]}"""), upstream.Body["future"]));
    }

    [Theory]
    [InlineData("summary/text", "/v1/ai/summary", "summary", "concise")]
    [InlineData("summary/points", "/v1/ai/summary", "summary", "- concise")]
    [InlineData("web/search", "/v1/web/search", "answer", "concise")]
    [InlineData("web/deep_research", "/v1/web/deep_research", "answer", "concise")]
    [InlineData("translate/nl", "/v1/ai/translate", "translated_text", "concise")]
    public async Task JigsawStack_calls_native_operations_and_keeps_raw_response(string model, string endpoint, string field, string text)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal(("api.jigsawstack.com", endpoint), (call.Host, call.Path));
            Assert.Equal(Jigsaw.Item2, call.Headers["x-api-key"]);
            Assert.False(call.Headers.ContainsKey("Authorization"));
            Assert.False(call.Headers.ContainsKey(Codebase.Item1));
            Assert.Equal(9, (int?)call.Body!["future"]![1]!["depth"]);
            Assert.Null(call.Body["api_key"]);
            Assert.Null(call.Body["model"]);
            if (model == "translate/nl")
            {
                Assert.Equal("nl", (string?)call.Body["target_language"]);
                Assert.Equal("en", (string?)call.Body["current_language"]);
                Assert.Equal("two", (string?)call.Body["text"]![1]);
            }
            else if (model.StartsWith("summary/"))
            {
                Assert.Equal(model[8..], (string?)call.Body["type"]);
                Assert.Equal("job/file", (string?)call.Body["file_store_key"]);
                Assert.Null(call.Body["text"]);
                if (model.EndsWith("points")) Assert.Equal(3, (int?)call.Body["max_points"]);
            }
            else
            {
                Assert.Equal("one\ntwo", (string?)call.Body["query"]);
                Assert.False((bool?)call.Body["spell_check"]);
            }
            var result = new JsonObject { [field] = model.EndsWith("points") ? new JsonArray("concise") : JsonValue.Create("concise"),
                ["sources"] = JsonNode.Parse("""[{"title":"Reference","url":"https://example.com/","extra":[null,true]}]"""), ["api_key"] = Jigsaw.Item2 };
            return FixtureHost.Json(result.ToJsonString());
        });
        var request = JsonNode.Parse("""
            {"input":[{"role":"user","content":"one"},{"role":"user","content":"two"}],"providerOptions":{"jigsawstack":{"future":[null,{"depth":9}],"api_key":"spoof","model":"spoof"}}}
            """)!.AsObject();
        request["model"] = "jigsawstack/" + model;
        var options = request["providerOptions"]!["jigsawstack"]!;
        if (model.StartsWith("summary/")) options["summaryFileStoreKey"] = "job/file";
        else if (model == "translate/nl") { options["currentLanguage"] = "en"; options["target_language"] = "wrong"; }
        else options["spellCheck"] = false;
        using var response = await host.PostAsync(Responses, request.ToJsonString(), Jigsaw, Codebase);
        var body = await Read(response);
        Assert.Contains(text, (string)body["output"]![0]!["content"]![0]!["text"]!);
        var metadata = body["providerMetadata"]!["jigsawstack"]!;
        Assert.True((bool?)metadata["sources"]![0]!["extra"]![1]);
        Assert.Null(metadata["api_key"]);
    }

    [Theory]
    [InlineData(Web, true)]
    [InlineData(Chat, true)]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, true)]
    public async Task JigsawStack_compatibility_routes_carry_vendor_json(string route, bool stream)
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("/v1/web/search", call.Path);
            Assert.Equal("hello", (string?)call.Body!["query"]);
            Assert.Equal("off", (string?)call.Body["safe_search"]);
            return FixtureHost.Json("""{"answer":"Native answer","future":{"list":[null,7]}}""");
        });
        var request = Request(route, "jigsawstack/web/search", stream);
        request[route == Web ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""{"jigsawstack":{"safe_search":"off"}}""");
        if (route == Web)
            request["messages"]!.AsArray().Insert(0, JsonNode.Parse("""{"id":"older","role":"user","parts":[{"type":"text","text":"old text"}]}"""));
        using var response = await host.PostAsync(route, request.ToJsonString(), Jigsaw);
        var body = await Success(response);
        Assert.Contains("Native answer", body);
        Assert.Contains("future", body);
        Assert.Contains("jigsawstack", body);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Codebase_build_retry_and_status_replay_are_stateless_and_preserve_native_fields()
    {
        await using var host = await Start(call =>
        {
            Assert.Equal("codebase.design", call.Host);
            Assert.Equal(Codebase.Item2, call.Headers["x-api-key"]);
            Assert.False(call.Headers.ContainsKey("Authorization"));
            Assert.False(call.Headers.ContainsKey(Jigsaw.Item1));
            var reply = call.Path switch
            {
                "/api/v1/builds" => FixtureHost.Json("""{"projectId":"p-fixture","sessionId":"s-fixture","extra":{"list":[false,null]}}"""),
                "/api/v1/builds/s-fixture/status" => CompletedBuild(),
                "/api/v1/builds/s-fixture/retry" => new(HttpStatusCode.NoContent),
                _ => throw new InvalidOperationException(call.Path)
            };
            reply.Headers.Add("X-Request-Id", "fixture-trace");
            reply.Headers.Add("Set-Cookie", "private-cookie");
            return reply;
        });
        using var first = await host.PostAsync(Responses, """
            {"model":"codebase/build/vendor/Builder","input":"initial prompt","codebase":{"future":{"option":[null,3]},"prompt":"stale","sessionId":"spoof","authorization":"spoof","headers":{"Host":"wrong"}}}
            """, Codebase, Jigsaw, ("Idempotency-Key", "build-key"));
        var built = await Read(first);
        var receipt = built["providerMetadata"]!["codebase"]!;
        Assert.Equal("completed", (string?)built["status"]);
        Assert.Equal("p-fixture", (string?)receipt["projectId"]);
        Assert.False((bool?)receipt["accepted"]!["extra"]!["list"]![0]);
        Assert.True((bool?)receipt["status"]!["future"]![0]);
        Assert.Null(receipt["status"]!["authorization"]);
        Assert.Contains("fixture-trace", receipt.ToJsonString());
        Assert.DoesNotContain("private-cookie", receipt.ToJsonString());
        var buildCall = host.Requests.First();
        Assert.Equal("build-key", buildCall.Headers["Idempotency-Key"]);
        Assert.Equal("vendor/Builder", (string?)buildCall.Body!["model"]);
        Assert.Equal("initial prompt", (string?)buildCall.Body["prompt"]);
        Assert.Equal(3, (int?)buildCall.Body["future"]!["option"]![1]);
        Assert.Null(buildCall.Body["sessionId"]);
        Assert.Null(buildCall.Body["authorization"]);

        var item = Assert.Single(built["output"]!.AsArray(), output => (string?)output?["type"] == "mcp_call")!;
        var retry = Request(Responses, "codebase/build/vendor/Builder", true);
        retry["input"] = new JsonArray(item.DeepClone(), JsonNode.Parse("""{"role":"user","content":"replacement prompt"}"""));
        retry["codebase"] = JsonNode.Parse("""{"gateway":{"operation":"retry"},"idempotency_key":"retry-key"}""");
        using var retried = await host.PostAsync(Responses, retry.ToJsonString(), Codebase);
        Assert.Contains("response.completed", await Success(retried));
        var retryCall = Assert.Single(host.Requests, call => call.Path.EndsWith("/retry"));
        Assert.Equal("retry-key", retryCall.Headers["Idempotency-Key"]);
        Assert.Equal("replacement prompt", (string?)retryCall.Body!["prompt"]);
        Assert.Single(retryCall.Body.AsObject());

        var status = Request(Chat, "codebase/build/vendor/Builder", false);
        status["codebase"] = new JsonObject { ["gateway"] = new JsonObject { ["operation"] = "status" }, ["receipt"] = receipt.DeepClone() };
        using var resumed = await host.PostAsync(Chat, status.ToJsonString(), Codebase);
        var chat = await Success(resumed);
        Assert.Contains("Built the app", chat);
        Assert.Contains("s-fixture", chat);
        Assert.Equal(2, host.Requests.Count(call => call.Method == "POST"));
    }

    [Fact]
    public async Task Codebase_replays_the_vercel_executor_result_for_project_continuation()
    {
        await using var host = await Start(call => call.Method == "POST"
            ? FixtureHost.Json("""{"projectId":"p-fixture","sessionId":"s-fixture"}""") : CompletedBuild());
        var first = Request(Web, "codebase/build/auto", true);
        using var started = await host.PostAsync(Web, first.ToJsonString(), Codebase);
        var stream = await Success(started);
        var output = Part(stream, "tool-output-available");
        Assert.True((bool?)output["providerExecuted"]);
        var next = Request(Web, "codebase/build/auto", true);
        next["messages"] = new JsonArray(first["messages"]![0]!.DeepClone(), new JsonObject
        {
            ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
            {
                ["type"] = "dynamic-tool", ["toolCallId"] = output["toolCallId"]!.DeepClone(), ["toolName"] = "codebase_build_executor",
                ["state"] = "output-available", ["providerExecuted"] = true, ["input"] = new JsonObject(), ["output"] = output["output"]!.DeepClone()
            })
        }, JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"continue"}]}"""));
        using var response = await host.PostAsync(Web, next.ToJsonString(), Codebase);
        Assert.Contains("Built the app", await Success(response));
        var followup = host.Requests.Last(call => call.Method == "POST");
        Assert.Equal("p-fixture", (string?)followup.Body!["projectId"]);
        Assert.Equal("continue", (string?)followup.Body["prompt"]);
    }

    [Fact]
    public async Task Codebase_timeout_returns_a_receipt_and_bad_session_paths_do_not_go_upstream()
    {
        await using var host = await Start(call => call.Method == "POST"
            ? FixtureHost.Json("""{"projectId":"p-fixture","sessionId":"s-fixture"}""")
            : FixtureHost.Json("""{"projectId":"p-fixture","sessionId":"s-fixture","status":"building"}"""));
        using var response = await host.PostAsync(Responses, """
            {"model":"codebase/build/auto","input":"hello","codebase":{"gateway":{"wait_seconds":0.03}}}
            """, Codebase);
        var body = await Read(response);
        Assert.Equal("incomplete", (string?)body["status"]);
        Assert.True((bool?)body["providerMetadata"]!["codebase"]!["timedOut"]);
        var count = host.Requests.Count;
        using var invalid = await host.PostAsync(Responses, """
            {"model":"codebase/build/auto","codebase":{"gateway":{"operation":"status"},"receipt":{"type":"aihappey.codebase.build.v1","provider":"codebase","projectId":"p-fixture","sessionId":"../models"}}}
            """, Codebase);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(count, host.Requests.Count);
    }

    [Fact]
    public async Task Codebase_caller_cancellation_stops_status_polling()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await FixtureHost.StartAsync(configure: services => services.AddCodebase().AddHttpClient("codebase")
            .ConfigurePrimaryHttpMessageHandler(() => new CancellationHandler(polled, aborted)));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, Responses);
        request.Headers.Add(Codebase.Item1, Codebase.Item2);
        request.Content = new StringContent("""{"model":"codebase/build/auto","input":"hello"}""", Encoding.UTF8, "application/json");
        var pending = host.Client.SendAsync(request, ct.Token);
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ct.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class CancellationHandler(TaskCompletionSource polled, TaskCompletionSource aborted) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post) return FixtureHost.Json("""{"projectId":"p-fixture","sessionId":"s-fixture"}""");
            polled.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { aborted.SetResult(); }
            throw new InvalidOperationException("Expected cancellation.");
        }
    }

    private static HttpResponseMessage CompletedBuild() => FixtureHost.Json("""
        {"projectId":"p-fixture","sessionId":"s-fixture","status":"completed","summary":"Built the app","future":[true,null],"authorization":"hidden"}
        """);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await Success(response))!;
}
