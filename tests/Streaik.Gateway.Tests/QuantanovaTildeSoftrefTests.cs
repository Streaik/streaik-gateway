using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Quantanova;
using Streaik.Providers.Softref;
using Streaik.Providers.Tilde;

namespace Streaik.Gateway.Tests;

public sealed class QuantanovaTildeSoftrefTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Engine = "2b2e3924-6ff2-4162-9c17-2ee9e610af42";
    private const string Native = """{"values":[null,0,false,{"empty":[]}]}""";
    private static readonly (string, string) Quantanova = ("X-Quantanova-Key", "quanta-fixture");
    private static readonly (string, string) Tilde = ("X-Tilde-Key", "tilde-fixture");
    private static readonly (string, string) Softref = ("X-Softref-Key", "softref-fixture");

    [Fact]
    public async Task Lists_only_configured_providers_and_preserves_native_model_ids()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("aiapi.quantanova.net", "/v1/models") when request.Headers["Authorization"] == "Bearer " + Quantanova.Item2
                => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"model-lab","context_length":65536}]}"""),
            ("translate.tilde.ai", "/api/engine") when request.Headers["X-Api-Key"] == Tilde.Item2
                => FixtureHost.Json($$"""
                    {"engines":[{"id":"{{Engine}}","name":"Latvian","vendor":"TildeOpen","status":"Running","sourceLanguages":["en"],"targetLanguages":["lv"]},
                    {"id":"73f8e9a6-a962-4c87-a7e0-54efae572454","vendor":"Tilde","status":"Stopped","sourceLanguages":["en"],"targetLanguages":["lv"]}]}
                    """),
            ("openrouter.com", "/api/v1/models?output_modalities=text") when !request.Headers.ContainsKey("Authorization") && !request.Headers.ContainsKey(Softref.Item1)
                => FixtureHost.Json("""
                    {"data":[{"id":"vendor/Model","architecture":{"output_modalities":["text"]},"top_provider":{"max_completion_tokens":16384}},
                    {"id":"vendor/image","architecture":{"output_modalities":["image"]}}]}
                    """),
            _ => throw new InvalidOperationException($"Unexpected fixture request: {request.Host}{request.Path}")
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Quantanova, Tilde, Softref);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal(3, models.Count);
        Assert.Equal(65536, (int?)models["quantanova/vendor/Model"]!["context_window"]);
        Assert.Equal("language", (string?)models["quantanova/vendor/Model"]!["type"]);
        Assert.Equal("TildeOpen", (string?)models[$"tilde/{Engine}"]!["owned_by"]);
        Assert.Contains("translate", models[$"tilde/{Engine}"]!["tags"]!.ToJsonString());
        Assert.Equal(16384, (int?)models["softref/vendor/Model"]!["max_tokens"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Quantanova_bridges_native_json_and_sse_with_raw_options(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(route, Request(route, "quantanova/vendor/Model", stream,
            "quantanova", $$"""{"future":{{Native}},"model":"wrong","stream":null,"authorization":"wrong"}"""), Quantanova);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("aiapi.quantanova.net", Chat), (sent.Host, sent.Path));
        Assert.Equal("Bearer " + Quantanova.Item2, sent.Headers["Authorization"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["quantanova"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), sent.Body["future"]));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Tilde_uses_the_native_translation_endpoint_and_keeps_raw_results(string route, bool stream)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"translations":[{"translation":"sveiki","inspection":[null,3]}]}"""));
        using var response = await host.PostAsync(route, Request(route, $"tilde/{Engine}", stream,
            "tilde", $$"""{"trgLang":"lv","future":{{Native}},"engineId":"wrong","text":["wrong"],"api_key":"wrong"}"""), Tilde);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("sveiki", wire);
        Assert.Contains("inspection", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("translate.tilde.ai", "/api/translate/text"), (sent.Host, sent.Path));
        Assert.False(sent.Stream);
        Assert.Equal(Tilde.Item2, sent.Headers["X-Api-Key"]);
        Assert.Equal(Engine, (string?)sent.Body!["engineId"]);
        Assert.Equal("lv", (string?)sent.Body["trgLang"]);
        Assert.Equal("hello", (string?)Assert.Single(sent.Body["text"]!.AsArray()));
        Assert.Null(sent.Body["api_key"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), sent.Body["future"]));
    }

    [Fact]
    public async Task Tilde_preserves_multiple_text_parts_and_validates_before_sending()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"translations":[{"translation":"viens"},{"translation":"divi"}]}"""));
        using var invalid = await host.PostAsync(Chat, Request(Chat, $"tilde/{Engine}", false, "tilde", "{}"), Tilde);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(host.Requests);

        using var response = await host.PostAsync(Chat, $$$$"""
            {"model":"tilde/{{{{Engine}}}}","messages":[{"role":"user","content":"discard"},{"role":"assistant","content":"past"},
             {"role":"user","content":[{"type":"text","text":"one"},{"type":"text","text":"two"}]}],
             "providerOptions":{"tilde":{"srcLang":"en","trgLang":"lv"}}}
            """, Tilde);
        var result = await Body(response);
        Assert.Equal("viens\ndivi", (string?)result["choices"]![0]!["message"]!["content"]);
        Assert.Null(result["usage"]);
        Assert.Equal("en", (string?)Assert.Single(host.Requests).Body!["srcLang"]);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Softref_runs_one_native_session_and_preserves_activity_and_metadata(string route, bool stream)
    {
        await using var host = await Start(SoftrefReply);
        using var response = await host.PostAsync(route, Request(route, "softref/vendor/Model", stream,
            "softref", $$"""{"custom":{{Native}},"model":"wrong","authorization":"wrong"}"""), Softref);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("translated", wire);
        // Chat Completions has no provider-executed MCP card; its replay data is in metadata.softref.
        if (route == Chat) Assert.Contains("\"metadata\":{\"softref\":", wire);
        else Assert.Contains("create_softref_session", wire);
        Assert.Contains("session-123", wire);
        Assert.Contains("softref-marker", wire);
        Assert.DoesNotContain("private-value", wire);
        if (route == Vercel)
            Assert.Contains(GatewayTests.ProviderProgress(wire, "softref"), part => part["data"] is JsonObject);
        var requests = host.Requests.ToArray();
        Assert.Equal(new[] { "/v1/sessions", "/v1/sessions/session-123/messages", "/v1/sessions/session-123/run", "/v1/sessions/session-123/stream" }, requests.Select(r => r.Path));
        Assert.All(requests, r =>
        {
            Assert.Equal("api.softref.com", r.Host);
            Assert.Equal("Bearer " + Softref.Item2, r.Headers["Authorization"]);
        });
        Assert.Equal("vendor/Model", (string?)requests[0].Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), requests[0].Body!["custom"]));
        Assert.Null(requests[0].Body!["authorization"]);
        Assert.Equal("hello", (string?)requests[1].Body!["content"]);
        Assert.True(requests[3].Stream);
    }

    [Fact]
    public async Task Softref_replays_a_native_receipt_without_creating_another_session()
    {
        await using var host = await Start(SoftrefReply);
        using var start = await host.PostAsync(Responses, Request(Responses, "softref/vendor/Model", false, "softref", "{}"), Softref);
        var output = (await Body(start))["output"]!.AsArray();
        var receipt = Assert.Single(output, item => (string?)item?["name"] == "create_softref_session");
        using var resumed = await host.PostAsync(Responses, $$"""
            {"model":"softref/vendor/Model","input":[{{receipt!.ToJsonString()}},{"type":"message","role":"user","content":"next turn"}]}
            """, Softref);
        var result = await Body(resumed);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal("session-123", (string?)result["providerMetadata"]!["softref"]!["session_id"]);
        Assert.Equal(5, (int?)result["usage"]!["total_tokens"]);
        Assert.Single(host.Requests, r => r.Path == "/v1/sessions");
        Assert.Equal("next turn", (string?)host.Requests.Last(r => r.Path.EndsWith("/messages")).Body!["content"]);
    }

    [Fact]
    public async Task Softref_replays_a_saved_vercel_tool_card_on_a_fresh_gateway()
    {
        await using var original = await Start(SoftrefReply);
        using var start = await original.PostAsync(Vercel, Request(Vercel, "softref/vendor/Model", true, "softref", "{}"), Softref);
        var frames = (await GatewayTests.Success(start)).Split('\n')
            .Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        var input = Assert.Single(frames, frame => (string?)frame["type"] == "tool-input-available"
            && (string?)frame["toolName"] == "create_softref_session");
        var id = (string?)input["toolCallId"];
        var result = Assert.Single(frames, frame => (string?)frame["type"] == "tool-output-available" && (string?)frame["toolCallId"] == id);
        var card = new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "create_softref_session", ["toolCallId"] = id,
            ["state"] = "output-available", ["providerExecuted"] = true, ["input"] = input["input"]!.DeepClone(),
            ["output"] = result["output"]!.DeepClone(), ["resultProviderMetadata"] = result["providerMetadata"]!.DeepClone() };
        var history = new JsonArray(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(card) },
            new JsonObject { ["id"] = "u", ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "next turn" }) });
        var request = new JsonObject { ["model"] = "softref/vendor/Model", ["messages"] = history };

        await using var newHost = await Start(SoftrefReply);
        using var resumed = await newHost.PostAsync(Vercel, request.ToJsonString(), Softref);
        Assert.Contains("translated", await GatewayTests.Success(resumed));
        Assert.Equal(new[] { "/v1/sessions/session-123/messages", "/v1/sessions/session-123/run", "/v1/sessions/session-123/stream" },
            newHost.Requests.Select(r => r.Path));
        Assert.Equal("next turn", (string?)newHost.Requests.First().Body!["content"]);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    public async Task Softref_resumes_from_scoped_native_options(string route)
    {
        await using var host = await Start(SoftrefReply);
        var request = JsonNode.Parse(Request(route, "softref/vendor/Model", false, "softref", "{}"))!.AsObject();
        request.Remove("softref");
        request["providerOptions"] = JsonNode.Parse("""{"softref":{"session_id":"session-123"}}""");
        using var response = await host.PostAsync(route, request.ToJsonString(), Softref);
        Assert.Contains("translated", await GatewayTests.Success(response));
        Assert.Equal(3, host.Requests.Count);
        Assert.Equal("/v1/sessions/session-123/messages", host.Requests.First().Path);
    }

    [Fact]
    public async Task Softref_distinguishes_provider_error_from_an_unterminated_stream()
    {
        await using var host = await Start(request => request.Stream ? NamedSse(
            ("session_failed", """{"error":{"message":"upstream unavailable","details":[null,false]},"api_key":"private-value"}""")) : SoftrefReply(request));
        using var response = await host.PostAsync(Responses, Request(Responses, "softref/vendor/Model", false, "softref", "{}"), Softref);
        var body = await Body(response);
        Assert.Equal("failed", (string?)body["status"]);
        Assert.Equal("upstream unavailable", (string?)body["error"]!["message"]);
        Assert.Contains("details", body["providerMetadata"]!.ToJsonString());
        Assert.DoesNotContain("private-value", body.ToJsonString());

        await using var truncated = await Start(request => request.Stream ? NamedSse(("content_delta", """{"text":"partial"}""")) : SoftrefReply(request));
        using var incomplete = await truncated.PostAsync(Responses, Request(Responses, "softref/vendor/Model", false, "softref", "{}"), Softref);
        var partial = await Body(incomplete);
        Assert.Equal("failed", (string?)partial["status"]);
        Assert.Contains("without a terminal event", (string?)partial["error"]!["message"]);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddQuantanova().AddTilde().AddSoftref(),
            additionalHttpClients: ["quantanova", "tilde", "softref", "softref-catalog"]);

    private static string Request(string route, string model, bool stream, string provider, string options)
    {
        var input = route switch
        {
            Responses => "\"input\":\"hello\"",
            Messages => "\"max_tokens\":64,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]",
            Vercel => "\"messages\":[{\"id\":\"u\",\"role\":\"user\",\"parts\":[{\"type\":\"text\",\"text\":\"hello\"}]}]",
            _ => "\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]"
        };
        var scoped = "\"" + provider + "\":" + options;
        if (route == Vercel) scoped = "\"providerMetadata\":{" + scoped + "}";
        return "{\"model\":\"" + model + "\",\"stream\":" + (stream ? "true" : "false") + "," + input + "," + scoped + "}";
    }

    private static HttpResponseMessage SoftrefReply(FixtureHost.UpstreamRequest request) => request.Path switch
    {
        "/v1/sessions" => FixtureHost.Json("""{"id":"session-123","extra":{"apiKey":"private-value"}}"""),
        "/v1/sessions/session-123/messages" => FixtureHost.Json("""{"id":"message-1"}"""),
        "/v1/sessions/session-123/run" => new HttpResponseMessage(HttpStatusCode.Accepted),
        "/v1/sessions/session-123/stream" => NamedSse(
            ("thinking_delta", """{"text":"checking"}"""),
            ("tool_started", """{"name":"lookup","id":"call-1","input":{"term":"hello"}}"""),
            ("tool_completed", """{"name":"lookup","id":"call-1","output":{"matches":[null,0]}}"""),
            ("tool_failed", """{"name":"secondary","error":"not available"}"""),
            ("new_event", """{"softref-marker":[null,0,false]}"""),
            ("content_delta", """{"text":"translated"}"""),
            ("session_idle", """{"usage":{"inputTokens":4,"outputTokens":1,"metering":null}}""")),
        _ => throw new InvalidOperationException($"Unexpected fixture request: {request.Path}")
    };

    private static HttpResponseMessage NamedSse(params (string Event, string Data)[] frames) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(frames.Select(frame => $"event: {frame.Event}\ndata: {frame.Data}\n\n")), Encoding.UTF8, "text/event-stream")
    };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
