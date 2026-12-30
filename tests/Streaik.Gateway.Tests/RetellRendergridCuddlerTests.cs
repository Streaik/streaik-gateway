using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class RetellRendergridCuddlerTests
{
    private static readonly (string, string) Retell = ("X-RetellAI-Key", "retell-fixture-secret");
    private static readonly (string, string) Grid = ("X-Rendergrid-Key", "rg_live_fixture_secret");
    private static readonly (string, string) Cuddler = ("X-Cuddler-Key", "cud_sk_live_fixture_secret");
    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond) => FixtureHost.StartAsync(respond,
        configure: services => services.AddRetellAI().AddRendergrid().AddCuddler().AddStreaikReferences(),
        additionalHttpClients: ["retellai", "rendergrid", "rendergrid-assets", "cuddler", "cuddler-assets"]);
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };

    [Fact]
    public async Task Discovery_is_keyed_paged_typed_and_does_not_expose_agent_variables()
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("api.retellai.com", "/v2/list-agents?limit=1000") => Json("""{"items":[{"agent_id":"a","channel":"chat","tags":{"prod":{"dynamic_variables":{"secret":"private"}}}},{"agent_id":"b","channel":"chat","is_suspended":true}],"has_more":true,"pagination_key":"a b"}"""),
            ("api.retellai.com", "/v2/list-agents?limit=1000&pagination_key=a%20b") => Json("""{"items":[{"agent_id":"v","channel":"voice"}],"has_more":false}"""),
            ("api.rendergrid.io", "/api/public/v1/models") => Json("""{"currency":"USD","models":[{"id":"art","category":"image"},{"id":"clip","category":"video"},{"id":"unsupported","category":"audio"}]}"""),
            ("api.rendergrid.io", "/v1/models") => Json("""{"data":[{"id":"art"},{"id":"Sol","context_window":900000,"max_output_tokens":128000}]}"""),
            ("api.cuddler.ai", "/v1/models") => Json("""{"data":[{"id":"lyria-3","enabled":true,"kind":"music"},{"id":"elevenlabs-v4","enabled":true,"kind":"speech"},{"id":"disabled","enabled":false,"kind":"image"}]}"""),
            ("api.cuddler.ai", "/v1/voices?model=elevenlabs-v4") => Json("""{"data":[{"id":"voice_a","name":"A"}]}"""),
            ("api.cuddler.ai", "/v1/tools") => Json("""{"data":[{"id":"video.upscale","enabled":true},{"id":"image.remove_background","enabled":true}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        await GatewayTests.Success(await host.GetAsync("/v1/models"));
        Assert.Empty(host.Requests);
        var result = await Body(await host.GetAsync("/v1/models", Grid, Retell, Cuddler));
        var models = result["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("language", (string?)models["retellai/chat/a"]!["type"]);
        Assert.Contains("realtime", models["retellai/voice/v"]!["tags"]!.ToJsonString());
        Assert.DoesNotContain("private", result.ToJsonString());
        Assert.DoesNotContain("retellai/chat/b", models.Keys);
        Assert.Equal(900000, (int?)models["rendergrid/Sol"]!["context_window"]);
        Assert.Equal("image", (string?)models["rendergrid/art"]!["type"]);
        Assert.DoesNotContain("rendergrid/unsupported", models.Keys);
        Assert.DoesNotContain("cuddler/disabled", models.Keys);
        Assert.Equal("speech", (string?)models["cuddler/lyria-3"]!["type"]);
        Assert.Contains("voice", models["cuddler/elevenlabs-v4/voice_a"]!["tags"]!.ToJsonString());
        Assert.Equal("video", (string?)models["cuddler/video.upscale"]!["type"]);
        Assert.Equal("image", (string?)models["cuddler/image.remove_background"]!["type"]);
    }

    [Fact]
    public async Task Web_call_uses_v3_and_only_returns_ephemeral_connection_details()
    {
        await using var host = await Start(_ => Json("""{"call_id":"call_1","transport":"gateway","ice_servers":[{"urls":["turn:example.org"],"username":"caller","credential":"temporary"}],"access_token":"join","expires_at":4102444800123,"private":"do-not-return"}""", HttpStatusCode.Created));
        using var response = await host.PostAsync("/api/realtime/token/retellai/voice/agent_v", """{"sessionConfig":{"providerOptions":{"retellai":{"agent_version":"prod"}}}}""", Retell);
        var result = await Body(response);
        var call = Assert.Single(host.Requests);
        Assert.Equal("/v3/create-web-call", call.Path);
        Assert.Equal("Bearer " + Retell.Item2, call.Headers["Authorization"]);
        Assert.Equal("agent_v", (string?)call.Body!["agent_id"]);
        Assert.Equal("prod", (string?)call.Body["agent_version"]);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("join", (string?)result["token"]);
        Assert.Equal(4102444800L, (long?)result["expiresAt"]);
        Assert.Equal("https://api.retellai.com", (string?)result["url"]);
        Assert.Equal("temporary", (string?)result["providerMetadata"]!["retellai"]!["ice_servers"]![0]!["credential"]);
        Assert.DoesNotContain("do-not-return", result.ToJsonString());
        Assert.DoesNotContain(Retell.Item2, result.ToJsonString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PostAsync("/api/realtime/token/retellai/chat/a", "{}", Retell)).StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Retell_replays_protected_session_and_only_sends_new_text()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/create-chat" => Json("""{"chat_status":"ongoing","chat_id":"chat_1","agent_id":"a"}""", HttpStatusCode.Created),
            "/create-chat-completion" => Json("""{"messages":[{"role":"tool_call_invocation","tool_call_id":"t1","name":"lookup","arguments":"{}","thought_signature":"sig"},{"role":"tool_call_result","tool_call_id":"t1","content":"answer"},{"role":"agent","content":"hello"}]}"""),
            "/end-chat/chat_1" when r.Method == "PATCH" => new(HttpStatusCode.NoContent),
            "/get-chat/chat_1" => Json("""{"chat_cost":{"combined_cost":70}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var result = await Body(await host.PostAsync("/v1/responses", """{"model":"retellai/chat/a","input":"first","retellai":{"agent_version":3}}""", Retell));
        Assert.Contains("sig", result.ToJsonString());
        var receipt = result["output"]!.AsArray().Single(x => (string?)x!["name"] == "retellai_session")!;
        var next = new JsonObject { ["model"] = "retellai/chat/a", ["input"] = new JsonArray(receipt.DeepClone(), new JsonObject { ["role"] = "user", ["content"] = "second" }),
            ["retellai"] = new JsonObject { ["end_chat"] = true } };
        var final = await Body(await host.PostAsync("/v1/responses", next.ToJsonString(), Retell));
        Assert.Contains("combined_cost", final.ToJsonString());
        Assert.Equal(3, (int?)Assert.Single(host.Requests, r => r.Path == "/create-chat").Body!["agent_version"]);
        var turns = host.Requests.Where(r => r.Path == "/create-chat-completion").ToArray();
        Assert.Equal(new[] { "first", "second" }, turns.Select(r => (string?)r.Body!["content"]));
        Assert.All(turns, r => Assert.Equal("chat_1", (string?)r.Body!["chat_id"]));
        next["model"] = "retellai/chat/b";
        Assert.Equal(HttpStatusCode.Forbidden, (await host.PostAsync("/v1/responses", next.ToJsonString(), Retell)).StatusCode);
    }

    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/messages")]
    [InlineData("/v1/responses")]
    public async Task Rendergrid_uses_matching_native_text_wire(string path)
    {
        await using var host = await Start(r => Reply(r));
        var input = GatewayTests.Request(path, "rendergrid/gpt-6.2-sol", false);
        Assert.Contains("hello", await GatewayTests.Success(await host.PostAsync(path, input.ToJsonString(), Grid)));
        var request = Assert.Single(host.Requests);
        Assert.Equal(("api.rendergrid.io", path), (request.Host, request.Path));
        Assert.Equal("Bearer " + Grid.Item2, request.Headers["Authorization"]);
        if (path == "/v1/messages") Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
    }

    [Theory]
    [InlineData("gemini", "/v1beta/models/gpt-6.2-sol:streamGenerateContent?alt=sse")]
    [InlineData("interactions", "/v1beta/interactions")]
    public async Task Rendergrid_google_stream_uses_native_terminal_usage(string protocol, string path)
    {
        await using var host = await Start(_ => protocol == "gemini" ? Sse(
            """{"candidates":[{"content":{"parts":[{"text":"hello"}]}}]}""",
            """{"candidates":[{"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":2,"totalTokenCount":3,"cost":0.0123}}""") : Sse(
            """{"event_type":"step.start","index":0,"step":{"type":"model_output"}}""",
            """{"event_type":"step.delta","index":0,"delta":{"type":"text","text":"hello"}}""",
            """{"event_type":"step.stop","index":0}""",
            """{"event_type":"interaction.completed","interaction":{"status":"completed","usage":{"total_input_tokens":1,"total_output_tokens":2,"total_tokens":3,"cost":0.0123}}}""", "[DONE]"));
        var body = """{"model":"rendergrid/gpt-6.2-sol","id":"test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}],"providerMetadata":{"rendergrid":{"protocol":"selected"}}}""".Replace("selected", protocol);
        var raw = await GatewayTests.Success(await host.PostAsync("/api/chat", body, Grid));
        var request = Assert.Single(host.Requests);
        Assert.Equal(path, request.Path);
        Assert.Null(request.Body!["protocol"]);
        Assert.Contains("hello", raw);
        Assert.Contains("0.0123", raw);
    }

    [Fact]
    public async Task Retell_web_chat_preserves_the_hosted_tool_and_session()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/create-chat" => Json("""{"chat_id":"chat_1","agent_id":"a","chat_status":"ongoing"}"""),
            "/create-chat-completion" => Json("""{"messages":[{"role":"tool_call_invocation","tool_call_id":"lookup1","name":"lookup","arguments":"{}"},{"role":"tool_call_result","tool_call_id":"lookup1","content":"done"},{"role":"agent","content":"hello"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        var result = await GatewayTests.Success(await host.PostAsync("/api/chat", """
            {"id":"turn","model":"retellai/chat/a","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}],
             "providerMetadata":{"retellai":{"retell_llm_dynamic_variables":{"name":"Ada"}}}}
            """, Retell));
        Assert.Contains("retellai_session", result);
        Assert.Contains("lookup", result);
        Assert.Contains("providerExecuted", result);
        Assert.Contains("hello", result);
        Assert.Equal("Ada", (string?)host.Requests.First().Body!["retell_llm_dynamic_variables"]!["name"]);
    }

    [Fact]
    public async Task Retell_rejects_long_lived_credentials_and_wrong_transport()
    {
        await using var host = await Start(_ => Json("""{"call_id":"call_1","transport":"gateway","ice_servers":[],"access_token":"retell-fixture-secret","expires_at":4102444800123}"""));
        using var rejected = await host.PostAsync("/api/realtime/token/retellai/voice/v", "{}", Retell);
        Assert.False(rejected.IsSuccessStatusCode);
        Assert.DoesNotContain(Retell.Item2, await rejected.Content.ReadAsStringAsync());
        using var native = await host.PostAsync("/v1/realtime/client_secrets", """{"session":{"model":"retellai/voice/v"}}""", Retell);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, native.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Rendergrid_chat_reads_usage_after_finish_and_keeps_cost_separate_from_tokens()
    {
        await using var host = await Start(_ => Sse(
            """{"id":"c","object":"chat.completion.chunk","created":1,"model":"gpt-6.2-sol","choices":[{"index":0,"delta":{"role":"assistant","content":"hi"},"finish_reason":null}]}""",
            """{"id":"c","object":"chat.completion.chunk","created":1,"model":"gpt-6.2-sol","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            """{"id":"c","object":"chat.completion.chunk","created":1,"model":"gpt-6.2-sol","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":9,"total_tokens":21,"cost":0.00012345}}""", "[DONE]"));
        var result = await GatewayTests.Success(await host.PostAsync("/api/chat", """
            {"model":"rendergrid/gpt-6.2-sol","id":"test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}
            """, Grid));
        Assert.True((bool)Assert.Single(host.Requests).Body!["stream_options"]!["include_usage"]!);
        Assert.Contains("\"gateway\":{\"cost\":0.00012345", result);
        Assert.Contains("prompt_tokens", result);
    }

    [Theory]
    [InlineData("gemini")]
    [InlineData("interactions")]
    public async Task Google_formats_keep_tool_ids_signatures_and_usage(string protocol)
    {
        await using var host = await Start(_ => Json(protocol == "gemini"
            ? """{"candidates":[{"content":{"parts":[{"thoughtSignature":"sig","functionCall":{"id":"call_a","name":"read","args":{}}}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":1,"totalTokenCount":2,"cost":0.02}}"""
            : """{"status":"requires_action","steps":[{"type":"thought","signature":"sig"},{"type":"function_call","id":"call_a","name":"read","arguments":{}}],"usage":{"total_input_tokens":1,"total_output_tokens":1,"total_tokens":2,"cost":0.02}}"""));
        var body = JsonNode.Parse("""{"model":"rendergrid/gpt-6.2-sol","messages":[{"role":"user","content":"hi"}],"rendergrid":{"protocol":"selected"}}""".Replace("selected", protocol))!;
        var result = await Body(await host.PostAsync("/v1/chat/completions", body.ToJsonString(), Grid));
        Assert.Equal(0.02m, (decimal?)result["usage"]!["cost"]);
        var message = result["choices"]![0]!["message"]!;
        Assert.Equal("call_a", (string?)message["tool_calls"]![0]!["id"]);
        body["messages"]!.AsArray().Add(message.DeepClone());
        body["messages"]!.AsArray().Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = "call_a", ["content"] = "{}" });
        await GatewayTests.Success(await host.PostAsync("/v1/chat/completions", body.ToJsonString(), Grid));
        var replay = host.Requests.Last().Body!.ToJsonString();
        Assert.Contains("sig", replay);
        Assert.Contains("call_a", replay);
        Assert.DoesNotContain("protocol", replay);
    }

    [Fact]
    public async Task Cuddler_video_edit_and_studio_upscale_follow_distinct_poll_paths()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/videos" => Json("""{"id":"vid_a","status":"queued","poll_after_seconds":7}""", HttpStatusCode.Accepted),
            "/v1/videos/vid_a" => Json("""{"id":"vid_a","status":"succeeded","usage":{"tokens":53,"usd_micros":12000},"output":{"url":"https://assets.example.org/movie"}}"""),
            "/v1/tools/jobs" => Json("""{"id":"tool_2","status":"queued"}""", HttpStatusCode.Accepted),
            "/v1/tools/jobs/tool_2" => Json("""{"id":"tool_2","status":"succeeded","usage":{"unit":"second","units":5,"usd_micros":12000},"output":{"url":"https://assets.example.org/movie"}}"""),
            "/movie" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var edit = await host.PostAsync("/api/videos", """
            {"model":"cuddler/seedance-2.5","prompt":"change weather","duration":5,
             "providerOptions":{"cuddler":{"task_type":"edit","reference_videos":["https://example.org/source.mp4"]}}}
            """, Cuddler, ("Idempotency-Key", "example-video"));
        var started = await Body(edit);
        Assert.Equal(TimeSpan.FromSeconds(7), edit.Headers.RetryAfter!.Delta);
        var submit = Assert.Single(host.Requests);
        Assert.Equal("example-video", submit.Headers["Idempotency-Key"]);
        Assert.Equal("edit", (string?)submit.Body!["task_type"]);
        var tool = await Body(await host.PostAsync("/api/videos", """
            {"model":"cuddler/video.upscale","resolution":"1080p","providerOptions":{"cuddler":{"source":{"job_id":"vid_12345678901234567890"}}}}
            """, Cuddler));
        Assert.Null(host.Requests.Last().Body!["prompt"]);
        foreach (var job in new[] { started, tool })
        {
            var result = await Body(await host.GetAsync("/api/videos/" + job["operation"], Cuddler));
            Assert.Equal(0.012m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
            Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        }
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    public async Task Terminal_creation_errors_are_not_polled_or_retried(string status)
    {
        await using var host = await Start(_ => Json("""{"id":"img_a","status":"STATUS","error":{"message":"cud_sk_live_fixture_secret"}}""".Replace("STATUS", status), HttpStatusCode.Accepted));
        using var response = await host.PostAsync("/api/images", """{"model":"cuddler/seedream-5","prompt":"draw"}""", Cuddler);
        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain(Cuddler.Item2, await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Rendergrid_edits_upload_inline_references_and_poll_all_accepted_ids()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/public/v1/uploads" => Json("""{"file_id":"ref"}"""),
            "/api/public/v1/images/generate" => Json("""{"id":"one","request_ids":["one","two"],"status":"queued","cost":0.04}""", HttpStatusCode.Accepted),
            "/api/public/v1/creations/one" or "/api/public/v1/creations/two" => Json("""{"status":"completed","result_urls":["https://cdn.rendergrid.io/image.png"]}"""),
            "/image.png" => Binary("image/png"),
            _ => throw new InvalidOperationException(r.Path)
        });
        var result = await Body(await host.PostAsync("/v1/images/edits", """{"model":"rendergrid/nano-banana-3","images":[{"image_url":"data:image/png;base64,AQID"}],"prompt":"edit","n":2}""", Grid));
        Assert.Equal(2, result["data"]!.AsArray().Count);
        Assert.Equal(0.08m, (decimal?)result["usage"]!["cost"]);
        var create = Assert.Single(host.Requests, r => r.Path.EndsWith("/generate"));
        Assert.Equal("ref", (string?)create.Body!["image_file_ids"]![0]);
        Assert.True(create.Headers.ContainsKey("X-Idempotency-Key"));
        Assert.All(host.Requests.Where(r => r.Host == "cdn.rendergrid.io"), r => Assert.False(r.Headers.ContainsKey("Authorization")));
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(14, 14)]
    public async Task Video_operation_protects_id_observes_retry_and_uses_settlement_not_hold(int retry, int expected)
    {
        var accepted = Json("""{"id":"video1","status":"queued","cost":2}""", HttpStatusCode.Accepted);
        accepted.Headers.RetryAfter = new(TimeSpan.FromSeconds(retry));
        await using var host = await Start(r => r.Path switch
        {
            "/api/public/v1/videos/generate" => accepted,
            "/api/public/v1/creations/video1" => Json("""{"status":"completed","video":{"final_cost":0.7,"billed_seconds":5},"result_urls":["https://cdn.rendergrid.io/result.mp4?token=private"]}"""),
            "/result.mp4?token=private" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/videos", """{"model":"rendergrid/seedance-2.5","prompt":"animate","providerOptions":{"rendergrid":{"duration":"auto"}}}""", Grid);
        var started = await Body(response);
        Assert.Equal(TimeSpan.FromSeconds(expected), response.Headers.RetryAfter!.Delta);
        Assert.Null(started["providerMetadata"]!["gateway"]);
        var done = await Body(await host.GetAsync("/api/videos/" + started["operation"], Grid));
        Assert.Equal(0.7m, (decimal?)done["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal("AQID", (string?)done["videos"]![0]!["data"]);
        Assert.DoesNotContain("private", done.ToJsonString());
    }

    [Fact]
    public async Task Studio_upload_uses_signed_headers_without_api_key_then_polls_the_job()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/uploads" => Json("""{"id":"upl_1","status":"pending","upload_url":"https://assets.example.org/put","upload_headers":{"Content-Type":"image/png","x-test":"signed"}}"""),
            "/put" when r.Method == "PUT" => new(HttpStatusCode.OK),
            "/v1/uploads/upl_1/complete" => Json("""{"status":"ready","id":"upl_1"}"""),
            "/v1/tools/jobs" => Json("""{"status":"running","id":"tool_1"}""", HttpStatusCode.Accepted),
            "/v1/tools/jobs/tool_1" => Json("""{"id":"tool_1","status":"succeeded","output":{"url":"https://assets.example.org/file"},"usage":{"unit":"image","units":1,"usd_micros":10000}}"""),
            "/file" => Binary("image/png"),
            _ => throw new InvalidOperationException(r.Path)
        });
        var result = await Body(await host.PostAsync("/api/images", """{"model":"cuddler/image.remove_background","files":[{"type":"file","mediaType":"image/png","data":"AQID"}]}""", Cuddler));
        Assert.Equal(0.01m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        var submit = Assert.Single(host.Requests, r => r.Path == "/v1/tools/jobs");
        Assert.Equal("upl_1", (string?)submit.Body!["source"]!["upload_id"]);
        Assert.Null(submit.Body["model"]);
        Assert.True(submit.Headers.ContainsKey("Idempotency-Key"));
        Assert.Equal("signed", Assert.Single(host.Requests, r => r.Method == "PUT").Headers["x-test"]);
        Assert.All(host.Requests.Where(r => r.Host == "assets.example.org"), r => Assert.False(r.Headers.ContainsKey("Authorization")));
    }

    [Theory]
    [InlineData("elevenlabs-v4/voice_a", "/v1/speech", "text")]
    [InlineData("lyria-3", "/v1/music", "prompt")]
    public async Task Cuddler_audio_returns_inline_mp3_and_settled_zero(string model, string path, string field)
    {
        await using var host = await Start(r => r.Host == "api.cuddler.ai" ? Json("""{"status":"succeeded","id":"aud_1","estimate":{"usd":"1.0"},"usage":{"usd":"0.000000","units":1},"output":{"url":"https://assets.example.org/audio"}}""") : Binary("audio/mpeg"));
        var result = await Body(await host.PostAsync("/api/speech", """{"model":"cuddler/MODEL","text":"hello"}""".Replace("MODEL", model), Cuddler));
        var submit = Assert.Single(host.Requests, r => r.Path == path);
        Assert.Equal("hello", (string?)submit.Body![field]);
        if (field == "text") Assert.Equal("voice_a", (string?)submit.Body["voice_id"]);
        Assert.Equal(0m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Contains("AQID", result.ToJsonString());
    }
}
