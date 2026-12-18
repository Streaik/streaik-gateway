using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Exa;
using Streaik.Providers.Fikra;
using Streaik.Providers.Keyplex;

namespace Streaik.Gateway.Tests;

public sealed class FikraKeyplexExaTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Opaque = "[null,false,9007199254740993,{\"new\":true}]";
    private const string SearchResult = """
        {"requestId":"search-1","results":[{"url":"https://article.example/result","title":"A result","highlights":["a highlight"],"image":"https://images.example/preview.png","future_source":{"x":null}}],"costDollars":{"total":0.03,"future_cost":true},"future_result":[null,false]}
        """;
    private static readonly (string, string) Fikra = ("x-fikra-key", "fixture-fikra");
    private static readonly (string, string) Keyplex = ("x-keyplex-key", "fixture-keyplex");
    private static readonly (string, string) Exa = ("x-exa-key", "fixture-exa-key");

    [Fact]
    public async Task Models_use_static_and_public_catalogs_as_applicable()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(("GET", "keyplex.ai", "/api/v1/models"), (request.Method, request.Host, request.Path));
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.False(request.Headers.ContainsKey(Keyplex.Item1));
            return FixtureHost.Json("""{"data":[{"id":"Vendor/Model","owned_by":"Vendor","context_window":12345}]}""");
        });
        using var response = await host.GetAsync("/v1/models", Fikra, Keyplex, Exa);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(model => (string)model!["id"]!, model => model!);
        Assert.Equal(32768, (int?)models["fikra/fikra-pro-20b"]["context_window"]);
        Assert.Equal("language", (string?)models["exa/deep-reasoning"]["type"]);
        Assert.Equal("agent", (string?)models["exa/agent"]["tags"]![0]);
        Assert.Equal("Vendor", (string?)models["keyplex/Vendor/Model"]["owned_by"]);
        Assert.Equal("language", (string?)models["keyplex/Vendor/Model"]["type"]);
        Assert.Equal(12345, (int?)models["keyplex/Vendor/Model"]["context_window"]);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("fikra", Chat, false)]
    [InlineData("keyplex", Chat, true)]
    [InlineData("keyplex", Responses, false)]
    [InlineData("fikra", Responses, true)]
    [InlineData("fikra", Messages, false)]
    [InlineData("keyplex", Messages, true)]
    [InlineData("fikra", Web, true)]
    [InlineData("keyplex", Web, true)]
    public async Task Compatible_ports_reuse_the_native_chat_wire(string provider, string route, bool stream)
    {
        var fikra = provider == "fikra";
        var key = fikra ? Fikra : Keyplex;
        var model = fikra ? "fikra-pro-20b" : "Vendor/Model";
        var path = fikra ? Chat : "/api" + Chat;
        await using var host = await Start(request =>
        {
            Assert.Equal((fikra ? "api.fikraapi.co.ke" : "keyplex.ai", path), (request.Host, request.Path));
            Assert.Equal("Bearer " + key.Item2, request.Headers["Authorization"]);
            Assert.Equal(model, (string?)request.Body!["model"]);
            Assert.Equal(stream, (bool?)request.Body["stream"] ?? false);
            Assert.Equal(Opaque, request.Body["future_option"]!.ToJsonString());
            Assert.Null(request.Body["api_key"]);
            return stream
                ? FixtureHost.Sse(
                    """{"id":"chat-1","object":"chat.completion.chunk","created":123,"model":"upstream","choices":[{"index":0,"delta":{"role":"assistant","content":"ported"},"finish_reason":null}]}""",
                    """{"id":"chat-1","object":"chat.completion.chunk","created":123,"model":"upstream","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5},"future_wire":{"value":null}}""", "[DONE]")
                : FixtureHost.Json("""{"id":"chat-1","object":"chat.completion","created":123,"model":"upstream","choices":[{"index":0,"message":{"role":"assistant","content":"ported"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5},"future_wire":{"value":null}}""");
        });
        var body = GatewayTests.Request(route, $"{provider}/{model}", stream);
        SetOptions(body, route, provider, $$"""{"future_option":{{Opaque}},"model":"wrong","stream":{{(!stream).ToString().ToLowerInvariant()}},"api_key":"wrong"}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), key);
        var output = await GatewayTests.Success(response);
        Assert.Contains("ported", output);
        Assert.Contains("future_wire", output);
        Assert.DoesNotContain(key.Item2, output);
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
    public async Task Exa_search_keeps_results_cost_and_native_options(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "images.example")
            {
                Assert.Equal(("GET", "/preview.png"), (request.Method, request.Path));
                Assert.False(request.Headers.ContainsKey("x-api-key"));
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } };
            }
            AssertExa(request, "POST", "/search");
            Assert.Equal("deep", (string?)request.Body!["type"]);
            Assert.Equal(stream, (bool?)request.Body["stream"]);
            Assert.NotEqual("wrong", (string?)request.Body["query"]);
            Assert.Equal(Opaque, request.Body["future_option"]!.ToJsonString());
            Assert.False((bool?)request.Body["contents"]!["highlights"]);
            Assert.Null(request.Body["x-api-key"]);
            // Ordinary search responds with JSON even when the downstream client requests streaming.
            return FixtureHost.Json(SearchResult);
        });
        var body = GatewayTests.Request(route, "exa/deep", stream);
        SetOptions(body, route, "exa", $$"""{"future_option":{{Opaque}},"contents":{"highlights":false},"type":"wrong","query":"wrong","x-api-key":"wrong"}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Exa);
        var output = await GatewayTests.Success(response);
        Assert.Contains("a highlight", output);
        Assert.Contains("future_result", output);
        Assert.Contains("future_cost", output);
        if (route == Web)
        {
            Assert.Contains("source-url", output);
            Assert.Contains("data:image/png;base64,AQID", output);
            Assert.Contains("future_source", output);
            Assert.Equal(0.03m, (decimal?)GatewayTests.Part(output, "finish")["messageMetadata"]?["providerMetadata"]?["gateway"]?["cost"]);
        }
        Assert.Equal(route == Web ? 2 : 1, host.Requests.Count);
    }

    [Fact]
    public async Task Exa_answer_streams_fragments_and_grounding_with_raw_frame_metadata()
    {
        await using var host = await Start(request =>
        {
            AssertExa(request, "POST", "/answer");
            Assert.True((bool?)request.Body!["stream"]);
            Assert.True((bool?)request.Body["text"]);
            return FixtureHost.Sse(
                """{"choices":[{"delta":{"content":"first "}}],"citations":[{"url":"https://example.test/source","new_field":true}]}""",
                """{"answer":"second","usage":{"input_tokens":3,"output_tokens":2,"total_tokens":5},"future_tail":{"v":null}}""");
        });
        using var response = await host.PostAsync(Web, GatewayTests.Request(Web, "exa/answer", true).ToJsonString(), Exa);
        var output = await GatewayTests.Success(response);
        var parts = GatewayTests.StreamParts(output);
        Assert.Equal(["first ", "second"], parts.Where(p => (string?)p["type"] == "text-delta").Select(p => (string?)p["delta"]));
        Assert.True((bool?)GatewayTests.Part(output, "source-url")["providerMetadata"]?["exa"]?["raw"]?["new_field"]);
        Assert.Contains("future_tail", output);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Web, true)]
    public async Task Exa_agent_translates_structured_results_progress_and_cleanup(string route, bool stream)
    {
        const string result = """{"id":"run-1","status":"completed","output":{"structured":{"answer":42},"grounding":[{"citations":[{"url":"https://example.test/source","native":true}]}]},"future_run":true}""";
        await using var host = await Start(request =>
        {
            Assert.Equal("api.exa.ai", request.Host);
            Assert.Equal(Exa.Item2, request.Headers["x-api-key"]);
            Assert.Equal("fixture-beta", request.Headers["Exa-Beta"]);
            return (request.Method, request.Path) switch
            {
                ("POST", "/agent/runs") => StartRun(request),
                ("GET", "/agent/runs/run-1") => FixtureHost.Json(result),
                ("DELETE", "/agent/runs/run-1") => new(HttpStatusCode.NoContent),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        var body = GatewayTests.Request(route, "exa/agent", stream);
        SetOptions(body, route, "exa", $$$"""{"exaBeta":"fixture-beta","previousRunId":"not-reused","future_option":{{{Opaque}}},"outputSchema":{"type":"object"}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Exa);
        var output = await GatewayTests.Success(response);
        Assert.Contains("structured_output", output);
        Assert.Contains("future_run", output);
        Assert.Contains("exa_agent_run", output);
        Assert.DoesNotContain(Exa.Item2, output);
        if (stream)
        {
            Assert.Contains("source-url", output);
            Assert.Contains("tool-output-available", output);
            Assert.Contains(GatewayTests.ProviderProgress(output, "exa"), p => (string?)p["status"] == "running");
        }
        Assert.Equal(stream ? ["POST", "DELETE"] : new[] { "POST", "GET", "DELETE" }, host.Requests.Select(r => r.Method));

        HttpResponseMessage StartRun(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal(stream ? "text/event-stream" : "application/json", request.Headers["Accept"]);
            Assert.Equal(Opaque, request.Body!["future_option"]!.ToJsonString());
            Assert.Equal("object", (string?)request.Body["outputSchema"]!["type"]);
            Assert.Null(request.Body["exaBeta"]);
            Assert.Null(request.Body["previousRunId"]);
            Assert.Null(request.Body["stream"]);
            return stream
                ? new(HttpStatusCode.OK) { Content = new StringContent($"event: agent_run.running\ndata: {{\"id\":\"run-1\",\"progress\":true}}\n\nevent: agent_run.completed\ndata: {result}\n\n", Encoding.UTF8, "text/event-stream") }
                : FixtureHost.Json("""{"id":"run-1","status":"queued"}""");
        }
    }

    [Fact]
    public async Task Exa_agent_cancels_and_deletes_an_active_run_when_the_client_disconnects()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            Assert.Equal(Exa.Item2, request.Headers["x-api-key"]);
            switch (request.Method, request.Path)
            {
                case ("POST", "/agent/runs"):
                    return FixtureHost.Json("""{"id":"active-run","status":"queued"}""");
                case ("GET", "/agent/runs/active-run"):
                    polled.TrySetResult();
                    return FixtureHost.Json("""{"id":"active-run","status":"running"}""");
                case ("POST", "/agent/runs/active-run/cancel"):
                    return new(HttpStatusCode.NoContent);
                case ("DELETE", "/agent/runs/active-run"):
                    deleted.TrySetResult();
                    return new(HttpStatusCode.NoContent);
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var outbound = new HttpRequestMessage(HttpMethod.Post, Responses)
        {
            Content = new StringContent("""{"model":"exa/agent","input":"Research this"}""", Encoding.UTF8, "application/json")
        };
        outbound.Headers.Add(Exa.Item1, Exa.Item2);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var response = host.Client.SendAsync(outbound, cancel.Token);
        await polled.Task.WaitAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await response);
        await deleted.Task.WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(["POST", "GET", "POST", "DELETE"], host.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task Exa_maps_the_protocol_schema_to_native_output_schema()
    {
        await using var host = await Start(request =>
        {
            AssertExa(request, "POST", "/search");
            Assert.Equal("object", (string?)request.Body!["outputSchema"]!["type"]);
            Assert.Equal("integer", (string?)request.Body["outputSchema"]!["properties"]!["answer"]!["type"]);
            return FixtureHost.Json("""{"output":{"content":{"answer":42}}}""");
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"exa/deep","input":"Find the answer","text":{"format":{"type":"json_schema","name":"answer","schema":{"type":"object","properties":{"answer":{"type":"integer"}}}}}}
            """, Exa);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("{\"answer\":42}", (string?)result["output"]![0]!["content"]![0]!["text"]);
    }

    private static void AssertExa(FixtureHost.UpstreamRequest request, string method, string path)
    {
        Assert.Equal((method, "api.exa.ai", path), (request.Method, request.Host, request.Path));
        Assert.Equal(Exa.Item2, request.Headers["x-api-key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
    }

    private static void SetOptions(JsonObject body, string route, string provider, string options)
        => body[route == Web ? "providerMetadata" : "providerOptions"] = new JsonObject { [provider] = JsonNode.Parse(options) };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddFikra().AddKeyplex().AddExa(),
            additionalHttpClients: ["fikra", "keyplex", "exa", "exa-assets"]);
}
