using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.SproutsData;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class SproutsDataTests
{
    private const string Runs = "/v1/agents/runs";
    private const string Run = Runs + "/run_example";
    private const string Events = Run + "/events";
    private const string Results = Run + "/results";
    private const string Model = "sproutsdata/agent-run";
    private const string Responses = "/v1/responses";
    private const string Chat = "/v1/chat/completions";
    private const string Messages = "/v1/messages";
    private const string Web = "/api/chat";
    private const string Secret = "fixture-sproutsdata-secret";
    private static readonly (string, string) Key = ("x-sproutsdata-key", Secret);

    private const string Pending = """{"run_id":"run_example","status":"pending","meta":{"request_id":"req_create"}}""";
    private const string Completed = """
        {"run_id":"run_example","status":"completed","charged_usd":"0.085","summary":"Matched European companies.",
         "progress":{"stage":"done","percent":100,"rows":2},"insights":[{"claim":"Revenue increased"}]}
        """;
    private const string Page = """
        {"partial":false,"total":2,"has_more":true,"next_cursor":"signed+page/1=","results":[{"company":"Fixture AG","revenue":null}],
         "columns":[{"name":"revenue","source":"web"}],"coverage":{"enumerated":2,"universe":2,"universe_is_exact":true},"api_key":"fixture-sproutsdata-secret"}
        """;
    private const string Partial = """
        {"partial":true,"total":1,"has_more":false,"next_cursor":"signed+partial/1=","results":[{"company":"Fixture AG","revenue":null}]}
        """;

    [Fact]
    public async Task Models_list_the_single_agent_without_calling_upstream()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Static discovery must not call upstream."));
        using var response = await host.GetAsync("/v1/models", Key);
        var models = JsonNode.Parse(await Success(response))!["data"]!.AsArray();
        Assert.Single(models, item => (string?)item?["id"] == Model);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Chat, false)]
    [InlineData(Messages, false)]
    [InlineData(Responses, true)]
    [InlineData(Chat, true)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task Routes_start_once_and_return_run_outcome_and_native_page(string route, bool stream)
    {
        await using var host = await Start(call => call.Path switch
        {
            Runs => FixtureHost.Json(Pending, HttpStatusCode.Accepted),
            Events => Sse("id: 1\nevent: run.done\ndata: {}\n\n"),
            Run => FixtureHost.Json(Completed),
            Results + "?limit=1" => FixtureHost.Json(Page),
            _ => throw new InvalidOperationException(call.Path)
        });
        var request = Request(route, Model, stream);
        request[route == Web ? "providerMetadata" : "providerOptions"] = JsonNode.Parse("""
            {"sproutsdata":{"category":"company","effort":"auto","criteria":["Raised Series B"],"enrichments":["revenue"],"exclusion":["existing_id"],"limit":1}}
            """);
        using var response = await host.PostAsync(route, request.ToJsonString(), Key, ("Idempotency-Key", "do-not-forward"));
        var wire = await Success(response);
        Assert.Contains("Matched European companies", wire);
        Assert.Contains("Fixture AG", wire);
        Assert.Contains("0.085", wire);
        Assert.Contains("next_cursor", wire);
        Assert.DoesNotContain(Secret, wire);
        var create = Assert.Single(host.Requests, call => call.Method == "POST");
        Assert.Equal(Runs, create.Path);
        Assert.Equal("api.sproutsdata.ai", create.Host);
        Assert.False(create.Headers.ContainsKey("Idempotency-Key"));
        Assert.False(create.Headers.ContainsKey("Authorization"));
        Assert.All(host.Requests, call => Assert.Equal(Secret, call.Headers["X-API-Key"]));
        Assert.Equal("hello", (string?)create.Body!["query"]);
        Assert.Equal("auto", (string?)create.Body["effort"]);
        Assert.Equal("Raised Series B", (string?)create.Body["criteria"]?[0]);
        Assert.Equal("revenue", (string?)create.Body["enrichments"]?[0]);
        Assert.Equal("existing_id", (string?)create.Body["exclusion"]?[0]);
        Assert.Null(create.Body["limit"]);
        Assert.Null(create.Body["model"]);
        Assert.Equal(stream, host.Requests.Any(call => call.Path == Events && call.Stream));
    }

    [Fact]
    public async Task Web_uses_last_event_id_on_reattach_and_advances_it_on_reconnect()
    {
        var connections = 0;
        await using var host = await Start(call => call.Path switch
        {
            Run => FixtureHost.Json(connections < 2 ? """{"run_id":"run_example","status":"running"}""" : Completed),
            Events => ++connections == 1
                ? Sse(": heartbeat\n\nid: 8\nevent: rows.preliminary\ndata: {\"rows\":1}\n\n")
                : Sse("id: 8\nevent: progress\ndata: {\"stage\":\"duplicate\"}\n\nid: 9\nevent: progress\ndata: {\"stage\":\"filling\",\"percent\":null,\n"
                    + "data: \"rows\":2}\n\nid: 10\nevent: run.done\ndata: {}\n\n"),
            Results => FixtureHost.Json(Page),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var response = await host.PostAsync(Web, """
            {"model":"sproutsdata/agent-run","messages":[{"id":"resume","role":"user","parts":[{"type":"text","text":"Resume this run."}]}],
             "providerMetadata":{"sproutsdata":{"run_id":"run_example","last_event_id":"4"}}}
            """, Key, ("Last-Event-ID", "7"));
        var wire = await Success(response);
        Assert.Contains(ProviderProgress(wire, "sproutsdata"), part => (string?)part["event"]?["type"] == "rows.preliminary");
        Assert.Contains(ProviderProgress(wire, "sproutsdata"), part => (string?)part["event"]?["data"]?["stage"] == "filling");
        Assert.DoesNotContain("duplicate", wire);
        Assert.Contains(StreamParts(wire), part => (string?)part["type"] == "tool-output-available"
            && part["providerExecuted"]?.GetValue<bool>() == true && (string?)part["output"]?["last_event_id"] == "10");
        Assert.Equal(new[] { "7", "8" }, host.Requests.Where(call => call.Path == Events).Select(call => call.Headers["Last-Event-ID"]));
        Assert.All(host.Requests, call => Assert.Equal("GET", call.Method));
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Web)]
    public async Task Results_replay_the_run_and_partial_cursor_without_starting_again(string route)
    {
        await using var host = await Start(call => call.Path switch
        {
            Results => FixtureHost.Json(Partial),
            Results + "?cursor=signed%2Bpartial%2F1%3D&limit=2" => FixtureHost.Json(Page),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var first = await host.PostAsync(route, Action(route, """{"operation":"results","run_id":"run_example"}""").ToJsonString(), Key);
        var wire = await Success(first);
        Assert.Contains("signed", wire);
        var replay = Action(route, """{"operation":"results","limit":2}""");
        AddReceiptHistory(route, replay, wire);
        using var second = await host.PostAsync(route, replay.ToJsonString(), Key);
        Assert.Contains("universe_is_exact", await Success(second));
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, call => Assert.Equal("GET", call.Method));

        var restartPage = Action(route, """{"operation":"results","cursor":null}""");
        AddReceiptHistory(route, restartPage, wire);
        using var restartedPage = await host.PostAsync(route, restartPage.ToJsonString(), Key);
        Assert.Contains("Fixture AG", await Success(restartedPage));
        Assert.Equal(Results, host.Requests.Last().Path);
    }

    [Fact]
    public async Task Start_status_list_and_cancel_are_explicit_single_requests()
    {
        await using var host = await Start(call => (call.Method, call.Path) switch
        {
            ("POST", Runs) => FixtureHost.Json(Pending, HttpStatusCode.Accepted),
            ("GET", Run) => FixtureHost.Json("""{"run_id":"run_example","status":"future","progress":{"stage":"other","percent":null}}"""),
            ("GET", Runs + "?limit=20") => FixtureHost.Json("""{"results":[{"run_id":"run_example","status":"pending"}],"has_more":false}"""),
            ("POST", Run + "/cancel") => FixtureHost.Json(Completed),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var start = await host.PostAsync(Responses, Action(Responses, """{"operation":"start","query":"Companies in Europe"}""").ToJsonString(), Key);
        var wire = await Success(start);
        Assert.Contains("req_create", wire);
        Assert.Single(host.Requests);
        Assert.Null(host.Requests.First().Body!["effort"]);

        var get = Action(Responses, """{"operation":"get"}""");
        AddReceiptHistory(Responses, get, wire);
        using var read = await host.PostAsync(Responses, get.ToJsonString(), Key);
        var metadata = JsonNode.Parse(await Success(read))!["providerMetadata"]!["sproutsdata"];
        Assert.Equal("pending", (string?)metadata?["status"]);
        Assert.Equal("other", (string?)metadata?["run"]?["progress"]?["stage"]);

        using var list = await host.PostAsync(Responses, Action(Responses, """{"operation":"list","limit":20}""").ToJsonString(), Key);
        Assert.Contains("sproutsdata_list_runs", await Success(list));
        using var cancel = await host.PostAsync(Responses, Action(Responses, """{"operation":"cancel","run_id":"run_example"}""").ToJsonString(), Key);
        Assert.Contains("0.085", await Success(cancel));
        Assert.Equal(4, host.Requests.Count);
        Assert.Null(host.Requests.Last().Body);
    }

    [Fact]
    public async Task Chat_trailing_receipt_reattaches_instead_of_repeating_the_original_query()
    {
        await using var host = await Start(call => (call.Method, call.Path) switch
        {
            ("POST", Runs) => FixtureHost.Json(Pending, HttpStatusCode.Accepted),
            ("GET", Run) => FixtureHost.Json(Completed),
            ("GET", Results) => FixtureHost.Json(Page),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var start = await host.PostAsync(Chat, Action(Chat, """{"operation":"start"}""").ToJsonString(), Key);
        var history = Request(Chat, Model, false);
        history["messages"]!.AsArray().Add(JsonNode.Parse(await Success(start))!["choices"]![0]!["message"]!.DeepClone());
        using var replay = await host.PostAsync(Chat, history.ToJsonString(), Key);
        Assert.Contains("Fixture AG", await Success(replay));
        Assert.Single(host.Requests, call => call.Method == "POST");

        history["messages"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","content":"A different question"}"""));
        using var newQuery = await host.PostAsync(Chat, history.ToJsonString(), Key);
        await Success(newQuery);
        Assert.Equal("A different question", (string?)host.Requests.Last(call => call.Method == "POST").Body?["query"]);
    }

    [Fact]
    public async Task Streaming_reattach_replays_events_even_after_the_run_settles()
    {
        await using var host = await Start(call => call.Path switch
        {
            Run => FixtureHost.Json(Completed),
            Events => Sse("id: 10\nevent: run.done\ndata: {\"status\":\"completed\"}\n\n"),
            Results => FixtureHost.Json(Page),
            _ => throw new InvalidOperationException(call.Path)
        });
        using var replay = await host.PostAsync(Responses, """
            {"model":"sproutsdata/agent-run","stream":true,"sproutsdata":{"run_id":"run_example","last_event_id":"9"}}
            """, Key);
        var wire = await Success(replay);
        Assert.Contains("run.done", wire);
        Assert.Contains("Fixture AG", wire);
        Assert.Equal("9", Assert.Single(host.Requests, call => call.Path == Events).Headers["Last-Event-ID"]);
        Assert.All(host.Requests, call => Assert.Equal("GET", call.Method));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task Ambiguous_start_is_never_retried(HttpStatusCode expected)
    {
        await using var host = await Start(_ => expected == HttpStatusCode.BadGateway
            ? throw new HttpRequestException("Connection lost.") : FixtureHost.Json("""{"error":{"code":"upstream.timeout"}}""", expected));
        using var response = await host.PostAsync(Responses, Request(Responses, Model, false).ToJsonString(), Key);
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("false", response.Headers.GetValues("x-should-retry").Single());
        Assert.Contains("List runs before starting again", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired, "credits.insufficient")]
    [InlineData(HttpStatusCode.TooManyRequests, "quota.concurrency_exceeded")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "credits.unavailable")]
    public async Task Start_rejections_preserve_the_native_code_without_retrying(HttpStatusCode status, string code)
    {
        await using var host = await Start(_ =>
        {
            var response = FixtureHost.Json($$$"""{"error":{"code":"{{{code}}}"}}""", status);
            if (status != HttpStatusCode.PaymentRequired) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(3));
            return response;
        });
        using var response = await host.PostAsync(Responses, Request(Responses, Model, false).ToJsonString(), Key);
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(code, body);
        Assert.DoesNotContain("may have started", body);
        if (status != HttpStatusCode.PaymentRequired) Assert.Equal(TimeSpan.FromSeconds(3), response.Headers.RetryAfter?.Delta);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("list", HttpStatusCode.NotImplemented, "not_implemented")]
    [InlineData("results", HttpStatusCode.Gone, "agents.results_expired")]
    [InlineData("results", HttpStatusCode.ServiceUnavailable, "credits.unavailable")]
    public async Task Explicit_reads_surface_documented_errors(string operation, HttpStatusCode status, string code)
    {
        await using var host = await Start(_ =>
        {
            var response = FixtureHost.Json($$$"""{"error":{"code":"{{{code}}}"}}""", status);
            if (status == HttpStatusCode.ServiceUnavailable) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(3));
            return response;
        });
        var opts = new JsonObject { ["operation"] = operation, ["run_id"] = operation == "list" ? null : "run_example" };
        using var response = await host.PostAsync(Responses, Action(Responses, opts.ToJsonString()).ToJsonString(), Key);
        Assert.Equal(status, response.StatusCode);
        Assert.Contains(code, await response.Content.ReadAsStringAsync());
        if (status == HttpStatusCode.ServiceUnavailable) Assert.Equal(TimeSpan.FromSeconds(3), response.Headers.RetryAfter?.Delta);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("""{"query":"find companies","category":"invalid"}""")]
    [InlineData("""{"query":"find companies","criteria":[false]}""")]
    [InlineData("""{"operation":"get","run_id":"../other"}""")]
    [InlineData("""{"operation":"results","run_id":"run_example","limit":101}""")]
    public async Task Invalid_native_options_do_not_reach_upstream(string options)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Invalid options must not be forwarded."));
        using var response = await host.PostAsync(Responses, Action(Responses, options).ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static JsonObject Action(string route, string options)
    {
        var request = Request(route, Model, false);
        if (route == Responses) request.Remove("input");
        request[route == Web ? "providerMetadata" : "providerOptions"] = new JsonObject { ["sproutsdata"] = JsonNode.Parse(options) };
        return request;
    }

    private static void AddReceiptHistory(string route, JsonObject request, string wire)
    {
        if (route == Web)
        {
            var start = StreamParts(wire).Single(part => (string?)part["type"] == "tool-input-available" && (string?)part["toolName"] == "sproutsdata_run");
            var output = StreamParts(wire).Single(part => (string?)part["type"] == "tool-output-available" &&
                (string?)part["toolCallId"] == (string?)start["toolCallId"]);
            request["messages"] = new JsonArray(new JsonObject { ["id"] = "old", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
            {
                ["type"] = "dynamic-tool", ["toolName"] = "sproutsdata_run", ["state"] = "output-available", ["providerExecuted"] = true,
                ["toolCallId"] = start["toolCallId"]!.DeepClone(), ["input"] = start["input"]!.DeepClone(), ["output"] = output["output"]!.DeepClone()
            }) });
            return;
        }

        var result = JsonNode.Parse(wire)!;
        if (route == Responses)
            request["input"] = new JsonArray(result["output"]!.AsArray().First(item => (string?)item?["name"] == "sproutsdata_run")!.DeepClone());
        else if (route == Chat)
            request["messages"] = new JsonArray(result["choices"]![0]!["message"]!.DeepClone());
        else request["messages"] = new JsonArray(new JsonObject { ["role"] = "assistant", ["content"] = result["content"]!.DeepClone() });
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddSproutsData(), additionalHttpClients: ["sproutsdata"]);

    private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
}
