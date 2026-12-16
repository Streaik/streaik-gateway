using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Ainvented;
using Streaik.Providers.BaguetteBot;
using Streaik.Providers.ClawLite;

namespace Streaik.Gateway.Tests;

public sealed class ClawLiteAinventedBaguetteBotTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Agent = "/v1/agents/agent_1";
    private const string Native = """{"nested":[null,false,{"x":7}]}""";
    private const string Output = """{"id":"chat_fixture","model":"fixture","created":10,"choices":[{"index":0,"message":{"role":"assistant","content":"fixture reply"},"finish_reason":"stop"}],"session_id":"session_1","future":{"nested":[null,false,{"x":7}]}}""";

    [Fact]
    public async Task Catalog_preserves_discovery_options_and_never_lists_unconfigured_providers()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("clawlite.ai", "/api/models") => FixtureHost.Json("""{"models":[{"id":"vendor/Model","provider":"vendor","contextWindow":65536,"inputPer1M":"1.5","outputPer1M":3}]}"""),
            ("ainvented.com", "/api/v1/models") => FixtureHost.Json("""{"data":[{"id":"ainvented-default","owned_by":"vendor"}]}"""),
            ("ainvented.com", "/api/v1/tasks?limit=100") => FixtureHost.Json("""{"tasks":[{"id":"hidden","enabled":false}],"next_cursor":"a+b"}"""),
            ("ainvented.com", "/api/v1/tasks?limit=100&after=a%2Bb") => FixtureHost.Json("""{"data":[{"id":"task_1","name":"Task One"}]}"""),
            ("api.baguettebot.com", "/v1/models") => FixtureHost.Json("""{"models":[{"id":"vendor/one","context_length":32000,"eur_per_million_input_tokens":13}]}"""),
            ("api.baguettebot.com", "/v1/agents?limit=500") => FixtureHost.Json("""{"agents":[{"id":"agent_1","model":"vendor/one"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("clawlite/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("clawlite"), Key("ainvented"), Key("baguettebot"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal(65536, (int?)models["clawlite/vendor/Model"]!["context_window"]);
        Assert.Equal(0.0000015m, (decimal?)models["clawlite/vendor/Model"]!["pricing"]!["input"]);
        Assert.Equal("Task One", (string?)models["ainvented/task/task_1"]!["name"]);
        Assert.Contains("ainvented/workflow", models.Keys);
        Assert.DoesNotContain("ainvented/task/hidden", models.Keys);
        Assert.Equal(32000, (int?)models["baguettebot/agent/agent_1"]!["context_window"]);
        Assert.Null(models["baguettebot/model/vendor/one"]!["pricing"]); // EUR is not a USD token rate.
        foreach (var request in host.Requests)
            if (request.Host == "clawlite.ai") Assert.False(request.Headers.ContainsKey("Authorization"));
            else Assert.Equal("Bearer " + Key(request.Host == "ainvented.com" ? "ainvented" : "baguettebot").Item2, request.Headers["Authorization"]);
    }

    [Theory]
    [InlineData("clawlite", Chat, false)]
    [InlineData("clawlite", Chat, true)]
    [InlineData("clawlite", Responses, false)]
    [InlineData("clawlite", Messages, true)]
    [InlineData("clawlite", Web, true)]
    [InlineData("ainvented", Chat, false)]
    [InlineData("ainvented", Chat, true)]
    [InlineData("ainvented", Responses, true)]
    [InlineData("ainvented", Messages, false)]
    [InlineData("ainvented", Web, true)]
    public async Task Chat_contracts_preserve_native_extensions_and_protect_route_controls(string provider, string path, bool stream)
    {
        const string text = """{"id":"chat_fixture","model":"fixture","created":10,"choices":[{"index":0,"delta":{"role":"assistant","content":"fixture reply"},"finish_reason":null}],"future":{"nested":[null,false,{"x":7}]}}""";
        const string end = """{"id":"chat_fixture","model":"fixture","created":10,"choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"session_id":"session_1"}""";
        await using var host = await Start(_ => stream ? FixtureHost.Sse(text, end, "[DONE]") : FixtureHost.Json(Output));
        var model = provider == "clawlite" ? "vendor/Model" : "ainvented-default";
        var request = GatewayTests.Request(path, provider + "/" + model, stream);
        var options = new JsonObject { ["native_extension"] = JsonNode.Parse(Native), ["stream"] = !stream,
            ["model"] = "wrong", ["authorization"] = "not-a-key" };
        if (provider == "ainvented") options["tools"] = new JsonArray();
        if (path == Web) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request[provider] = options;
        using var response = await host.PostAsync(path, request.ToJsonString(), Key(provider), Key("baguettebot"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("fixture reply", wire);
        Assert.Contains("future", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/chat/completions", sent.Path);
        Assert.Equal(provider == "clawlite" ? "clawlite.ai" : "ainvented.com", sent.Host);
        Assert.Equal("Bearer " + Key(provider).Item2, sent.Headers["Authorization"]);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), sent.Body["native_extension"]));
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
        if (provider == "ainvented") Assert.Empty(sent.Body["tools"]!.AsArray());
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task Ainvented_workflow_uses_provider_executed_results_and_preserves_native_payload(string path, bool stream)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"id":"one","output":"workflow output","prompt_tokens":1,"completion_tokens":2,"future":{"nested":[null,false,{"x":7}]}}"""));
        var request = GatewayTests.Request(path, "ainvented/workflow", stream);
        var options = new JsonObject { ["input_vars"] = JsonNode.Parse(Native), ["stream"] = false };
        if (path == Web) request["providerMetadata"] = new JsonObject { ["ainvented"] = options };
        else request["ainvented"] = options;
        using var response = await host.PostAsync(path, request.ToJsonString(), Key("ainvented"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("workflow output", wire);
        Assert.Contains("future", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/workflows/execute", sent.Path);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), sent.Body!["input_vars"]));
        Assert.Null(sent.Body["stream"]);
    }

    [Fact]
    public async Task Ainvented_runs_tasks_and_uses_only_the_selected_session_for_run_history()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"session_id":"s/1","result":"done"}"""));
        using var run = await host.PostAsync(Responses, """{"model":"ainvented/task/task_1","input":"run now","ainvented":{"project_id":"p"}}""", Key("ainvented"));
        Assert.Contains("s/1", await GatewayTests.Success(run));
        using var history = await host.PostAsync(Responses, """{"model":"ainvented/task/task_1","ainvented":{"action":"runs","session_id":"s/1"}}""", Key("ainvented"));
        await GatewayTests.Success(history);
        var calls = host.Requests.ToArray();
        Assert.Equal("/api/v1/tasks/task_1/run", calls[0].Path);
        Assert.Equal("run now", (string?)calls[0].Body!["messages"]![0]!["content"]);
        Assert.Equal("/api/v1/tasks/task_1/runs?session_id=s%2F1", calls[1].Path);
    }

    [Fact]
    public async Task Ainvented_web_chat_keeps_native_images_and_task_metadata()
    {
        await using var host = await Start(_ => FixtureHost.Sse("""
            {"id":"chat_fixture","model":"ainvented-default","choices":[{"index":0,"delta":{"role":"assistant","content":"image ready",
              "images":["data:image/png;base64,AQID"],"image_meta":{"seed":42},"task_results":[{"done":true}]},"finish_reason":"stop"}],
              "context_truncation":{"trimmed":1}}
            """.ReplaceLineEndings(" "), "[DONE]"));
        using var response = await host.PostAsync(Web, GatewayTests.Request(Web, "ainvented/ainvented-default", true).ToJsonString(), Key("ainvented"));
        var wire = await GatewayTests.Success(response);
        var file = GatewayTests.Part(wire, "file");
        Assert.Equal("data:image/png;base64,AQID", (string?)file["url"]);
        var annotations = Assert.Single(GatewayTests.ProviderProgress(wire, "ainvented"));
        Assert.Equal(42, (int?)annotations["image_meta"]?["seed"]);
        Assert.True((bool?)annotations["task_results"]?[0]?["done"]);
        Assert.Equal(1, (int?)annotations["context_truncation"]?["trimmed"]);
        Assert.Contains("image ready", wire);
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Chat)]
    [InlineData(Messages)]
    public async Task BaguetteBot_keeps_named_inline_uploads_and_tool_results(string path)
    {
        await using var host = await Start(request => request.Path switch
        {
            Agent => FixtureHost.Json("""{"id":"agent_1","model":"vendor/one","status":"idle"}"""),
            Agent + "/files" => FixtureHost.Json("""{"future":{"nested":[null,false,{"x":7}]}}"""),
            Agent + "/messages" => FixtureHost.Json("""{"agent_id":"agent_1","message_id":"u1","status":"done","output":"agent reply","messages":[{"role":"tool","id":"tool_1","tool":{"name":"inspect","ok":true},"content":"tool result"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var json = path switch
        {
            Chat => """{"model":"baguettebot/agent/agent_1","messages":[{"role":"user","content":[{"type":"text","text":"Read notes"},{"type":"file","file":{"filename":"notes.txt","file_data":"AQID"}}]}],"baguettebot":{"native":{"nested":[null,false,{"x":7}]}}}""",
            Messages => """{"model":"baguettebot/agent/agent_1","max_tokens":30,"messages":[{"role":"user","content":[{"type":"text","text":"Read notes"},{"type":"document","title":"notes.txt","source":{"type":"base64","media_type":"text/plain","data":"AQID"}}]}],"baguettebot":{"native":{"nested":[null,false,{"x":7}]}}}""",
            _ => """{"model":"baguettebot/agent/agent_1","input":[{"role":"user","content":[{"type":"input_text","text":"Read notes"},{"type":"input_file","filename":"notes.txt","file_data":"AQID"}]}],"baguettebot":{"native":{"nested":[null,false,{"x":7}]}}}"""
        };
        using var response = await host.PostAsync(path, json, Key("baguettebot"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("agent reply", wire);
        Assert.Contains("tool result", wire);
        Assert.Contains("future", wire);
        Assert.Equal("notes.txt", (string?)host.Requests.Single(call => call.Path.EndsWith("/files", StringComparison.Ordinal)).Body!["path"]);
        var sent = host.Requests.Single(call => call.Path == Agent + "/messages");
        Assert.Equal("Read notes", (string?)sent.Body!["content"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), sent.Body["native"]));
    }

    [Fact]
    public async Task BaguetteBot_subscribes_before_dispatch_streams_deltas_and_finishes_with_native_metadata()
    {
        await using var host = await Start(request => request.Path switch
        {
            Agent => FixtureHost.Json("""{"id":"agent_1","model":"vendor/one","status":"idle"}"""),
            Agent + "/events" => new(HttpStatusCode.OK) { Content = new StringContent(
                "event: ready\ndata: {\"agent_id\":\"agent_1\"}\n\nevent: delta\ndata: {\"message_id\":\"a1\",\"text\":\"agent \"}\n\nevent: future\ndata: " + Native + "\n\nevent: status\ndata: {\"status\":\"idle\"}\n\n", Encoding.UTF8, "text/event-stream") },
            Agent + "/messages" => FixtureHost.Json("""{"agent_id":"agent_1","message_id":"u1","status":"working"}"""),
            Agent + "/messages?limit=200&after=u1" => FixtureHost.Json("""{"messages":[{"id":"a1","role":"assistant","content":"agent reply"}]}"""),
            Agent + "/files?path=notes.txt" => new(HttpStatusCode.OK) { Content = new StringContent("result") },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Web, """
            {"model":"baguettebot/agent/agent_1","messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"write notes"}]}],
             "providerMetadata":{"baguettebot":{"download_paths":["notes.txt"]}}}
            """, Key("baguettebot"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("agent ", wire);
        Assert.Contains("reply", wire);
        Assert.Contains("future", wire);
        Assert.Contains("cmVzdWx0", wire);
        Assert.Contains(GatewayTests.ProviderProgress(wire, "baguettebot"), part => part["events"] is JsonArray { Count: > 0 });
        var calls = host.Requests.ToArray();
        Assert.Equal(Agent + "/events", calls[1].Path);
        Assert.Equal(Agent + "/messages", calls[2].Path);
        Assert.False((bool?)calls[2].Body!["wait"]);
    }

    [Fact]
    public async Task BaguetteBot_does_not_dispatch_when_the_ready_event_names_another_agent()
    {
        await using var host = await Start(request => request.Path switch
        {
            Agent => FixtureHost.Json("""{"id":"agent_1","status":"idle"}"""),
            Agent + "/events" => new(HttpStatusCode.OK) { Content = new StringContent(
                "event: ready\ndata: {\"agent_id\":\"agent_2\"}\n\n", Encoding.UTF8, "text/event-stream") },
            _ => throw new InvalidOperationException("The turn must not be submitted.")
        });
        using var response = await host.PostAsync(Responses, """{"model":"baguettebot/agent/agent_1","input":"do not dispatch","stream":true}""", Key("baguettebot"));
        Assert.Equal(new[] { Agent, Agent + "/events" }, host.Requests.Select(call => call.Path));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, configure: services => services.AddClawLite().AddAinvented().AddBaguetteBot(),
            additionalHttpClients: ["clawlite", "ainvented", "baguettebot"]);

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
