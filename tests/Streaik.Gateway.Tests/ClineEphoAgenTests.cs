using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class ClineEphoAgenTests
{
    private static readonly (string, string) Cline = ("X-Cline-Key", "cline-fixture-key");
    private static readonly (string, string) Epho = ("X-Epho-Key", "epho-fixture-key");
    private static readonly (string, string) Agen = ("X-Agen-Key", "agen-fixture-key");
    private const string EphoModel = "epho/codex/gpt-5";
    private const string ClineModel = "cline/openai/gpt-4o";

    [Fact]
    public async Task Curated_models_are_listed_once_and_only_with_their_provider_key()
    {
        await using var host = await FixtureHost.StartAsync(_ => throw new InvalidOperationException("Static model discovery made an upstream request."), clineEphoAgen: true);
        using var response = await host.GetAsync("/v1/models", Cline, Epho, Agen);
        var data = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        foreach (var model in new[] { ClineModel, EphoModel, "agen/agent" })
            Assert.Single(data, row => (string?)row!["id"] == model);
        using var scoped = await host.GetAsync("/v1/models", Cline);
        var result = await GatewayTests.Success(scoped);
        Assert.Contains(ClineModel, result);
        Assert.DoesNotContain(EphoModel, result);
        Assert.DoesNotContain("agen/agent", result);
    }

    [Theory]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"cline\":{\"future\":{\"values\":[null,3]}}", false)]
    [InlineData("/v1/responses", "\"input\":\"hello\",\"cline\":{\"future\":{\"values\":[null,3]}}", false)]
    [InlineData("/v1/messages", "\"max_tokens\":32,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"cline\":{\"future\":{\"values\":[null,3]}}", false)]
    [InlineData("/api/chat", "\"messages\":[{\"id\":\"u\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"hello\"}]}],\"providerMetadata\":{\"cline\":{\"future\":{\"values\":[null,3]}}}", true)]
    public async Task Cline_reuses_compatible_chat_and_forwards_native_options(string path, string fields, bool streaming)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(("api.cline.bot", "/api/v1/chat/completions"), (request.Host, request.Path));
            Assert.Equal("Bearer " + Cline.Item2, request.Headers["Authorization"]);
            Assert.Equal("openai/gpt-4o", (string?)request.Body!["model"]);
            Assert.Equal(3, (int?)request.Body["future"]?["values"]?[1]);
            Assert.Equal("hello", (string?)request.Body["messages"]?[0]?["content"]);
            Assert.Equal(streaming, request.Stream);
            return streaming ? ChatStream() : ChatReply();
        }, clineEphoAgen: true);
        using var response = await host.PostAsync(path, "{\"model\":\"" + ClineModel + "\"," + fields + "}", Cline);
        var body = await GatewayTests.Success(response);
        Assert.Contains("chat answer", body);
        Assert.Contains("upstream_detail", body);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/v1/responses", "\"input\":\"hello\",\"epho\":{\"future\":{\"nested\":[null,3]}}", "providerMetadata")]
    [InlineData("/v1/chat/completions", "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"epho\":{\"future\":{\"nested\":[null,3]}}", "chat.completion")]
    [InlineData("/v1/messages", "\"max_tokens\":32,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}],\"epho\":{\"future\":{\"nested\":[null,3]}}", "mcp_tool_result")]
    [InlineData("/api/chat", "\"messages\":[{\"id\":\"u\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"hello\"}]}],\"providerMetadata\":{\"epho\":{\"future\":{\"nested\":[null,3]}}}", "\"type\":\"file\"")]
    public async Task Epho_projects_one_upstream_run_and_its_raw_events_and_artifacts(string path, string fields, string marker)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("app.epho.io", request.Host);
            if (request.Path == "/api/v1/artifacts/a")
            {
                Assert.Equal("GET", request.Method);
                Assert.False(request.Headers.ContainsKey("Authorization"));
                var file = new ByteArrayContent("file"u8.ToArray());
                file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = file };
            }
            Assert.Equal("/api/v1/chat", request.Path);
            Assert.Equal("Bearer " + Epho.Item2, request.Headers["Authorization"]);
            Assert.Equal("hello", (string?)request.Body!["prompt"]);
            Assert.Equal("codex", (string?)request.Body["harness"]);
            Assert.Equal("gpt-5", (string?)request.Body["model"]);
            Assert.Equal(3, (int?)request.Body["future"]?["nested"]?[1]);
            return FixtureHost.Sse(
                """{"type":"chat","chat_id":"c1","turn_id":"t1"}""",
                """{"type":"event","event":{"type":"tool_use","tool":"inspect","input":{"file":"README"},"upstream_detail":[null,3],"api_key":"redact-this"}}""",
                """{"type":"done","status":"completed","output":"epho answer","artifacts":[{"name":"output.txt","url":"/api/v1/artifacts/a"}]}""");
        }, clineEphoAgen: true);
        using var response = await host.PostAsync(path, "{\"model\":\"" + EphoModel + "\"," + fields + "}", Epho);
        var body = await GatewayTests.Success(response);
        Assert.Contains("epho answer", body);
        Assert.Contains("upstream_detail", body);
        Assert.Contains(marker, body);
        Assert.DoesNotContain("redact-this", body);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Epho_accepts_inline_files_and_continues_without_sending_create_only_options()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var body = request.Body!.AsObject();
            Assert.Equal("c1", (string?)body["chat_id"]);
            Assert.Equal("again", (string?)body["prompt"]);
            Assert.False(body.ContainsKey("harness"));
            Assert.False(body.ContainsKey("env"));
            Assert.Equal("ZmlsZQ==", (string?)body["input_files"]?[0]?["content"]);
            return FixtureHost.Sse("""{"type":"done","status":"completed","output":"continued"}""");
        }, clineEphoAgen: true);
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"epho/codex/gpt-5","input":[{"type":"mcp_call","id":"epho-chat-c1","server_label":"epho","name":"create_epho_chat","output":{"chat_id":"c1"}},
              {"type":"message","role":"user","content":[{"type":"input_text","text":"again"},{"type":"input_file","filename":"input.txt","file_data":"data:text/plain;base64,ZmlsZQ=="}]}],
             "providerOptions":{"epho":{"env":{"SECRET":"unused"}}}}
            """, Epho);
        Assert.Contains("continued", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Epho_failed_turn_has_a_terminal_event_and_raw_status()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse(
            """{"type":"chat","chat_id":"c1"}""",
            """{"type":"done","status":"failed","error":"run failed","diagnostics":{"hint":[null,3]}}"""), clineEphoAgen: true);
        using var response = await host.PostAsync("/v1/responses",
            """{"model":"epho/codex/gpt-5","input":"go","stream":true}""", Epho);
        var body = await GatewayTests.Success(response);
        Assert.Contains("response.failed", body);
        Assert.Contains("epho_turn_failed", body);
        Assert.Contains("diagnostics", body);
        Assert.DoesNotContain("response.completed", body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Agen_scopes_polled_events_to_the_turn_and_preserves_unknown_json(bool reuse)
    {
        var polls = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.agenhq.com", request.Host);
            Assert.Equal(Agen.Item2, request.Headers["x-api-key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            switch (request.Path)
            {
                case "/api/v1/sessions":
                    Assert.False(reuse);
                    Assert.Equal("work", (string?)request.Body!["branch_name"]);
                    Assert.True((bool?)request.Body["future"]?["enabled"]);
                    return FixtureHost.Json("""{"id":"s1","metadata":{"nested":[null,5]}}""");
                case "/api/v1/sessions/s1/messages":
                    Assert.Equal("go", (string?)request.Body!["message"]);
                    Assert.Equal("client-turn", (string?)request.Body["client_id"]);
                    return FixtureHost.Json("""{"id":"sent"}""");
                case "/api/v1/sessions/s1/events":
                    return FixtureHost.Json(Interlocked.Increment(ref polls) == 1 ? """
                        [{"id":"old","type":"agent_message","payload":{"message":"previous turn"}},
                         {"id":"sent","type":"user_message"},
                         {"id":"tool","type":"command","payload":{"stdout":"logs","link":"https://example.com/pr","upstream_detail":[null,5]}}]
                        """ : """
                        [{"id":"sent","type":"user_message"},
                         {"id":"tool","type":"command","payload":{"stdout":"logs","link":"https://example.com/pr","upstream_detail":[null,5]}},
                         {"id":"a","type":"agent_message","payload":{"message":"agen answer"}},
                         {"id":"done","type":"session_finished"},
                         {"id":"later","type":"user_message"},{"id":"leak","type":"agent_message","payload":{"message":"another turn"}}]
                        """);
                case "/api/v1/sessions/s1":
                    return FixtureHost.Json(polls == 1 ? """{"status":"working"}"""
                        : """{"id":"s1","status":"completed","future_session":{"n":9},"api_key":"redact-this"}""");
                default: throw new InvalidOperationException(request.Path);
            }
        }, clineEphoAgen: true);
        var fields = reuse ? """
            {"model":"agen/agent","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"go"}]}],
             "providerMetadata":{"agen":{"session_id":"s1","client_id":"client-turn"}}}
            """ : """
            {"model":"agen/agent","input":"go","agen":{"branchName":"work","client_id":"client-turn","future":{"enabled":true}}}
            """;
        using var response = await host.PostAsync(reuse ? "/api/chat" : "/v1/responses", fields, Agen);
        var result = await GatewayTests.Success(response);
        Assert.Contains("agen answer", result);
        Assert.Contains("future_session", result);
        Assert.Contains("upstream_detail", result);
        Assert.Contains("stdout.txt", result);
        Assert.Contains("https://example.com/pr", result);
        Assert.DoesNotContain("previous turn", result);
        Assert.DoesNotContain("another turn", result);
        Assert.DoesNotContain("redact-this", result);
        Assert.Equal(2, polls);
        if (reuse)
        {
            Assert.Contains("\"type\":\"source-url\"", result);
            Assert.Contains("\"type\":\"file\"", result);
        }
        else
        {
            var output = JsonNode.Parse(result)!["output"]!.AsArray();
            Assert.Single(output, item => (string?)item!["name"] == "command");
        }
    }

    [Fact]
    public async Task Agen_keeps_its_native_chat_completions_path_and_header()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(("api.agenhq.com", "/v1/chat/completions"), (request.Host, request.Path));
            Assert.Equal(Agen.Item2, request.Headers["x-api-key"]);
            return ChatReply();
        }, clineEphoAgen: true);
        using var response = await host.PostAsync("/v1/chat/completions",
            """{"model":"agen/agent","messages":[{"role":"user","content":"hello"}]}""", Agen);
        Assert.Contains("chat answer", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Agen_polling_stops_when_the_caller_cancels()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Path.EndsWith("/messages")) return FixtureHost.Json("""{"id":"sent"}""");
            if (request.Path.EndsWith("/events"))
            {
                polled.TrySetResult();
                return FixtureHost.Json("""[{"type":"user_message","id":"sent"}]""");
            }
            return FixtureHost.Json("""{"status":"running"}""");
        }, clineEphoAgen: true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent("""{"model":"agen/agent","input":"go","agen":{"session_id":"s1"}}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Agen.Item1, Agen.Item2);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var response = host.Client.SendAsync(request, cancellation.Token);
        await polled.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await response);
        Assert.Single(host.Requests, request => request.Path.EndsWith("/events"));
    }

    private static HttpResponseMessage ChatReply() => FixtureHost.Json("""
        {"id":"upstream","object":"chat.completion","created":1,"model":"openai/gpt-4o",
         "choices":[{"index":0,"message":{"role":"assistant","content":"chat answer"},"finish_reason":"stop"}],"upstream_detail":{"values":[null,3]}}
        """);

    private static HttpResponseMessage ChatStream() => FixtureHost.Sse(
        """{"id":"upstream","object":"chat.completion.chunk","created":1,"model":"openai/gpt-4o","choices":[{"index":0,"delta":{"role":"assistant","content":"chat answer"},"finish_reason":null}],"upstream_detail":{"values":[null,3]}}""",
        """{"id":"upstream","object":"chat.completion.chunk","created":1,"model":"openai/gpt-4o","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", "[DONE]");
}
