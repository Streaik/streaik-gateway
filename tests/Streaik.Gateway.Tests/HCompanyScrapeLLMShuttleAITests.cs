using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Providers.HCompany;
using Streaik.Providers.ScrapeLLM;
using Streaik.Providers.ShuttleAI;

namespace Streaik.Gateway.Tests;

public sealed class HCompanyScrapeLLMShuttleAITests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Session = "/api/v2/sessions/run_123";
    private const string Future = "[null,false,{\"precision\":12345678901234567890.12345}]";
    private const string Tool = """{"id":"tool_123","tool_name":"status_lookup","args":{"location":"A"},"future":"original"}""";
    private static readonly (string, string) HCompany = Key("hcompany");
    private static readonly (string, string) ScrapeLLM = Key("scrapellm");
    private static readonly (string, string) ShuttleAI = Key("shuttleai");

    [Fact]
    public async Task Discovery_uses_the_two_hcompany_catalogs_the_static_scrapers_and_the_public_shuttle_catalog()
    {
        await using var host = await Start(Catalogs);
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Read(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", HCompany, ScrapeLLM, ShuttleAI);
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!, row => row!);
        Assert.Equal(128000, (int?)models["hcompany/holo"]["context_window"]);
        Assert.Equal(2048, (int?)models["hcompany/holo"]["max_tokens"]);
        Assert.Contains("agent", models["hcompany/agent/Fixture"]["tags"]!.ToJsonString());
        Assert.DoesNotContain("hcompany/disabled", models.Keys);
        Assert.Equal(7, models.Keys.Count(id => id.StartsWith("scrapellm/", StringComparison.Ordinal)));
        Assert.Contains("shuttleai/vendor/Model", models.Keys);
        Assert.All(host.Requests.Where(r => r.Host.EndsWith(".hcompany.ai")), r => Assert.Equal("Bearer " + HCompany.Item2, r.Headers["Authorization"]));
        Assert.Empty(Assert.Single(host.Requests, r => r.Host == "api.shuttleai.com").Headers);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData("shuttleai", Chat, false)]
    [InlineData("shuttleai", Responses, true)]
    [InlineData("shuttleai", Messages, false)]
    [InlineData("shuttleai", Vercel, true)]
    [InlineData("hcompany", Chat, true)]
    [InlineData("hcompany", Responses, false)]
    [InlineData("hcompany", Messages, true)]
    [InlineData("hcompany", Vercel, true)]
    public async Task Compatible_chat_routes_forward_native_options_and_pick_the_correct_upstream(string provider, string route, bool stream)
    {
        await using var host = await Start(request => request.Method == "GET" ? Catalogs(request) : FixtureHost.Reply(request));
        var model = provider == "hcompany" ? "holo" : "vendor/Model";
        var payload = GatewayTests.Request(route, provider + "/" + model, stream);
        var options = JsonNode.Parse($$"""{"model":"forged","stream":false,"authorization":"forged","future":{{Future}}}""");
        if (route == Vercel) payload["providerMetadata"] = new JsonObject { [provider] = options };
        else payload[provider] = options;
        var key = Key(provider);
        using var response = await host.PostAsync(route, payload.ToJsonString(), key);
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello", result);
        Assert.Contains("future_response", result);
        var wire = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(Chat, wire.Path);
        Assert.Equal(provider == "hcompany" ? "api.hcompany.ai" : "api.shuttleai.com", wire.Host);
        Assert.Equal("Bearer " + key.Item2, wire.Headers["Authorization"]);
        Assert.Equal(model, (string?)wire.Body!["model"]);
        Assert.Equal(stream, (bool?)wire.Body["stream"] ?? false);
        Assert.Equal(Future, wire.Body["future"]!.ToJsonString());
        Assert.Null(wire.Body["authorization"]);
    }

    [Fact]
    public async Task Holo_maps_json_schema_to_structured_outputs_without_overwriting_native_options()
    {
        await using var host = await Start(request => request.Method == "GET" ? Catalogs(request) : FixtureHost.Reply(request));
        using var response = await host.PostAsync(Chat, """
            {"model":"hcompany/holo","messages":[{"role":"user","content":"hi"}],
             "response_format":{"type":"json_schema","json_schema":{"name":"answer","schema":{"type":"object"}}}}
            """, HCompany);
        await GatewayTests.Success(response);
        var wire = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Null(wire.Body!["response_format"]);
        Assert.Equal("object", (string?)wire.Body["structured_outputs"]!["json"]!["type"]);
        using var conflict = await host.PostAsync(Chat, """
            {"model":"hcompany/holo","messages":[{"role":"user","content":"hi"}],
             "tools":[{"type":"function","function":{"name":"lookup"}}],"hcompany":{"structured_outputs":{"json":{}}}}
            """, HCompany);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, conflict.StatusCode);
    }

    [Theory]
    [InlineData(Chat, false, "chatgpt", "chatgpt")]
    [InlineData(Responses, true, "google-ai-mode", "google_ai_mode")]
    [InlineData(Messages, false, "amazon-rufus", "amazon_rufus")]
    [InlineData(Vercel, true, "perplexity", "perplexity")]
    public async Task ScrapeLLM_maps_scrapers_and_citations_and_keeps_raw_usage_without_credentials(string route, bool stream, string model, string scraper)
    {
        await using var host = await Start(request => request.Host == "api.scrapellm.com" ? FixtureHost.Json($$"""
            {"result":"plain","result_markdown":"Answer with sources","products":[{"title":"Widget","url":"https://example.com/product","asin":"P42"}],
             "sources":[{"url":"https://example.com/source","title":"Evidence"}],"credits_used":2,"cached":false,
             "future":{{Future}},"authorization":"{{ScrapeLLM.Item2}}"}
            """) : Catalogs(request));
        var payload = GatewayTests.Request(route, "scrapellm/" + model, stream);
        var options = JsonNode.Parse("""{"country":"NL","prompt":"forged","custom_flag":false,"api_key":"forged","precision":12345678901234567890.12345}""");
        if (route == Vercel) payload["providerMetadata"] = new JsonObject { ["scrapellm"] = options };
        else payload["scrapellm"] = options;
        using var response = await host.PostAsync(route, payload.ToJsonString(), ScrapeLLM);
        var result = await GatewayTests.Success(response);
        Assert.Contains(scraper == "amazon_rufus" ? "Widget" : "Answer with sources", result);
        Assert.Contains("https://example.com/source", result);
        Assert.Contains("credits_used", result);
        Assert.Contains(Future, result);
        Assert.DoesNotContain(ScrapeLLM.Item2, result);
        var wire = Assert.Single(host.Requests, request => request.Host == "api.scrapellm.com");
        Assert.Equal("GET", wire.Method);
        Assert.StartsWith($"/scrapers/{scraper}?", wire.Path);
        var query = QueryHelpers.ParseQuery(wire.Path[(wire.Path.IndexOf('?') + 1)..]);
        Assert.NotEmpty(query["prompt"].ToString());
        Assert.NotEqual("forged", query["prompt"].ToString());
        Assert.Equal("NL", query["country"].ToString());
        Assert.Equal("false", query["custom_flag"].ToString());
        Assert.Equal("12345678901234567890.12345", query["precision"].ToString());
        Assert.False(query.ContainsKey("api_key"));
        Assert.Equal(scraper == "chatgpt", query.ContainsKey("markdown_json"));
        Assert.Equal(ScrapeLLM.Item2, wire.Headers["X-API-Key"]);
        Assert.False(wire.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task HCompany_resumes_from_a_receipt_and_submits_only_pending_tool_results()
    {
        var finished = false;
        await using var host = await Start(request =>
        {
            if (request.Host != "agp.eu.hcompany.ai" || request.Path.StartsWith("/api/v2/agents?")) return Catalogs(request);
            return request.Path switch
            {
                "/api/v2/sessions" => FixtureHost.Json("""{"id":"run_123","status":"running","trace":[1,null]}"""),
                Session => FixtureHost.Json(finished
                    ? """{"id":"run_123","request":{"agent":{"name":"Fixture"}},"finished_at":"new","latest_answer":{"value":"done"}}"""
                    : """{"id":"run_123","request":{"agent":{"name":"Fixture"}},"finished_at":"old"}"""),
                Session + "/status" => FixtureHost.Json(finished
                    ? """{"status":"completed","usage_per_model":[{"input_tokens":8,"output_tokens":3,"reasoning_tokens":1}]}"""
                    : $$"""{"status":"awaiting_tool_results","pending_tool_calls":[{{Tool}}]}"""),
                Session + "/tool_results" => Finish(),
                _ when request.Path.StartsWith(Session + "/changes?from_index=0&") => FixtureHost.Json($$"""
                    {"new_events":[{"type":"AgentEvent","data":{"kind":"policy_event","reasoning_content":"Checking status","future":{{Future}}},"api_key":"{{HCompany.Item2}}"}]}
                    """),
                _ when request.Path.StartsWith(Session + "/changes?") => FixtureHost.Json("""{"new_events":[]}"""),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var first = await host.PostAsync(Responses, $$$$"""
            {"model":"hcompany/agent/Fixture","instructions":"Be concise","input":[{"role":"user","content":[{"type":"input_text","text":"Check this"},
             {"type":"input_image","image_url":"data:image/png;base64,AQID"}]}],
             "tools":[{"type":"function","name":"status_lookup","parameters":{"type":"object"}}],"text":{"format":{"type":"json_schema","name":"answer","schema":{"type":"object"}}},
             "hcompany":{"future":{{{{Future}}}},"agent":"forged","idempotency_key":"fixture-turn"}}
            """, HCompany);
        var start = await Read(first);
        var receipt = Assert.Single(start["output"]!.AsArray(), row => (string?)row!["name"] == "create_hcompany_agent_session");
        Assert.Contains("Checking status", start.ToJsonString());
        Assert.Contains("status_lookup", start.ToJsonString());
        Assert.DoesNotContain(HCompany.Item2, start.ToJsonString());
        var create = Assert.Single(host.Requests, request => request.Path == "/api/v2/sessions");
        Assert.Equal("Fixture", (string?)create.Body!["agent"]);
        Assert.Equal("fixture-turn", create.Headers["Idempotency-Key"]);
        Assert.Equal("data:image/png;base64,AQID", (string?)create.Body["messages"]![0]!["images"]![0]);
        Assert.Equal("Be concise", (string?)create.Body["overrides"]!["agent.instructions"]);
        Assert.Equal("object", (string?)create.Body["overrides"]!["agent.answer_format"]!["type"]);
        Assert.Equal("status_lookup", (string?)create.Body["overrides"]!["agent.tools"]![0]!["name"]);
        Assert.Equal(Future, create.Body["future"]!.ToJsonString());

        using var next = await host.PostAsync(Responses, $$"""
            {"model":"hcompany/agent/Fixture","input":[{{receipt!.ToJsonString()}},
             {"type":"function_call_output","call_id":"not_pending","output":"not this"},
             {"type":"function_call_output","call_id":"tool_123","output":"{\"status\":\"open\"}"}]}
            """, HCompany);
        var completed = await Read(next);
        Assert.Contains("done", completed.ToJsonString());
        Assert.DoesNotContain("Checking status", completed.ToJsonString());
        Assert.Equal(11, (int?)completed["usage"]!["total_tokens"]);
        var tool = Assert.Single(host.Requests, request => request.Path == Session + "/tool_results");
        var result = Assert.Single(tool.Body!["results"]!.AsArray());
        Assert.Equal("original", (string?)result!["tool_req"]!["future"]);
        Assert.Equal("open", (string?)result["result"]!["status"]);
        Assert.Single(host.Requests, request => request.Path == "/api/v2/sessions");

        HttpResponseMessage Finish() { finished = true; return new(HttpStatusCode.NoContent); }
    }

    [Fact]
    public async Task HCompany_vercel_stream_exposes_native_events_and_replays_its_session_receipt()
    {
        var followup = false;
        await using var host = await Start(request => request.Path switch
        {
            "/api/v2/sessions" => FixtureHost.Json("""{"id":"run_123","status":"running"}"""),
            Session when followup => FixtureHost.Json("""{"id":"run_123","request":{"agent":"Fixture"},"finished_at":"second","latest_answer":"Second answer"}"""),
            Session => FixtureHost.Json("""{"id":"run_123","request":{"agent":"Fixture"},"finished_at":"first","latest_answer":"First answer"}"""),
            Session + "/status" => FixtureHost.Json("""{"status":"completed"}"""),
            Session + "/messages" => Submit(),
            _ when request.Path.StartsWith(Session + "/changes?from_index=0&") => FixtureHost.Json("""
                {"new_events":[{"type":"FutureEvent","data":{"unknown":[null,true],"download_url":"https://assets.example.com/file?signature=private"}}]}
                """),
            _ when request.Path.StartsWith(Session + "/changes?") => FixtureHost.Json("""{"new_events":[]}"""),
            _ => Catalogs(request)
        });
        using var first = await host.PostAsync(Vercel, """
            {"model":"hcompany/agent/Fixture","messages":[{"id":"user1","role":"user","parts":[{"type":"text","text":"Old input"}]}]}
            """, HCompany);
        var stream = await GatewayTests.Success(first);
        Assert.Contains("First answer", stream);
        Assert.Contains("message-metadata", stream);
        Assert.Contains("FutureEvent", stream);
        Assert.DoesNotContain("signature=private", stream);
        var output = Assert.Single(stream.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!), node => (string?)node["type"] == "tool-output-available");
        Assert.True((bool?)output["providerExecuted"]);
        var receiptId = (string)output["toolCallId"]!;
        using var next = await host.PostAsync(Vercel, $$$"""
            {"model":"hcompany/agent/Fixture","messages":[
              {"id":"user1","role":"user","parts":[{"type":"text","text":"Old input"}]},
              {"id":"assistant1","role":"assistant","parts":[{"type":"tool-create_hcompany_agent_session","toolCallId":"{{{receiptId}}}",
                "state":"output-available","providerExecuted":true,"input":{},"output":{{{output["output"]!.ToJsonString()}}}},{"type":"text","text":"First answer"}]},
              {"id":"user2","role":"user","parts":[{"type":"text","text":"New input"}]}]}
            """, HCompany);
        var result = await GatewayTests.Success(next);
        Assert.Contains("Second answer", result);
        Assert.DoesNotContain("First answer", result);
        var submitted = Assert.Single(host.Requests, request => request.Path == Session + "/messages");
        Assert.Equal("New input", (string?)Assert.Single(submitted.Body!["messages"]!.AsArray())!["message"]);
        Assert.Single(host.Requests, request => request.Path == "/api/v2/sessions");

        HttpResponseMessage Submit() { followup = true; return new(HttpStatusCode.NoContent); }
    }

    private static HttpResponseMessage Catalogs(FixtureHost.UpstreamRequest request) => request.Host switch
    {
        "api.hcompany.ai" => FixtureHost.Json("""{"data":[{"id":"holo","context_length":128000,"max_output_length":2048},{"id":"disabled","is_active":false}]}"""),
        "agp.eu.hcompany.ai" => FixtureHost.Json("""{"items":[{"name":"Fixture"}],"total":1}"""),
        "api.shuttleai.com" => FixtureHost.Reply(request),
        _ => throw new InvalidOperationException(request.Host + request.Path)
    };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddHCompany().AddScrapeLLM().AddShuttleAI(),
            additionalHttpClients: ["hcompany", "hcompany-agents", "scrapellm", "shuttleai"]);

    private static (string, string) Key(string name) => ($"X-{name}-Key", $"fixture-{name}-secret");
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
