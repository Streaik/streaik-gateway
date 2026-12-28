using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.DecisionsAPI;

namespace Streaik.Gateway.Tests;

public sealed class HostedModelSelectionTests
{
    private const string Responses = "/v1/responses";
    private const string Chat = "/api/chat";
    private const string Messages = "/v1/messages";
    private const string Completions = "/v1/chat/completions";
    private const string Selector = "openai/gpt-6-luna";
    private const string OpenAIModel = "openai/gpt-4.1-mini";
    private const string Claude = "anthropic/claude-sonnet-4-6";
    private const string Models = """["openai/gpt-4.1-mini","anthropic/claude-sonnet-4-6"]""";
    private static readonly (string, string)[] Headers =
    [
        ("Authorization", "Bearer selector-key"), ("X-Anthropic-Key", "answer-key"),
        ("Anthropic-Version", "2023-06-01"), ("X-Fireworks-Key", "do-not-query")
    ];

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Completions, false)]
    public async Task Selects_once_using_catalog_metadata_and_runs_the_selected_route(string path, bool stream)
    {
        await using var host = await StartAsync(request => request.Path switch
        {
            "/v1/decisions" => Choice(Claude),
            "/v1/messages" => FixtureHost.Reply(request),
            _ => Catalog(request)
        });

        var candidatesWithDualUseModel = Models.Replace(OpenAIModel, Selector, StringComparison.Ordinal);
        using var response = await host.PostAsync(path, Turn(path, models: candidatesWithDualUseModel, stream: stream, addFunction: true), Headers);
        var result = await GatewayTests.Success(response);
        if (!stream) Assert.Equal(Claude, (string?)JsonNode.Parse(result)!["model"]);
        else
        {
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains(path == Chat ? "\"type\":\"finish\"" : "response.completed", result);
            Assert.Contains($"\"model\":\"{Claude}\"", result);
        }
        Assert.DoesNotContain("select_model", result);
        Assert.Equal(new[] { "/v1/models", "/v1/models?limit=1000&lifecycle%5B%5D=active", "/v1/decisions", "/v1/messages" }, host.Requests.Select(r => r.Path));

        var decision = Assert.Single(host.Requests, request => request.Path == "/v1/decisions");
        Assert.Equal("Bearer selector-key", decision.Headers["Authorization"]);
        Assert.DoesNotContain("x-anthropic-key", decision.Headers.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("gpt-6-luna", (string?)decision.Body!["model"]);
        var input = JsonNode.Parse((string)decision.Body["input"]!)!.AsArray();
        Assert.Equal("Help with the latest request", (string?)Assert.Single(input)!["text"]);
        var question = Assert.Single(decision.Body["questions"]!.AsArray())!;
        Assert.Equal("choice", (string?)question["type"]);
        var candidates = question["choices"]!.AsArray();
        Assert.Equal(new[] { Selector, Claude }, candidates.Select(candidate => (string)candidate!["value"]!));
        var openAI = JsonNode.Parse((string)candidates[0]!["description"]!)!;
        Assert.Equal("Catalog Luna", (string?)openAI["name"]);
        Assert.Equal("Fast model description", (string?)openAI["description"]);
        Assert.Equal(64000, (int?)openAI["contextWindow"]);
        Assert.Equal(4096, (int?)openAI["maxTokens"]);
        Assert.Equal("language", (string?)openAI["type"]);
        Assert.Equal(0.0000005m, (decimal?)openAI["pricing"]!["output"]);
        var claude = JsonNode.Parse((string)candidates[1]!["description"]!)!;
        Assert.Equal("Catalog Claude", (string?)claude["name"]);
        Assert.Equal(0.0123m, (decimal?)claude["pricing"]!["output"]);

        var inference = Assert.Single(host.Requests, request => request.Path == "/v1/messages");
        Assert.Equal("answer-key", inference.Headers["x-api-key"]);
        Assert.False(inference.Headers.ContainsKey("Authorization"));
        Assert.Equal("claude-sonnet-4-6", (string?)inference.Body!["model"]);
        Assert.Equal("lookup", (string?)Assert.Single(inference.Body["tools"]!.AsArray())!["name"]);
    }

    [Fact]
    public async Task Same_provider_candidates_share_one_catalog_and_use_the_original_bearer_for_answering()
    {
        await using var host = await StartAsync(request => request.Path switch
        {
            "/v1/decisions" => Choice(OpenAIModel),
            "/v1/responses" => FixtureHost.Reply(request),
            _ => Catalog(request)
        });
        using var response = await host.PostAsync(Responses, Turn(Responses, models: """["openai/gpt-6-luna","openai/gpt-4.1-mini"]"""), Headers);
        Assert.Equal(OpenAIModel, (string?)JsonNode.Parse(await GatewayTests.Success(response))!["model"]);
        Assert.Equal(new[] { "/v1/models", "/v1/decisions", "/v1/responses" }, host.Requests.Select(request => request.Path));
        var inference = Assert.Single(host.Requests, request => request.Path == "/v1/responses");
        Assert.Equal("Bearer selector-key", inference.Headers["Authorization"]);
        Assert.Equal("gpt-4.1-mini", (string?)inference.Body!["model"]);
        Assert.Null(inference.Body["tools"]);
    }

    [Theory]
    [InlineData(Responses, "[]")]
    [InlineData(Chat, "null")]
    [InlineData(Responses, "[\"openai/gpt-4.1-mini\"]")]
    [InlineData(Chat, "[\"openai/gpt-4.1-mini\",\"OpenAI/gpt-4.1-mini\"]")]
    [InlineData(Responses, "[\"gpt-4.1-mini\",\"openai/gpt-6-luna\"]")]
    [InlineData(Chat, "[12,\"openai/gpt-6-luna\"]")]
    public async Task Invalid_model_lists_fail_before_catalog_requests(string path, string models)
    {
        await using var host = await StartAsync();
        using var response = await host.PostAsync(path, Turn(path, models: models), Headers);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Chat)]
    public async Task Rejects_duplicate_selectors_and_unrecognized_options(string path)
    {
        await using var host = await StartAsync();
        var body = JsonNode.Parse(Turn(path))!;
        var tools = body["tools"]!.AsArray();
        tools.Add(tools[0]!.DeepClone());
        using var duplicate = await host.PostAsync(path, body.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        tools.RemoveAt(1);
        var options = path == Chat ? tools[0]!["inputSchema"]!["select_model"]! : tools[0]!;
        options["allowed_callers"] = new JsonArray("direct");
        using var extra = await host.PostAsync(path, body.ToJsonString(), Headers);
        Assert.Equal(HttpStatusCode.BadRequest, extra.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Disabled_hosted_tools_do_not_trigger_lookups()
    {
        await using var host = await FixtureHost.StartAsync();
        using var response = await host.PostAsync(Responses, Turn(Responses), Headers);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("openai/gpt-4.1-mini", false)]
    [InlineData(Selector, true)]
    public async Task Unavailable_selector_or_candidate_prevents_inference(string model, bool missingCandidate)
    {
        await using var host = await StartAsync();
        var headers = missingCandidate ? Headers.Where(header => header.Item1 != "X-Anthropic-Key").ToArray() : Headers;
        using var response = await host.PostAsync(Responses, Turn(Responses, model: model), headers);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains(missingCandidate ? "candidate is not available" : "available as a Decisions model", await response.Content.ReadAsStringAsync());
        Assert.All(host.Requests, request => Assert.Equal("GET", request.Method));
        Assert.DoesNotContain(host.Requests, request => request.Host == "api.anthropic.com");
    }

    [Theory]
    [InlineData("span-01", false)]
    [InlineData("span-01-lite", false)]
    [InlineData("span-01-lite:free", false)]
    [InlineData("span-02", true)]
    public async Task Only_Choice_capable_DecisionsApi_Span_models_can_select_a_model(string model, bool supportsChoice)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/systemone" => FixtureHost.Json("""
                {"code":0,"data":{"result":{"model":"respan/span-02","answers":{"select_model":{
                "type":"choice","choice":"option-1","probabilities":{"option-0":0,"option-1":1},"confidence":1}}}}}
                """),
            "/v1/messages" => FixtureHost.Reply(request),
            _ => Catalog(request)
        }, services => services.AddStreaikHostedTools().AddDecisionsApi(), additionalHttpClients: ["decisionsapi"]);
        using var response = await host.PostAsync(Responses, Turn(Responses, model: $"decisionsapi/respan/{model}"),
            [.. Headers, ("X-OpenAI-Key", "selector-key")]);
        if (!supportsChoice)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Empty(host.Requests);
            return;
        }

        Assert.Equal(Claude, (string?)JsonNode.Parse(await GatewayTests.Success(response))!["model"]);
        var decision = Assert.Single(host.Requests, request => request.Path == "/v1/systemone");
        Assert.Equal("decisions-api.dev", decision.Host);
        Assert.Equal("respan/span-02", (string?)decision.Body!["model"]);
        Assert.Equal("choice", (string?)decision.Body["questions"]!["select_model"]!["type"]);
    }

    [Theory]
    [InlineData("""{"type":"refusal","name":"select_model"}""", HttpStatusCode.UnprocessableEntity)]
    [InlineData("""{"type":"choice","name":"select_model","choice":"openai/other","confidence":1,"probabilities":[]}""", HttpStatusCode.BadGateway)]
    public async Task A_decision_without_an_offered_model_never_dispatches_inference(string answer, HttpStatusCode status)
    {
        await using var host = await StartAsync(request => request.Path == "/v1/decisions"
            ? FixtureHost.Json($$$"""{"model":"gpt-6-luna","answers":[{{{answer}}}],"usage":{"input_tokens":9,"output_tokens":0,"total_tokens":9}}""")
            : Catalog(request));
        using var response = await host.PostAsync(Chat, Turn(Chat), Headers);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("/v1/decisions", Assert.Single(host.Requests, request => request.Method == "POST").Path);
    }

    [Theory]
    [InlineData(Responses)]
    [InlineData(Chat)]
    public async Task Requests_without_the_marker_never_list_models_or_call_decisions(string path)
    {
        await using var host = await StartAsync(request =>
        {
            // An ordinary function with this name isn't a hosted directive.
            Assert.Contains("select_model", request.RawBody);
            return FixtureHost.Reply(request);
        });
        var body = JsonNode.Parse(Turn(path, model: OpenAIModel, addFunction: true))!;
        var tools = body["tools"]!.AsArray();
        tools.RemoveAt(0);
        tools[0]!["name"] = "select_model";
        using var response = await host.PostAsync(path, body.ToJsonString(), Headers);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Equal("/v1/responses", Assert.Single(host.Requests).Path);
    }

    private static Task<FixtureHost> StartAsync(Func<FixtureHost.UpstreamRequest, HttpResponseMessage>? upstream = null)
        => FixtureHost.StartAsync(upstream ?? Catalog, services => services.AddStreaikHostedTools(), decisions: true);

    private static HttpResponseMessage Catalog(FixtureHost.UpstreamRequest request) => request.Path switch
    {
        "/v1/models" when request.Host == "api.openai.com" && request.Headers["Authorization"] == "Bearer selector-key" => FixtureHost.Json("""
            {"data":[{"id":"gpt-6-luna","type":"language","name":"Catalog Luna",
              "description":"Fast model description","context_window":64000,"max_tokens":4096},{"id":"gpt-4.1-mini"}]}
            """),
        "/v1/models?limit=1000&lifecycle%5B%5D=active" when request.Host == "api.anthropic.com" && request.Headers["x-api-key"] == "answer-key" => FixtureHost.Json("""
            {"data":[{"id":"claude-sonnet-4-6","name":"Catalog Claude","pricing":{"input":0.004,"output":0.0123}}],
              "has_more":true,"last_id":"not-required"}
            """),
        "/v1/agents?order=desc&limit=100" => FixtureHost.Reply(request),
        _ => throw new InvalidOperationException($"Unexpected request {request.Host}{request.Path}")
    };

    private static HttpResponseMessage Choice(string model) => FixtureHost.Json($$$"""
        {"model":"gpt-6-luna","answers":[{"type":"choice","name":"select_model","choice":"{{{model}}}","confidence":1,"probabilities":[]}],
         "usage":{"input_tokens":9,"output_tokens":0,"total_tokens":9}}
        """);

    private static string Turn(string path, string model = Selector, string models = Models, bool stream = false, bool addFunction = false)
    {
        var selector = path switch
        {
            Chat => $$$$"""{"name":"select_model","inputSchema":{"type":"object","select_model":{"models":{{{{models}}}}}}}""",
            Messages => $$$$"""{"name":"select_model","input_schema":{"type":"object","select_model":{"models":{{{{models}}}}}}}""",
            Completions => $$$$$"""{"type":"function","function":{"name":"select_model","parameters":{"type":"object","select_model":{"models":{{{{{models}}}}}}}}}""",
            _ => $$"""{"name":"select_model","type":"select_model","models":{{models}}}"""
        };
        var function = !addFunction ? "" : path switch
        {
            Chat => """,{"name":"lookup","inputSchema":{"type":"object","properties":{}}}""",
            Messages => """,{"name":"lookup","input_schema":{"type":"object","properties":{}}}""",
            Completions => """,{"type":"function","function":{"name":"lookup","parameters":{"type":"object","properties":{}}}}""",
            _ => """,{"name":"lookup","type":"function","parameters":{"type":"object","properties":{}}}"""
        };
        if (path is Messages or Completions)
            return $$"""{"model":"{{model}}","messages":[{"role":"user","content":"Help with the latest request"}],"max_tokens":64,"tools":[{{selector}}{{function}}]}""";
        return path == Chat
            ? $$"""{"model":"{{model}}","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"Help with the latest request"}]}],"maxOutputTokens":64,"tools":[{{selector}}{{function}}]}"""
            : $$"""{"model":"{{model}}","input":"Help with the latest request","max_output_tokens":64,"stream":{{(stream ? "true" : "false")}},"tools":[{{selector}}{{function}}]}""";
    }
}
