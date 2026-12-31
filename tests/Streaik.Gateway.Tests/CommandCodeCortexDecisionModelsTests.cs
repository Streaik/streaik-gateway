using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class CommandCodeCortexDecisionModelsTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private static readonly (string Name, string Value) CommandCode = ("X-CommandCode-Key", "fixture-commandcode");
    private static readonly (string Name, string Value) Cortex = ("X-Cortex-Key", "fixture-cortex");
    private static readonly (string Name, string Value) Decisions = ("X-DecisionModels-Key", "fixture-decisions");

    [Fact]
    public async Task Catalogs_discover_native_models_and_keep_distinct_Cortex_backends()
    {
        const string native = "vendor/Model";
        await using var host = await Start(sent => (sent.Host, sent.Path) switch
        {
            ("api.commandcode.ai", "/provider/v1/models") => FixtureHost.Json("""{"data":[{"id":"code","name":"Code","context_length":8192}]}"""),
            ("api.decisionmodels.io", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"s1-vision","max_input_tokens":8000,"tags":["vision"]}]}"""),
            ("api.claude.gg" or "claude.gg" or "codex.claude.gg", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"fixture"}]}"""),
            _ => throw new InvalidOperationException($"Unexpected catalog: {sent.Host}{sent.Path}")
        });
        using var response = await host.GetAsync("/v1/models", CommandCode, Cortex, Decisions);
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal(8192, (int?)models["commandcode/code"]!["context_window"]);
        Assert.Equal("language", (string?)models["commandcode/code"]!["type"]);
        Assert.Equal("decision", (string?)models["commandcode/typesafe/jev"]!["type"]);
        Assert.Equal("decision", (string?)models["decisionmodels/s1-vision"]!["type"]);
        Assert.Equal(8000, (int?)models["decisionmodels/s1-vision"]!["context_window"]);
        foreach (var backend in new[] { "api", "claude", "codex" })
            Assert.Equal("fixture", (string?)models[$"cortex/{backend}/{native}"]!["owned_by"]);
        Assert.Equal(5, host.Requests.Count);
        Assert.All(host.Requests, sent => Assert.Equal("Bearer " + (sent.Host switch
        {
            "api.commandcode.ai" => CommandCode.Value, "api.decisionmodels.io" => Decisions.Value, _ => Cortex.Value
        }), sent.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("commandcode/code", Chat, Chat, false, "api.commandcode.ai", "code")]
    [InlineData("commandcode/code", Chat, Chat, true, "api.commandcode.ai", "code")]
    [InlineData("commandcode/claude-model", Messages, Messages, false, "api.commandcode.ai", "claude-model")]
    [InlineData("commandcode/claude-model", Messages, Messages, true, "api.commandcode.ai", "claude-model")]
    [InlineData("commandcode/code", Responses, Responses, false, "api.commandcode.ai", "code")]
    [InlineData("commandcode/code", Responses, Responses, true, "api.commandcode.ai", "code")]
    [InlineData("commandcode/chat-only", Responses, Chat, true, "api.commandcode.ai", "chat-only")]
    [InlineData("commandcode/code", Vercel, Chat, true, "api.commandcode.ai", "code")]
    [InlineData("cortex/vendor/Model", Chat, Chat, false, "api.claude.gg", "vendor/Model")]
    [InlineData("cortex/api/vendor/Model", Chat, Chat, true, "api.claude.gg", "vendor/Model")]
    [InlineData("cortex/claude/vendor/Model", Messages, Chat, false, "claude.gg", "vendor/Model")]
    [InlineData("cortex/codex/vendor/Model", Messages, Chat, true, "codex.claude.gg", "vendor/Model")]
    [InlineData("cortex/claude/vendor/Model", Responses, Chat, false, "claude.gg", "vendor/Model")]
    [InlineData("cortex/codex/vendor/Model", Responses, Chat, true, "codex.claude.gg", "vendor/Model")]
    [InlineData("cortex/codex/vendor/Model", Vercel, Chat, true, "codex.claude.gg", "vendor/Model")]
    public async Task Text_turns_use_native_endpoints_or_existing_bridges_and_keep_raw_metadata(string model, string ingress,
        string nativeProtocol, bool stream, string upstreamHost, string nativeModel)
    {
        await using var host = await Start(sent => sent.Path == "/provider/v1/models" ? Catalog() : FixtureHost.Reply(sent with { Path = nativeProtocol }));
        var (provider, key) = model.StartsWith("commandcode/", StringComparison.Ordinal) ? ("commandcode", CommandCode) : ("cortex", Cortex);
        var options = JsonNode.Parse("""{"trace":{"values":[1,null,{"future":true}]},"authorization":"spoofed","model":"spoofed","stream":false}""");
        var turn = JsonNode.Parse(ingress switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""",
            Vercel => """{"id":"test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        turn["model"] = model;
        if (ingress == Vercel) turn["providerMetadata"] = new JsonObject { [provider] = options };
        else { turn["stream"] = stream; turn[provider] = options; }
        using var response = await host.PostAsync(ingress, turn.ToJsonString(), key, Decisions, ("X-NOT-Forwarded", "drop"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(nativeProtocol == Messages && stream ? "future_content" : "future_response", wire);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        if (provider == "commandcode")
        {
            Assert.False(sent.Headers.ContainsKey("x-cmd-zdr"));
            Assert.Equal(ingress == Vercel ? "test" : response.Headers.GetValues("X-Streaik-Conversation-Id").Single(), sent.Headers["CommandCode-Session-Id"]);
        }
        Assert.Equal(upstreamHost, sent.Host);
        Assert.Equal((provider == "commandcode" ? "/provider" : "") + nativeProtocol, sent.Path);
        Assert.Equal("POST", sent.Method);
        Assert.Equal("Bearer " + key.Value, sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey(Decisions.Name));
        Assert.False(sent.Headers.ContainsKey("X-NOT-Forwarded"));
        Assert.Equal(nativeModel, (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(stream, (bool?)sent.Body["stream"] ?? false);
        Assert.True((bool?)sent.Body["trace"]!["values"]![2]!["future"]);
        Assert.Null(sent.Body["trace"]!["values"]![1]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
        if (nativeProtocol == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    private static HttpResponseMessage Catalog() => FixtureHost.Json("""
        {"data":[{"id":"code","supported_endpoints":["/chat/completions","/responses"]},
        {"id":"claude-model","supported_endpoints":["/messages"]},{"id":"chat-only","supported_endpoints":["/chat/completions"]}]}
        """);

    [Fact]
    public async Task CommandCode_sessions_follow_conversation_across_native_and_bridged_turns()
    {
        await using var host = await Start(sent => sent.Method == "GET" ? Catalog() : FixtureHost.Reply(sent with { Path = sent.Path[9..] }));
        foreach (var (surface, model, session) in new[] { (Chat, "code", "one"), (Responses, "code", "one"), (Chat, "claude-model", "two") })
        {
            using var response = await host.PostAsync(surface, GatewayTests.Request(surface, "commandcode/" + model, false).ToJsonString(),
                CommandCode, ("X-Streaik-Conversation-Id", session), ("x-cmd-zdr", "1"));
            await GatewayTests.Success(response);
            var sent = host.Requests.Last();
            Assert.Equal(session, sent.Headers["CommandCode-Session-Id"]);
            Assert.Equal("1", sent.Headers["x-cmd-zdr"]);
            Assert.False(sent.Headers.ContainsKey("X-Streaik-Conversation-Id"));
            Assert.Equal("/provider" + (model == "claude-model" ? Messages : surface), sent.Path);
        }
        using var invalid = await host.PostAsync(Chat, GatewayTests.Request(Chat, "commandcode/code", false).ToJsonString(),
            CommandCode, ("CommandCode-Session-Id", new string('a', 257)));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(3, host.Requests.Count(r => r.Method == "POST"));
    }

    [Fact]
    public async Task CommandCode_SystemOne_uses_decision_shape_and_never_retries_without_ZDR()
    {
        await using var host = await Start(sent => sent.Headers.ContainsKey("x-cmd-zdr")
            ? FixtureHost.Json("""{"error":{"code":"cmd_zdr_no_providers","message":"No ZDR providers"}}""", HttpStatusCode.UnprocessableEntity)
            : FixtureHost.Json("""{"model":"typesafe/jev","answers":{"urgent":{"type":"noul","noul":0.9}},"usage":{"input_tokens":4,"output_tokens":1}}"""));
        const string input = """{"model":"commandcode/typesafe/jev","input":"Evidence","questions":[{"name":"urgent","type":"predicate","instructions":"Urgent?"}]}""";
        using var response = await host.PostAsync("/v1/decisions", input, CommandCode, ("CommandCode-Session-Id", "omit"));
        var result = await Json(response);
        Assert.Equal(0.9, (double?)result["answers"]![0]!["probability"]);
        Assert.Equal(5, (int?)result["usage"]!["total_tokens"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/provider/v1/systemone", sent.Path);
        Assert.Equal("Evidence", (string?)sent.Body!["state"]);
        Assert.Equal("noul", (string?)sent.Body["questions"]!["urgent"]!["type"]);
        Assert.Null(sent.Body["stream"]);
        Assert.False(sent.Headers.ContainsKey("CommandCode-Session-Id"));
        using var denied = await host.PostAsync("/v1/decisions", input, CommandCode, ("x-cmd-zdr", "1"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, denied.StatusCode);
        Assert.Contains("cmd_zdr_no_providers", await denied.Content.ReadAsStringAsync());
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task OpenAI_decisions_preserve_choice_types_score_and_raw_JSON()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"model":"s1-pro","answers":{"question-2":{"type":"score","score":0.75,"confidence":0.75,"probabilities":{"0":0.25,"1":0.75}},
              "question-1":{"type":"choice","choice":"option-1","confidence":0.7,"probabilities":{"true":0.3,"option-1":0.7}},
              "question-0":{"type":"noul","noul":0.4}},"usage":{"input_tokens":6,"output_tokens":3},"diagnostics":{"trace":[true,null,{"code":7}]}}
            """));
        using var response = await host.PostAsync("/v1/decisions", """
            {"model":"decisionmodels/s1-pro","input":"Evidence","providerOptions":{"decisionmodels":{"region":"EU"}},"questions":[
              {"type":"predicate","name":"first","instructions":"Check"},
              {"type":"choice","name":"second","instructions":"Choose","choices":[{"value":"true","description":"String"},{"value":true,"description":"Boolean"}]},
              {"type":"score","name":"third","instructions":"Score","levels":[{"label":"low"},{"label":"high","description":"Clear"}]}]}
            """, Decisions, ("S1-Region", "eu"));
        var result = await Json(response);
        Assert.Equal(9, (int?)result["usage"]!["total_tokens"]);
        Assert.Equal("first", (string?)result["answers"]![0]!["name"]);
        Assert.Equal(0.4, (double?)result["answers"]![0]!["probability"]);
        Assert.True((bool?)result["answers"]![1]!["choice"]);
        Assert.Equal("true", (string?)result["answers"]![1]!["probabilities"]![0]!["value"]);
        Assert.Equal(0.75, (double?)result["answers"]![2]!["score"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[true,null,{\"code\":7}]"), result["providerMetadata"]!["decisionmodels"]!["diagnostics"]!["trace"]));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.decisionmodels.io", sent.Host);
        Assert.Equal("/v1/systemone", sent.Path);
        Assert.Equal("Bearer " + Decisions.Value, sent.Headers["Authorization"]);
        Assert.Equal("eu", sent.Headers["S1-Region"]);
        Assert.Equal("s1-pro", (string?)sent.Body!["model"]);
        Assert.Equal("Evidence", (string?)sent.Body["state"]);
        Assert.Equal("Boolean", (string?)sent.Body["questions"]!["question-1"]!["criteria"]!["option-1"]);
        Assert.Equal("high: Clear", (string?)sent.Body["questions"]!["question-2"]!["criteria"]![1]);
        Assert.Null(sent.Body["providerOptions"]);
    }

    [Fact]
    public async Task Vercel_decisions_route_inline_image_and_boolean_criteria_to_multimodal()
    {
        await using var host = await Start(_ =>
        {
            var reply = FixtureHost.Json("""
                {"model":"s1-vision","answers":{"question-0":{"type":"noul","noul":0.8}},"usage":{"input_tokens":6,"output_tokens":3},"diagnostics":{"items":[{"details":null}]}}
                """);
            reply.Headers.Add("x-request-id", "dec-1");
            reply.Headers.Add("x-internal-header", "not-metadata");
            return reply;
        });
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"decisionmodels/s1-vision","state":[{"type":"text","text":"Evidence"},
              {"type":"file","mediaType":"image/png","data":{"type":"data","data":"aGVsbG8="}}],
              "questions":{"usable":{"type":"boolean","instructions":"Check","criteria":{"true":"Clear","false":"Unclear"}}},
              "providerOptions":{"decisionmodels":{"region":"global"}}}
            """, Decisions);
        var result = await Json(response);
        Assert.Equal(0.8, (double?)result["answers"]!["usable"]!["probability"]);
        Assert.Equal("dec-1", (string?)result["response"]!["id"]);
        var headers = result["response"]!["headers"]!.AsObject().ToDictionary(item => item.Key, item => (string?)item.Value, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("dec-1", headers["x-request-id"]);
        Assert.False(headers.ContainsKey("x-internal-header"));
        Assert.True(JsonNode.DeepEquals(result["response"]!["body"], result["providerMetadata"]!["decisionmodels"]));
        Assert.Contains("details", result["providerMetadata"]!["decisionmodels"]!["diagnostics"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/multimodal", sent.Path);
        Assert.Equal("global", sent.Headers["S1-Region"]);
        Assert.Equal("Evidence", (string?)sent.Body!["state"]);
        Assert.Equal("data:image/png;base64,aGVsbG8=", (string?)sent.Body["images"]![0]);
        Assert.Equal("noul", (string?)sent.Body["questions"]!["question-0"]!["type"]);
        Assert.Equal("Clear", (string?)sent.Body["questions"]!["question-0"]!["criteria"]!["true"]);
    }

    [Theory]
    [InlineData("s1-fast", "\"ok\"", "eu", "global")]
    [InlineData("s1-vision", "[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"test\"},{\"type\":\"input_image\",\"image_url\":\"https://example.com/img.png\"}]}]", "global", "global")]
    [InlineData("s1-fast", "[{\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"test\"},{\"type\":\"input_image\",\"image_url\":\"data:image/png;base64,aA==\"}]}]", "eu", "eu")]
    public async Task Decision_models_reject_invalid_region_or_image_without_upstream_call(string model, string input, string region, string header)
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request"));
        using var response = await host.PostAsync("/v1/decisions", $$$$"""
            {"model":"decisionmodels/{{{{model}}}}","input":{{{{input}}}},"questions":[{"type":"predicate","instructions":"check"}],"providerOptions":{"decisionmodels":{"region":"{{{{region}}}}"}}}
            """, Decisions, ("S1-Region", header));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddCommandCode().AddCortex().AddDecisionModels(),
            additionalHttpClients: ["commandcode", "cortex", "decisionmodels"]);

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
