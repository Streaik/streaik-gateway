using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class QualquerModeloOmnaraFourHzTests
{
    private static readonly (string, string) Q = ("X-QualquerModelo-Key", "qm-fixture");
    private static readonly (string, string) O = ("X-Omnara-Key", "omnara-fixture");
    private static readonly (string, string) F = ("X-FourHz-Key", "fourhz-fixture");
    private const string Model = "omnara/agent/org_a/proj_a/aprf_a";
    private const string Root = "/v1/orgs/org_a/projects/proj_a/agents";
    private const string Agent = Root + "/agt_a";
    private const string Launch = """{"agent":{"id":"agt_a","agent_profile_id":"aprf_a"},"agent_input":{"id":"input_a"}}""";
    private const string End = """
        event: model_output
        data: {"agent_id":"agt_a","turn_id":"t","sequence":4,"model_call_context_id":"m","stop_reason":"end_turn","content_blocks":[{"type":"text","text":"Hello"}],"usage":{"input_tokens_total":2,"output_tokens_total":1,"cache_read_input_tokens":0}}
        """;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, configure: s => s.AddQualquerModelo().AddOmnara().AddFourHz().AddStreaikReferences(),
            additionalHttpClients: ["qualquermodelo", "omnara", "fourhz"]);
    private static HttpResponseMessage Stream(string frames) => new() { Content = new StringContent(frames.ReplaceLineEndings("\n") + "\n\n", Encoding.UTF8, "text/event-stream") };
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    [Fact]
    public async Task Discovery_uses_exact_routes_and_paginates_profiles_without_usage_requests()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"vendor/test","free_routes":[{"route_id":"vendor/test:fastest"}]}]}"""),
            "/v1/orgs" => FixtureHost.Json("""{"data":[{"id":"org_a"}]}"""),
            "/v1/orgs/org_a/agent-profiles" => FixtureHost.Json("""{"data":[],"next_cursor":"a+b"}"""),
            "/v1/orgs/org_a/agent-profiles?cursor=a%2Bb" => FixtureHost.Json("""{"data":[{"id":"aprf_a","org_id":"org_a","project_id":"proj_a","name":"Agent"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var rows = (await Read(await host.GetAsync("/v1/models", Q, O, F)))["data"]!.AsArray();
        Assert.Contains(rows, item => (string?)item!["id"] == Model && item["tags"]!.ToJsonString().Contains("steering"));
        Assert.Contains(rows, item => (string?)item!["id"] == "qualquermodelo/vendor/test:fastest");
        Assert.Equal(4, rows.Count(item => ((string?)item!["id"])!.StartsWith("fourhz/") && item["tags"]!.ToJsonString().Contains("realtime")));
    }

    [Theory]
    [InlineData("fourhz-spectrum")]
    [InlineData("fourhz-focus")]
    [InlineData("AmphionLive-Pro/light")]
    [InlineData("AmphionLive-Pro/thinking")]
    public async Task Realtime_tickets_are_resource_specific_and_uncached(string model)
    {
        var agent = model.StartsWith("Amphion");
        await using var host = await Start(r =>
        {
            Assert.Equal("api.fourhz.ai", r.Host);
            Assert.Equal(agent ? "Bearer " + F.Item2 : F.Item2, r.Headers["Authorization"]);
            Assert.Equal(agent ? "/auth/v1/ephemeral-tokens" : "/v1/token?expires_in_seconds=60", r.Path);
            if (agent) Assert.Equal("speech.realtime", (string?)r.Body!["resource"]);
            return FixtureHost.Json(agent ? """{"access_token":"agent-ticket"}""" : """{"token":"asr-ticket"}""");
        });
        for (var i = 0; i < 2; i++)
        {
            using var response = await host.PostAsync("/api/realtime/token/fourhz/" + model, "{}", F);
            var value = await Read(response);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.DoesNotContain(F.Item2, value.ToJsonString());
            Assert.DoesNotContain("ticket", (string)value["url"]!);
            Assert.Contains(agent ? "engine=" + model.Split('/')[1] : "speech_model=" + model, (string)value["url"]!);
        }
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(30, "fourhz-spectrum")]
    [InlineData(30, "fourhz-focus")]
    [InlineData(31, "fourhz-spectrum")]
    [InlineData(31, "fourhz-focus")]
    public async Task File_boundary_uses_one_submission_and_preserves_results(int seconds, string model)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(F.Item2, r.Headers["Authorization"]);
            Assert.DoesNotContain("callback_url", r.RawBody);
            if (seconds == 30)
            {
                Assert.Equal("/v1/asr/sync", r.Path);
                Assert.Contains(model, r.RawBody);
                if (model == "fourhz-focus") Assert.Contains("enr_test", r.RawBody);
                return FixtureHost.Json("""{"text":"hi","audio_duration_ms":30000,"emotion_status":"degraded"}""");
            }
            return r.Path switch
            {
                "/v1/asr/pre-recorded/upload" => FixtureHost.Json("""{"upload_url":"https://api.fourhz.ai/v1/asr/pre-recorded/upload/x"}"""),
                "/v1/asr/pre-recorded/transcript" when (string?)r.Body!["speech_model"] == model && r.Body["audio_url"] != null => FixtureHost.Json("""{"id":"tr_test","status":"queued"}"""),
                "/v1/asr/pre-recorded/transcript/tr_test" => FixtureHost.Json("""{"id":"tr_test","text":"hi","audio_duration":31,"emotion_status":"degraded","status":"completed"}"""),
                _ => throw new InvalidOperationException(r.Path)
            };
        });
        var wav = new byte[44 + seconds * 32000];
        using (var writer = new BinaryWriter(new MemoryStream(wav)))
        {
            writer.Write("RIFF"u8); writer.Write(wav.Length - 8); writer.Write("WAVEfmt "u8); writer.Write(16); writer.Write(65537);
            writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(wav.Length - 44);
        }
        using var form = new MultipartFormDataContent { { new StringContent("fourhz/" + model), "model" },
            { new ByteArrayContent(wav) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav" } };
        if (model == "fourhz-focus")
        {
            form.Add(new StringContent("enr_test"), "fourhz_enrollment_id");
            form.Add(new StringContent("false"), "speaker_vad");
        }
        else form.Add(new StringContent("""{"cleanup_level":"light","text_emotion":true}"""), "config");
        var result = await Read(await host.PostFormAsync("/v1/audio/transcriptions", form, F));
        Assert.Equal("degraded", (string?)result["emotion_status"]);
        Assert.Equal(seconds, (double)result["duration"]!);
        Assert.Equal(seconds == 30 ? 1 : 3, host.Requests.Count);
    }

    [Fact]
    public async Task QualquerModelo_routes_chat_tools_stream_and_inline_images()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer " + Q.Item2, r.Headers["Authorization"]);
            if (r.Path == "/v1/images/generations") return FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"}]}""");
            Assert.Equal("/v1/chat/completions", r.Path);
            Assert.Equal("vendor/model:fastest", (string?)r.Body!["model"]);
            Assert.Equal("lookup", (string?)r.Body["tools"]![0]!["function"]!["name"]);
            return (bool?)r.Body["stream"] == true ? Stream("""
                data: {"id":"a","object":"chat.completion.chunk","created":1,"model":"vendor/model:fastest","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}

                data: [DONE]
                """) : FixtureHost.Json("""{"id":"a","object":"chat.completion","model":"vendor/model:fastest","created":1,"choices":[{"index":0,"message":{"role":"assistant","tool_calls":[{"id":"call_a","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":1,"completion_tokens":2,"total_tokens":3}}""");
        });
        const string body = """{"model":"qualquermodelo/vendor/model:fastest","stream":false,"messages":[{"role":"user","content":"hi"}],"tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}""";
        Assert.Contains("call_a", await GatewayTests.Success(await host.PostAsync("/v1/chat/completions", body, Q)));
        Assert.Contains("hello", await GatewayTests.Success(await host.PostAsync("/v1/chat/completions", body.Replace("false", "true"), Q)));
        Assert.Contains("AQID", await GatewayTests.Success(await host.PostAsync("/v1/images/generations", """{"model":"qualquermodelo/vendor/image","prompt":"test"}""", Q)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Omnara_resolves_only_the_open_interaction_then_resumes_from_the_durable_cursor(bool permission)
    {
        var resolved = false;
        var row = JsonNode.Parse("""{"id":"int_a","agent_id":"agt_a","tool_call_id":"tool_a","state":"open","request":{"title":"Choose","questions":[{"prompt":"Confirm?","options":[{"label":"Allow"},{"label":"Deny"}]}]}}""")!;
        row["interaction_kind"] = permission ? "permission" : "question";
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer " + O.Item2, r.Headers["Authorization"]);
            switch (r.Path)
            {
                case Root: Assert.Equal("aprf_a", (string?)r.Body!["profile"]); return FixtureHost.Json(Launch);
                case Agent + "/events/stream?after_sequence=0&stream_deltas=true": return Stream("""
                    event: agent_input
                    data: {"agent_id":"agt_a","agent_input_id":"input_a","turn_id":"t","sequence":1}

                    event: tool_call_update
                    data: {"agent_id":"agt_a","interaction_update":{"id":"int_a","state":"open"}}
                    """);
                case Agent + "/interactions?state=open&include_subagents=true": return FixtureHost.Json(resolved ? """{"data":[]}""" : "{\"data\":[" + row.ToJsonString() + "]}");
                case Agent + "/interactions/int_a/resolve":
                    Assert.False(resolved); resolved = true;
                    Assert.Equal(permission ? 1 : 0, (int)r.Body!["answers"]![0]!["option_indices"]![0]!);
                    return FixtureHost.Json("""{"id":"int_a","state":"resolved"}""");
                case Agent + "/events/stream?after_sequence=1&stream_deltas=true": return Stream("event: model_output_delta\ndata: {\"turn_id\":\"t\",\"model_call_context_id\":\"m\",\"event\":{\"kind\":\"text_delta\",\"delta\":\"He\"}}\n\n" + End);
                default: throw new InvalidOperationException(r.Path);
            }
        });
        var start = await Read(await host.PostAsync("/v1/responses", new JsonObject { ["model"] = Model, ["input"] = "hello" }.ToJsonString(), O));
        var output = start["output"]!.AsArray();
        var action = output.Last()!;
        Assert.Equal(permission ? "mcp_approval_request" : "function_call", (string?)action["type"]);
        output.Add(permission ? new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = (string?)action["id"], ["approve"] = false }
            : new JsonObject { ["type"] = "function_call_output", ["call_id"] = (string?)action["call_id"], ["output"] = """{"action":"accept","content":{"q0":"0"}}""" });
        var next = new JsonObject { ["model"] = Model, ["input"] = output.DeepClone() };
        if (permission)
        {
            using var invalid = await host.PostAsync("/v1/responses", next.ToJsonString(), O);
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, invalid.StatusCode);
            Assert.False(resolved);
            next["streaik_mcp_approvals"] = start["metadata"]!["streaik_mcp_approvals"]!.DeepClone();
        }
        var result = await Read(await host.PostAsync("/v1/responses", next.ToJsonString(), O));
        Assert.True(resolved);
        Assert.Equal(3, (int)result["usage"]!["total_tokens"]!);
        Assert.Contains("Hello", result["output"]!.ToJsonString());
        Assert.Single(host.Requests, r => r.Path == Root);
    }

    [Fact]
    public async Task Chat_stream_exposes_a_protected_steering_reference_and_a_distinct_continuation()
    {
        var submission = Guid.NewGuid();
        await using var host = await Start(r => r.Path switch
        {
            Root => FixtureHost.Json(Launch),
            Agent + "/events/stream?after_sequence=0&stream_deltas=true" => Stream("""
                event: agent_input
                data: {"agent_id":"agt_a","agent_input_id":"input_a","turn_id":"t","sequence":1}

                """ + "\n" + End),
            Agent + "/inputs" when r.Headers["Idempotency-Key"] == submission.ToString() && (string?)r.Body!["delivery_mode"] == "steering"
                => FixtureHost.Json("""{"agent_input":{"id":"input_steer","agent_id":"agt_a"}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var body = new JsonObject { ["model"] = Model, ["id"] = "chat", ["messages"] = JsonNode.Parse("""[{"id":"a","role":"user","parts":[{"type":"text","text":"hi"}]}]""") };
        var stream = await GatewayTests.Success(await host.PostAsync("/api/chat", body.ToJsonString(), O));
        Assert.Contains("Hello", stream);
        var sessions = stream.Split('\n').Where(line => line.StartsWith("data: {")).Select(line => JsonNode.Parse(line[6..])!)
            .Where(item => (string?)item["type"] == "tool-output-available" && ((string?)item["toolCallId"])?.StartsWith("omnara-session-") == true)
            .Select(item => item["output"]!).ToArray();
        Assert.Equal(2, sessions.Length);
        Assert.True((bool)sessions.First()["active"]!);
        Assert.False((bool)sessions.Last()["active"]!);
        var control = new { model = Model, messages = new object[0], providerMetadata = new { omnara = new { session_reference = (string?)sessions.First()["receipt"],
            session_input = new { text = "stay concise", submission_id = submission } } } };
        var accepted = await Read(await host.PostAsync("/api/chat", System.Text.Json.JsonSerializer.Serialize(control), O));
        Assert.True((bool)accepted["accepted"]!);
        Assert.Single(host.Requests, r => r.Path == Agent + "/inputs");
    }
}
