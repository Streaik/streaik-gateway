using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.FlyMyAI;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class FlyMyAITests
{
    private const string Agent = "a0f2c5e1-386e-446b-89ce-d41074e255be";
    private const string List = "/api/v1/agents/tasks/?pagination=cursor&page_size=100";
    private const string Catalog = "/api/v1/demo/catalog/";
    private const string Chat = "/api/v1/flymyai/gpt-6_2-sol/openai/v1/chat/completions";
    private const string Run = "/api/v1/agents/executions/opaque-run_1/";
    private static readonly (string, string) Key = ("x-flymyai-key", "flymyai-fixture-key");
    private const string PublicModels = """
        {"count":2,"results":[
          {"owner":"flymyai","name":"gpt-6_2-sol","title":"GPT Sol","tags":["Large Language Models (LLMs)"],
           "openai":{"endpoint":"chat.completions","base_url":"https://api.flymy.ai/api/v1/flymyai/gpt-6_2-sol/openai/v1","model":"flymyai/gpt-6_2-sol"}},
          {"name":"agent-m1","tags":["Agents"]}]}
        """;

    [Fact]
    public async Task Discovery_uses_the_sdk_cursor_contract_and_list_rows_without_detail_reads()
    {
        await using var host = await Start(request => request.Path switch
        {
            Catalog => FixtureHost.Json(PublicModels),
            List => FixtureHost.Json($$"""
                {"next_cursor":"page+/=","previous_cursor":null,"results":[
                  {"uuid":"{{Agent}}","name":"Test agent","status":"ready","input_schema":{"type":"object"},
                   "output_schema":{"type":"object"},"input_description":"Input","output_description":"Output"}]}
                """),
            List + "&cursor=page%2B%2F%3D" => FixtureHost.Json("""{"next_cursor":null,"previous_cursor":"prev","results":[]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Key);
        var models = JsonNode.Parse(await Success(response))!["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m?["id"] == "flymyai/gpt-6_2-sol");
        Assert.Contains(models, m => (string?)m?["id"] == "flymyai/agents/" + Agent);
        Assert.DoesNotContain(models, m => (string?)m?["id"] == "flymyai/agent-m1");
        Assert.Equal(3, host.Requests.Count);
        foreach (var request in host.Requests)
        {
            Assert.Equal("backend.flymy.ai", request.Host);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal(request.Path != Catalog, request.Headers.ContainsKey("X-API-KEY"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_uses_the_selected_catalog_address_and_bearer_auth(bool stream)
    {
        await using var host = await Start(request => request.Path switch
        {
            Catalog => FixtureHost.Json(PublicModels),
            Chat when stream => new(HttpStatusCode.OK) { Content = new StringContent("""
                data: {"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"flymyai/gpt-6_2-sol","choices":[{"index":0,"delta":{"role":"assistant","content":"Hello"},"finish_reason":null}]}

                data: {"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"flymyai/gpt-6_2-sol","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

                data: {"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"flymyai/gpt-6_2-sol","choices":[],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}}

                data: [DONE]


                """, Encoding.UTF8, "text/event-stream") },
            Chat => FixtureHost.Json("""
                {"id":"chat-1","object":"chat.completion","created":1,"model":"flymyai/gpt-6_2-sol","choices":[{"index":0,"message":{"role":"assistant","content":"Hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = new JsonObject
        {
            ["model"] = "flymyai/gpt-6_2-sol", ["stream"] = stream,
            ["messages"] = JsonNode.Parse("""[{"role":"user","content":"Hi"}]"""),
            ["reasoning_effort"] = "high", ["flymyai"] = new JsonObject { ["private_mode"] = !stream },
            ["stream_options"] = stream ? new JsonObject { ["include_usage"] = true } : null
        };
        using var response = await host.PostAsync("/v1/chat/completions", body.ToJsonString(), Key, ("Idempotency-Key", "not-for-inference"));
        var wire = await Success(response);
        Assert.Contains("Hello", wire);
        Assert.Contains("total_tokens", wire);
        if (stream) Assert.Contains("[DONE]", wire);
        var sent = Assert.Single(host.Requests, r => r.Path == Chat);
        Assert.Equal("api.flymy.ai", sent.Host);
        Assert.Equal("Bearer " + Key.Item2, sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey("X-API-KEY"));
        Assert.False(sent.Headers.ContainsKey("Idempotency-Key"));
        Assert.Equal("flymyai/gpt-6_2-sol", (string?)sent.Body?["model"]);
        Assert.Equal("high", (string?)sent.Body?["reasoning_effort"]);
        Assert.Equal(!stream, (bool?)sent.Body?["private_mode"]);
        body["model"] = "flymyai/agent-m1";
        body["stream"] = false;
        using var media = await host.PostAsync("/v1/chat/completions", body.ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, media.StatusCode);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Agent_start_and_identical_replay_keep_the_same_key_and_status_never_starts(bool live)
    {
        var model = live ? "flymyai/agents/" + Agent : "flymyai/compilations/42";
        var start = live ? $"/api/v1/agents/tasks/{Agent}/run-loop/" : "/api/v1/agents/compilations/42/run-instruction/";
        await using var host = await Start(request => request.Path == start
            ? FixtureHost.Json("""{"id":"opaque-run_1","status":"pending"}""")
            : request.Path == Run ? FixtureHost.Json("""
                {"id":"opaque-run_1","status":"completed","agent_result":{},"reply":"Done","deliverable":{"count":7}}
                """) : throw new InvalidOperationException(request.Path));
        var payload = new JsonObject { ["model"] = model, ["flymyai"] = JsonNode.Parse("""{"variables":{"count":7}}""") }.ToJsonString();
        using var invalid = await host.PostAsync("/v1/responses", payload, Key);
        Assert.False(invalid.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        for (var i = 0; i < 2; i++)
        {
            using var submitted = await host.PostAsync("/v1/responses", payload, Key, ("Idempotency-Key", "logical-operation"));
            Assert.Contains("opaque-run_1", await Success(submitted));
        }
        var resume = new JsonObject { ["model"] = model, ["flymyai"] = new JsonObject { ["execution_id"] = "opaque-run_1" } };
        using var status = await host.PostAsync("/v1/responses", resume.ToJsonString(), Key);
        var result = await Success(status);
        Assert.Contains("Done", result);
        Assert.Contains("deliverable", result);
        var requests = host.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.All(requests, r =>
        {
            Assert.Equal("backend.flymy.ai", r.Host);
            Assert.Equal(Key.Item2, r.Headers["X-API-KEY"]);
            Assert.False(r.Headers.ContainsKey("Authorization"));
        });
        Assert.Equal("logical-operation", requests[0].Headers["Idempotency-Key"]);
        Assert.Equal(requests[0].Headers["Idempotency-Key"], requests[1].Headers["Idempotency-Key"]);
        Assert.Equal(requests[0].RawBody, requests[1].RawBody);
        Assert.Equal(7, (int?)requests[0].Body?["variables"]?["count"]);
        Assert.Equal("GET", requests[2].Method);
        Assert.False(requests[2].Headers.ContainsKey("Idempotency-Key"));
    }

    [Fact]
    public async Task Compatibility_chat_publishes_the_execution_receipt_then_polls_the_same_ID()
    {
        string start = $"/api/v1/agents/tasks/{Agent}/run-loop/";
        await using var host = await Start(request => request.Path switch
        {
            var path when path == start => FixtureHost.Json("""{"id":"opaque-run_1","status":"running"}"""),
            Run => FixtureHost.Json("""{"id":"opaque-run_1","status":"completed","agent_result":{"count":7}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/chat", $$"""
            {"model":"flymyai/agents/{{Agent}}","messages":[{"id":"user-1","role":"user","parts":[{"type":"text","text":"Run this"}]}]}
            """, Key, ("Idempotency-Key", "one-chat-turn"));
        var wire = await Success(response);
        Assert.Contains("opaque-run_1", wire);
        Assert.True(wire.IndexOf("flymyai_execution", StringComparison.Ordinal) < wire.IndexOf("flymyai_result", StringComparison.Ordinal));
        Assert.Contains("count", wire);
        Assert.Equal(2, host.Requests.Count);
        Assert.Equal("Run this", (string?)host.Requests.First().Body?["message"]);
        Assert.Equal("GET", host.Requests.Last().Method);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddFlyMyAI(), additionalHttpClients: ["flymyai", "flymyai-backend"]);
}
