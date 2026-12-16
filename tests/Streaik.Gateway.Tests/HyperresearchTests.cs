using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Hyperresearch;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class HyperresearchTests
{
    private const string Runs = "/v1/runs";
    private const string Run = Runs + "/run_example";
    private const string Model = "hyperresearch/light";
    private const string Responses = "/v1/responses";
    private const string Web = "/api/chat";
    private const string Chat = "/v1/chat/completions";
    private const string Messages = "/v1/messages";
    private const string Secret = "fixture-hyperresearch-secret";
    private static readonly (string, string) Key = ("x-hyperresearch-key", Secret);

    private const string Queued = """{"id":"run_example","status":"queued","tier":"light","price_cents":900,"events_url":"https://unused.example/events"}""";
    private const string Running = """{"id":"run_example","status":"running","tier":"light"}""";
    private const string Done = """{"id":"run_example","status":"done","tier":"light","counters":{"sources_fetched":1,"fetch_attempts":3},"charged_cents":900}""";
    private const string Clarifying = """
        {"id":"run_example","status":"clarifying","tier":"light","price_cents":null,"clarification":{"status":"asking","round":1,
          "on_timeout":"start","questions":[{"axis":"scope","question":"Which species?","assumption":"All species"},
            {"axis":"time_window","question":"Which years?","assumption":"Last ten years"}]}}
        """;
    private const string Result = """
        {"report_markdown":"# Research report\n\nA cited result.","report_url":"https://reports.example/signed",
         "sources":[{"url":"https://science.example/paper","title":"Published paper"}],"verification":{"grade":"checked"},
         "artifacts":{"pdf":"https://reports.example/signed-pdf"},"future_result":{"ok":true}}
        """;

    [Fact]
    public async Task Lists_both_tiers_without_calling_the_upstream()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Static model discovery must not call upstream."));
        using var response = await host.GetAsync("/v1/models", Key);
        var models = JsonNode.Parse(await Success(response))!["data"]!.AsArray().Select(model => (string?)model!["id"]).ToArray();
        Assert.Contains(Model, models);
        Assert.Contains("hyperresearch/premier", models);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Chat)]
    [InlineData(Messages)]
    public async Task Nonstreaming_routes_return_the_report_and_native_result(string route)
    {
        await using var host = await Start(call => call.Path switch
        {
            Runs => FixtureHost.Json(Queued),
            Run => FixtureHost.Json(Done),
            Run + "/result" => FixtureHost.Json(Result),
            _ => throw new InvalidOperationException(call.Path)
        });
        var input = Request(route, Model, false);
        input["providerOptions"] = JsonNode.Parse("""{"hyperresearch":{"clarify":"off","budget":{"sources_max":3},"future_option":{"kept":true}}}""");
        using var response = await host.PostAsync(route, input.ToJsonString(), Key, ("Idempotency-Key", "research-fixture"));
        var output = await Success(response);
        Assert.Contains("Research report", output);
        Assert.Contains("Published paper", output);
        Assert.Contains("future_result", output);
        Assert.Contains("hyperresearch_run", output);
        var create = Assert.Single(host.Requests, request => request.Path == Runs);
        Assert.Equal("Bearer " + Secret, create.Headers["Authorization"]);
        Assert.Equal("research-fixture", create.Headers["Idempotency-Key"]);
        Assert.Equal("hello", (string?)create.Body!["query"]);
        Assert.Equal("light", (string?)create.Body["tier"]);
        Assert.Equal(3, (int?)create.Body["budget"]!["sources_max"]);
        Assert.True((bool?)create.Body["future_option"]!["kept"]);
        Assert.DoesNotContain(Secret, output);
    }

    [Fact]
    public async Task Web_reconnects_exclusively_from_the_last_log_id_and_exposes_native_counters()
    {
        var connections = 0;
        await using var host = await Start(call => call.Path switch
        {
            Runs => FixtureHost.Json(Queued),
            Run => FixtureHost.Json(connections < 3 ? Running : Done),
            Run + "/events" => ++connections switch
            {
                1 => Sse(": heartbeat\nretry: 10\n\n"),
                2 => Sse("id: 41\nevent: note\ndata: {\"title\":\"Named source\"}\n\nevent: error\ndata: {\"message\":\"temporary read\"}\n\n"),
                _ => Sse("id: 41\nevent: note\ndata: {\"title\":\"duplicate event\"}\n\nid: 42\nevent: counters\ndata: {\"sources_fetched\":1,\n"
                    + "data: \"fetch_attempts\":3}\n\nid: 43\nevent: done\ndata: {}\n\n")
            },
            Run + "/result" => FixtureHost.Json(Result),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var response = await host.PostAsync(Web, Request(Web, Model, true).ToJsonString(), Key);
        var wire = await Success(response);
        Assert.Contains(GatewayTests.ProviderProgress(wire, "hyperresearch"), part => (string?)part["event"]?["data"]?["title"] == "Named source");
        Assert.Contains("Named source", wire);
        Assert.Contains("temporary read", wire);
        Assert.Contains("fetch_attempts", wire);
        Assert.Contains("Research report", wire);
        Assert.DoesNotContain("duplicate event", wire);
        var events = host.Requests.Where(request => request.Path == Run + "/events").ToArray();
        Assert.Equal(3, events.Length);
        Assert.False(events[0].Headers.ContainsKey("Last-Event-ID"));
        Assert.False(events[1].Headers.ContainsKey("Last-Event-ID"));
        Assert.Equal("41", events[2].Headers["Last-Event-ID"]);
        Assert.Single(host.Requests, request => request.Path == Runs);
    }

    [Fact]
    public async Task Web_elicitation_posts_axis_keyed_answers_to_the_original_run()
    {
        var admitted = false;
        await using var host = await Start(call => call.Path switch
        {
            Runs => FixtureHost.Json(Clarifying),
            Run => FixtureHost.Json(admitted ? Done : Clarifying),
            Run + "/clarify" => Admit(),
            Run + "/events" => Sse("id: 1\nevent: done\ndata: {}\n\n"),
            Run + "/result" => FixtureHost.Json(Result),
            _ => throw new InvalidOperationException(call.Path)
        });
        var request = Request(Web, Model, true);
        request["providerMetadata"] = JsonNode.Parse("""{"hyperresearch":{"clarify":"ask","expect_free":true}}""");
        using var initial = await host.PostAsync(Web, request.ToJsonString(), Key);
        var initialWire = await Success(initial);
        GatewayTests.AssertNoCustomDataParts(initialWire);
        var chunks = StreamParts(initialWire);
        var prompt = Assert.Single(chunks, part => (string?)part["type"] == "tool-input-available" && (string?)part["toolName"] == "ai_input_required");
        var toolCallId = (string?)prompt["toolCallId"];
        var form = prompt["input"]!;
        Assert.Equal("form", (string?)form["mode"]);
        Assert.Equal("Which species?", (string?)form["requestedSchema"]!["properties"]!["scope"]!["title"]);
        var approval = Assert.Single(chunks, part => (string?)part["type"] == "tool-approval-request" && (string?)part["toolCallId"] == toolCallId);
        var tool = new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolName"] = "ai_input_required", ["state"] = "output-available",
            ["toolCallId"] = toolCallId, ["input"] = form.DeepClone(),
            ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = true },
            ["output"] = JsonNode.Parse("""{"action":"accept","content":{"scope":"Amphibians"}}""")
        };
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "form", ["role"] = "assistant", ["parts"] = new JsonArray(tool) });
        using var continued = await host.PostAsync(Web, request.ToJsonString(), Key);
        Assert.Contains("Research report", await Success(continued));
        Assert.Single(host.Requests, call => call.Path == Runs);
        var clarification = Assert.Single(host.Requests, call => call.Path == Run + "/clarify");
        var body = clarification.Body!;
        Assert.True((bool?)body["expect_free"]);
        Assert.Null(body["clarify"]);
        Assert.Equal("scope", (string?)body["answers"]![0]!["axis"]);
        Assert.Equal("Amphibians", (string?)body["answers"]![0]!["answer"]);
        Assert.Equal("time_window", (string?)body["answers"]![1]!["axis"]);
        Assert.Equal("", (string?)body["answers"]![1]!["answer"]);

        HttpResponseMessage Admit()
        {
            admitted = true;
            return FixtureHost.Json(Queued);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_reattach_uses_the_header_cursor_even_if_the_run_already_settled(bool settled)
    {
        var streamed = false;
        await using var host = await Start(call => call.Path switch
        {
            Run => FixtureHost.Json(streamed || settled ? Done : Running),
            Run + "/events" => Events(),
            Run + "/result" => FixtureHost.Json(Result),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"hyperresearch/light","stream":true,"hyperresearch":{"run_id":"run_example","last_event_id":"4"}}
            """, Key, ("Last-Event-ID", "8"));
        var wire = await Success(response);
        Assert.Contains("Research report", wire);
        Assert.Contains("replayed event", wire);
        var events = Assert.Single(host.Requests, call => call.Path == Run + "/events");
        Assert.Equal("8", events.Headers["Last-Event-ID"]);
        Assert.All(host.Requests, call => Assert.Equal("GET", call.Method));

        HttpResponseMessage Events()
        {
            streamed = true;
            return Sse("id: 9\nevent: step\ndata: {\"title\":\"replayed event\"}\n\nid: 10\nevent: done\ndata: {}\n\n");
        }
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    public async Task Clarification_uses_each_protocols_native_tool_call(string route, bool stream)
    {
        await using var host = await Start(call => call.Path == Runs ? FixtureHost.Json(Clarifying) : throw new InvalidOperationException(call.Path));
        using var response = await host.PostAsync(route, Request(route, Model, stream).ToJsonString(), Key);
        var output = await Success(response);
        Assert.Contains(route == Chat ? "tool_calls" : "tool_use", output);
        Assert.Contains("ai_input_required", output);
        Assert.Contains("requestedSchema", output);
        Assert.Equal(Runs, Assert.Single(host.Requests).Path);
    }

    [Theory]
    [InlineData("decline", "1", "input_declined", false)]
    [InlineData("accept", "2", "input_required", true)]
    public async Task Declined_or_stale_form_never_starts_or_mutates_a_run(string action, string round, string reason, bool reprompt)
    {
        await using var host = await Start(call => call.Path == Run ? FixtureHost.Json(Clarifying) : throw new InvalidOperationException(call.Path));
        var input = new JsonObject
        {
            ["model"] = Model,
            ["input"] = new JsonArray(new JsonObject { ["type"] = "function_call_output", ["call_id"] = $"call_hyperresearch_clarify_{round}_run_example",
                ["output"] = $$$"""{"action":"{{{action}}}","content":{}}""" })
        };
        using var response = await host.PostAsync(Responses, input.ToJsonString(), Key);
        var wire = await Success(response);
        Assert.Contains(reason, wire);
        Assert.Equal(reprompt, wire.Contains("ai_input_required", StringComparison.Ordinal));
        Assert.Equal("GET", Assert.Single(host.Requests).Method);
    }

    [Fact]
    public async Task Receipt_reattaches_read_only_but_new_user_text_starts_a_new_run()
    {
        await using var host = await Start(call => call.Path switch
        {
            Runs => FixtureHost.Json(Queued),
            Run => FixtureHost.Json(Done),
            Run + "/result" => FixtureHost.Json(Result),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var initial = await host.PostAsync(Responses, Request(Responses, Model, false).ToJsonString(), Key);
        var receipt = Assert.Single(JsonNode.Parse(await Success(initial))!["output"]!.AsArray(), item => (string?)item!["name"] == "hyperresearch_run");
        var input = new JsonArray(receipt!.DeepClone());
        var request = new JsonObject { ["model"] = Model, ["input"] = input };
        using var attached = await host.PostAsync(Responses, request.ToJsonString(), Key);
        Assert.Contains("Research report", await Success(attached));
        Assert.Single(host.Requests, call => call.Path == Runs);
        input.Add(JsonNode.Parse("""{"role":"user","content":"Research a different question."}"""));
        using var next = await host.PostAsync(Responses, request.ToJsonString(), Key);
        Assert.Contains("Research report", await Success(next));
        Assert.Equal(2, host.Requests.Count(call => call.Path == Runs));
    }

    [Fact]
    public async Task Price_change_is_returned_without_retrying_a_billable_write()
    {
        await using var host = await Start(call => FixtureHost.Json("""
            {"error":{"code":"price_changed","request_id":"req_fixture","price_cents":900}}
            """, HttpStatusCode.Conflict));
        using var response = await host.PostAsync(Responses, """
            {"model":"hyperresearch/light","input":"A focused question","hyperresearch":{"expect_free":true}}
            """, Key);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadAsStringAsync();
        Assert.Contains("price_changed", error);
        Assert.Contains("900", error);
        Assert.True((bool?)Assert.Single(host.Requests).Body!["expect_free"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddHyperresearch(), additionalHttpClients: ["hyperresearch"]);

    private static HttpResponseMessage Sse(string wire) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(wire, Encoding.UTF8, "text/event-stream")
    };
}
