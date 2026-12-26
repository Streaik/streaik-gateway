using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.TinyFish;
using Streaik.Providers.VibeKit;
using Streaik.Providers.Viktor;

namespace Streaik.Gateway.Tests;

public sealed class ViktorVibeKitTinyFishTests
{
    private const string Responses = "/v1/responses", Chat = "/v1/chat/completions", Messages = "/v1/messages", Web = "/api/chat";
    private static readonly (string, string) Viktor = ("x-viktor-key", "viktor-fixture-key");
    private static readonly (string, string) VibeKit = ("x-vibekit-key", "vibekit-fixture-key");
    private static readonly (string, string) TinyFish = ("x-tinyfish-key", "tinyfish-fixture-key");

    [Fact]
    public async Task Models_require_the_matching_key_and_keep_native_ids()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.viktor.com", request.Host);
            Assert.Equal("/api/compat/v1/models", request.Path);
            Assert.Equal("Bearer " + Viktor.Item2, request.Headers["Authorization"]);
            return FixtureHost.Json("""{"data":[{"id":"vendor/Agent","name":"Native agent","owned_by":"vendor"}]}""");
        });
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.Empty((await Json(unkeyed))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var keyed = await host.GetAsync("/v1/models", Viktor, VibeKit, TinyFish);
        var models = (await Json(keyed))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal(9, models.Count);
        Assert.Equal("Native agent", (string?)models["viktor/vendor/Agent"]!["name"]);
        Assert.Equal("agent", (string?)models["vibekit/Agent"]!["tags"]![0]);
        Assert.Contains("tinyfish/research-max", models.Keys);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task Viktor_uses_native_protocols_and_preserves_extension_json(string route, bool stream)
    {
        var expected = route == Web ? Responses : route;
        await using var host = await Start(request =>
        {
            Assert.Equal("api.viktor.com", request.Host);
            Assert.Equal("/api/compat" + expected, request.Path);
            Assert.Equal("Bearer " + Viktor.Item2, request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(TinyFish.Item1));
            if (route == Messages) Assert.Equal(GatewayTests.AnthropicVersion.Item2, request.Headers["anthropic-version"]);
            Assert.Equal("vendor/Agent", (string?)request.Body!["model"]);
            Assert.Equal(stream, request.Stream);
            Assert.Equal("[null,false,9007199254740993]", request.Body["future"]!["nested"]!.ToJsonString());
            Assert.Null(request.Body["authorization"]);
            Assert.Null(request.Body["viktor"]);
            if (route == Web) Assert.Null(request.Body["include"]);
            return FixtureHost.Reply(request with { Path = expected });
        });
        var body = GatewayTests.Request(route, "viktor/vendor/Agent", stream);
        var options = JsonNode.Parse("""{"future":{"nested":[null,false,9007199254740993]},"model":"other","authorization":"wrong","stream":"wrong"}""");
        if (route == Web) body["providerMetadata"] = new JsonObject { ["viktor"] = options };
        else body["viktor"] = options;
        using var reply = await host.PostAsync(route, body.ToJsonString(), Viktor, TinyFish, GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(reply);
        Assert.Contains("hello", wire);
        if (route != Messages || !stream) Assert.Contains("future_response", wire);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task VibeKit_projects_native_task_results_on_existing_bridges(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("vibekit.bot", "/api/v1/task", "POST"), (request.Host, request.Path, request.Method));
            Assert.Equal("Bearer " + VibeKit.Item2, request.Headers["Authorization"]);
            Assert.Equal("hello", (string?)request.Body!["prompt"]);
            Assert.Equal("docs", (string?)request.Body["skills"]![0]);
            Assert.Equal("[false,null]", request.Body["future"]!["flags"]!.ToJsonString());
            Assert.Null(request.Body["taskId"]);
            return FixtureHost.Json(CompleteTask);
        });
        var body = GatewayTests.Request(route, "vibekit/Agent", stream);
        var options = JsonNode.Parse("""{"skills":["docs"],"taskId":"never-submit","future":{"flags":[false,null]}}""");
        if (route == Web) body["providerMetadata"] = new JsonObject { ["vibekit"] = options };
        else body["providerOptions"] = new JsonObject { ["vibekit"] = options };
        using var result = await host.PostAsync(route, body.ToJsonString(), VibeKit, GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(result);
        Assert.Contains("Task summary", wire);
        Assert.Contains("vibekit_task", wire);
        Assert.Contains("https://repo.example.com/project", wire);
        Assert.DoesNotContain("private-upstream-secret", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task VibeKit_polls_once_and_replaying_its_receipt_never_posts_again()
    {
        await using var host = await Start(request => request.Method switch
        {
            "POST" => FixtureHost.Json("""{"taskId":"task-1","status":"running","stageMessage":"Building","projectId":"project-1"}"""),
            "GET" when request.Path == "/api/v1/task/task-1" => FixtureHost.Json(CompleteTask),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var start = await host.PostAsync(Responses, """{"model":"vibekit/Agent","input":"Make a docs page","stream":true}""", VibeKit);
        var sse = await GatewayTests.Success(start);
        Assert.Contains("Building", sse);
        var firstReceipt = GatewayTests.StreamParts(sse).First(frame => (string?)frame["type"] == "response.output_item.done"
            && (string?)frame["item"]?["name"] == "vibekit_task")["item"]!;
        var replay = new JsonObject { ["model"] = "vibekit/Agent", ["input"] = new JsonArray(firstReceipt.DeepClone()) };
        using var rejected = await host.PostAsync(Responses, replay.ToJsonString(), (VibeKit.Item1, "another-vibekit-key"));
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        using var resumed = await host.PostAsync(Responses, replay.ToJsonString(), VibeKit);
        Assert.Contains("Task summary", await GatewayTests.Success(resumed));
        Assert.Equal(new[] { "POST", "GET", "GET" }, host.Requests.Select(call => call.Method));
    }

    [Fact]
    public async Task VibeKit_continues_the_project_from_vercel_tool_history()
    {
        await using var host = await Start(_ => FixtureHost.Json(CompleteTask));
        var first = GatewayTests.Request(Web, "vibekit/Agent", true);
        using var start = await host.PostAsync(Web, first.ToJsonString(), VibeKit);
        var sse = await GatewayTests.Success(start);
        var receipt = GatewayTests.StreamParts(sse).Single(frame => (string?)frame["type"] == "tool-output-available");
        var assistant = new JsonObject
        {
            ["id"] = "assistant_1", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
            {
                ["type"] = "dynamic-tool", ["toolName"] = "vibekit_task", ["toolCallId"] = receipt["toolCallId"]!.DeepClone(),
                ["providerExecuted"] = true, ["state"] = "output-available", ["input"] = new JsonObject(),
                ["output"] = receipt["output"]!.DeepClone()
            })
        };
        var second = GatewayTests.Request(Web, "vibekit/Agent", true);
        var messages = second["messages"]!.AsArray();
        messages[0]!["parts"]![0]!["text"] = "Change the heading";
        messages.Insert(0, assistant);
        using var continuation = await host.PostAsync(Web, second.ToJsonString(), VibeKit);
        Assert.Contains("Task summary", await GatewayTests.Success(continuation));
        var upstream = host.Requests.Last();
        Assert.Equal(2, host.Requests.Count);
        Assert.Equal("POST", upstream.Method);
        Assert.Equal("project-1", (string?)upstream.Body!["projectId"]);
        Assert.Equal("Change the heading", (string?)upstream.Body["prompt"]);
        Assert.Null(upstream.Body["receipt"]);
    }

    [Theory]
    [InlineData(false, "/v1/automation/run")]
    [InlineData(true, "/v1/automation/run-sse")]
    public async Task TinyFish_agent_uses_batch_or_sse_and_keeps_structured_results(bool stream, string path)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("agent.tinyfish.ai", path), (request.Host, request.Path));
            Assert.Equal(TinyFish.Item2, request.Headers["X-API-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal("Read the heading", (string?)request.Body!["goal"]);
            Assert.Equal("https://example.com/public", (string?)request.Body["url"]);
            Assert.Equal("object", (string?)request.Body["output_schema"]!["type"]);
            const string complete = """{"type":"COMPLETE","status":"COMPLETED","run_id":"id_1","result":{"heading":"Public docs","future":[null,0]},"api_key":"never-expose"}""";
            return stream ? FixtureHost.Sse("""{"type":"PROGRESS","stage":"Reading"}""", complete) : FixtureHost.Json(complete);
        });
        var body = JsonNode.Parse("""
            {"model":"tinyfish/agent","input":"Read the heading","tinyfish":{"url":"https://example.com/public"},
             "text":{"format":{"type":"json_schema","name":"heading","schema":{"type":"object"}}}}
            """)!;
        body["stream"] = stream;
        using var result = await host.PostAsync(Responses, body.ToJsonString(), TinyFish);
        var wire = await GatewayTests.Success(result);
        Assert.Contains("structured_output", wire);
        Assert.Contains("Public docs", wire);
        Assert.DoesNotContain("never-expose", wire);
        if (stream) Assert.Contains("Reading", wire);
    }

    [Fact]
    public async Task TinyFish_fetch_preserves_partial_errors_and_inlines_public_images_without_auth()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "img.example.com")
            {
                Assert.DoesNotContain("X-API-Key", request.Headers.Keys, StringComparer.OrdinalIgnoreCase);
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } };
            }
            Assert.Equal(("api.fetch.tinyfish.ai", "/"), (request.Host, request.Path));
            Assert.Equal(TinyFish.Item2, request.Headers["X-API-Key"]);
            Assert.Equal(2, request.Body!["urls"]!.AsArray().Count);
            Assert.True((bool?)request.Body["image_links"]);
            return FixtureHost.Json("""
                {"results":[{"url":"https://example.com/ok","text":"Fetched page","image_links":["https://img.example.com/logo.png","https://127.0.0.1/logo.png"]}],
                 "errors":[{"url":"https://example.com/missing","status":404,"extra":[null,false]}],"provider_trace":{"id":4}}
                """);
        });
        using var response = await host.PostAsync(Web, """
            {"model":"tinyfish/fetch","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"text/html","url":"https://example.com/ok"}]}],
             "providerMetadata":{"tinyfish":{"urls":["https://example.com/ok","https://example.com/missing"]}}}
            """, TinyFish);
        var output = await GatewayTests.Success(response);
        Assert.Contains("Fetched page", output);
        Assert.Contains("tinyfish_fetch_error", output);
        Assert.Contains("provider_trace", output);
        Assert.Contains("data:image/png;base64,AQID", output);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    public async Task TinyFish_research_keeps_named_events_citations_and_native_continuation(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/automation/run-research", request.Path);
            Assert.True(request.Stream);
            Assert.Equal(stream, (bool?)request.Body!["stream"]);
            Assert.Equal("max", (string?)request.Body!["mode"]);
            Assert.Equal("prior-1", (string?)request.Body["prior_run_id"]);
            Assert.Equal("[null,3]", request.Body["new_option"]!.ToJsonString());
            return new(HttpStatusCode.OK) { Content = new StringContent("""
                id: opaque-1
                event: searching
                data: {"research_run_id":"run-2","extension":{"count":9}}

                event: final_result
                data: {"result":"Research report","citations":["https://example.com/source"],"stats":{"calls":3}}

                event: done
                data: {"status":"COMPLETED","session_id":"session-2","finished_extension":false}

                """, System.Text.Encoding.UTF8, "text/event-stream") };
        });
        var body = GatewayTests.Request(route, "tinyfish/research-max", stream);
        body["providerOptions"] = JsonNode.Parse("""{"tinyfish":{"mode":"auto","prior_run_id":"prior-1","new_option":[null,3]}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), TinyFish, GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Research report", wire);
        Assert.Contains("https://example.com/source", wire);
        Assert.Contains("session-2", wire);
        Assert.Contains("finished_extension", wire);
        if (stream) Assert.Contains("opaque-1", wire);
    }

    private const string CompleteTask = """
        {"taskId":"task-1","projectId":"project-1","status":"complete","repoUrl":"https://repo.example.com/project",
         "result":{"summary":"Task summary","deployUrl":"https://deploy.example.com/project","extension":{"flags":[null,false]},"api_key":"private-upstream-secret"}}
        """;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddViktor().AddVibeKit().AddTinyFish().AddStreaikReferences(),
            additionalHttpClients: ["viktor", "vibekit", "tinyfish", "tinyfish-fetch", "tinyfish-assets"]);

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
