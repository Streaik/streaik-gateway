using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class InferwayXpanderTests
{
    private static readonly (string, string) InferwayKey = ("X-Inferway-Key", "inferway-fixture-key");
    private static readonly (string, string) XpanderKey = ("X-Xpander-Key", "xpander-fixture-key");
    private const string Conversation = "/v1/agents/agent-1/conversations";
    private const string Session = Conversation + "/conversation-1";
    private const string Created = """{"type":"task_created","task_id":"conversation-1","data":{"id":"conversation-1","agent_id":"agent-1"}}""";
    private const string Started = """{"type":"turn_started","task_id":"conversation-1","data":{"conversation_id":"conversation-1","turn":1,"status":"executing"}}""";
    private const string Finished = """{"type":"turn_finished","task_id":"conversation-1","data":{"conversation_id":"conversation-1","turn":1,"status":"completed","result":"Hello world","awaiting_input":false,"ended":true}}""";
    private const string Catalog = """
        {"data":[
          {"id":"vendor/text","supports_chat_completions":true,"context_length":1000,"capabilities":["image_input"],"pricing":{"input":1,"output":2},"effective_pricing":{"currency":"USD","input":"0.4","output":"0.8","input_cache_write_5m":"1","input_cache_write_1h":"2","discount":{"factor":"0.4"}}},
          {"id":"vendor/cny","supports_chat_completions":true,"effective_pricing":{"currency":"CNY","input":"2","output":"3"}},
          {"id":"vendor/tier","supports_chat_completions":true,"effective_pricing":{"currency":"USD","input":"0.04","output":"0.20","long_context":{"threshold_tokens":272000,"input":"0.08","output":"0.30"}}},
          {"id":"typesafe/jev-1.14","supports_chat_completions":false,"endpoint":"/v1/systemone","context_length":65536,"pricing":{"input":0.034,"output":0}},
          {"id":"vendor/other","supports_chat_completions":false}],
         "async_interactions":[
          {"product_sku_id":"inferway/image-fixture","available":true,"modality":"image","output_modalities":["image"],"available_modes":["t2i"],"interaction_contract_version":"v1","capability_profile":{"sizes":[[1024,768]],"user_fields":["prompt","width","height"]},"pricing":{"currency":"CNY","billable_unit":"images","price_version_id":"v-image","list_price":"0.09","effective_price":"0.075","amount_quantum":"1E-12"}},
          {"product_sku_id":"inferway/image-fixture","available":true,"modality":"image","available_modes":["t2i"],"interaction_contract_version":"v1"},
          {"product_sku_id":"inferway/video-fixture","available":true,"modality":"video","available_modes":["t2v"],"interaction_contract_version":"v1","capability_profile":{"duration_seconds":[5],"user_fields":["prompt","duration_seconds"]},"pricing":{"currency":"USD","billable_unit":"video_seconds","effective_price":"0.06"}},
          {"product_sku_id":"vendor/disabled","available":false,"modality":"video","available_modes":["t2v"],"interaction_contract_version":"v1"},
          {"product_sku_id":"vendor/unverified","available":true,"modality":"video","available_modes":["i2v"],"interaction_contract_version":"v1"}]}
        """;

    [Fact]
    public async Task Inferway_discovers_by_capability_without_extending_model_contract_or_conflating_rates()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/models", request.Path);
            Assert.Equal("Bearer " + InferwayKey.Item2, request.Headers["Authorization"]);
            return Json(Catalog);
        });
        using var response = await host.GetAsync("/v1/models", InferwayKey);
        var models = (await Body(response))["data"]!.AsArray();
        var inferway = models.OfType<JsonObject>().Where(item => ((string?)item["id"])?.StartsWith("inferway/") == true).ToArray();
        Assert.Equal(6, inferway.Length);
        var text = Assert.Single(inferway, item => (string?)item["id"] == "inferway/vendor/text");
        Assert.Equal("language", (string?)text["type"]);
        Assert.Equal(0.0000004m, (decimal?)text["pricing"]?["input"]);
        Assert.Null(text["pricing"]?["input_cache_write"]);
        Assert.Null(Assert.Single(inferway, row => (string?)row["id"] == "inferway/vendor/cny")["pricing"]);
        Assert.Null(Assert.Single(inferway, row => (string?)row["id"] == "inferway/vendor/tier")["pricing"]);
        Assert.Equal("image", (string?)Assert.Single(inferway, item => (string?)item["id"] == "inferway/inferway/image-fixture")["type"]);
        Assert.All(inferway, item => Assert.False(item.ContainsKey("providerMetadata")));
    }

    [Fact]
    public async Task Inferway_passes_native_text_and_translates_responses_without_an_upstream_responses_route()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => Json(Catalog),
            "/v1/chat/completions" when (string?)request.Body?["model"] == "vendor/text" => Json("""
                {"id":"chatcmpl-fixture","object":"chat.completion","model":"vendor/text","created":1700000000,"choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11}}
                """),
            "/v1/messages" when request.Headers.GetValueOrDefault("anthropic-version") == "2023-06-01" => Sse(
                """{"type":"message_start","message":{"id":"msg_1","type":"message","model":"vendor/text","role":"assistant","content":[],"usage":{"input_tokens":8,"output_tokens":0}}}""",
                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}""",
                """{"type":"message_stop"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var translated = await host.PostAsync("/v1/responses", """{"model":"inferway/vendor/text","input":"Hi"}""", InferwayKey);
        var response = await Body(translated);
        Assert.Equal(8, (int?)response["usage"]?["input_tokens"]);
        Assert.Null(response["providerMetadata"]?["gateway"]?["cost"]);
        using var native = await host.PostAsync("/v1/messages", """{"model":"inferway/vendor/text","max_tokens":32,"stream":true,"messages":[{"role":"user","content":"Hi"}]}""",
            InferwayKey, ("anthropic-version", "2023-06-01"));
        native.EnsureSuccessStatusCode();
        Assert.Contains("message_stop", await native.Content.ReadAsStringAsync());
        Assert.DoesNotContain(host.Requests, request => request.Path == "/v1/responses");
    }

    [Fact]
    public async Task Inferway_images_preserve_partial_delivery_and_currency_and_video_refreshes_only_by_status()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "media.example.com")
            {
                Assert.DoesNotContain("Authorization", request.Headers.Keys);
                Assert.DoesNotContain("Idempotency-Key", request.Headers.Keys);
                if (request.Path == "/expired.mp4") return Json("{}", HttpStatusCode.Forbidden);
                Assert.Equal("/current.mp4", request.Path);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("video/mp4") } } };
            }
            if (request.Path == "/v1/models") return Json(Catalog);
            if (request.Path == "/v1/images/generations")
            {
                Assert.Equal("image-idempotency", request.Headers["Idempotency-Key"]);
                Assert.Equal("inferway/image-fixture", (string?)request.Body?["model"]);
                Assert.Equal("b64_json", (string?)request.Body?["response_format"]);
                var response = Json("""{"created":1,"data":[{"b64_json":"AQID","expires_at":"2026-12-26T14:00:00Z"}]}""");
                response.Headers.Add("X-Inferway-Images-Missing", "1");
                return response;
            }
            Assert.Equal("/v1/interactions", request.Path);
            if ((string?)request.Body?["op"] == "create")
            {
                Assert.Equal("video-idempotency", request.Headers["Idempotency-Key"]);
                Assert.Equal("background", (string?)request.Body?["mode"]);
                Assert.Equal(5, (int?)request.Body?["duration_seconds"]);
                return Json("""{"id":"video-fixture","status":"queued"}""", HttpStatusCode.Accepted);
            }
            Assert.Equal("get", (string?)request.Body?["op"]);
            Assert.Equal("video-fixture", (string?)request.Body?["interaction_id"]);
            Assert.DoesNotContain("Idempotency-Key", request.Headers.Keys);
            if (++polls == 1)
            {
                var limited = Json("{}", HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(7));
                return limited;
            }
            return Json($$$"""{"id":"video-fixture","status":"succeeded","result":{"download_url":"https://media.example.com/{{{(polls == 2 ? "expired" : "current")}}}.mp4"}}""");
        });
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"inferway/inferway/image-fixture","prompt":"draw a square","size":"1024x768","n":2}""",
            InferwayKey, ("Idempotency-Key", "image-idempotency"));
        var result = await Body(image);
        var metadata = result["providerMetadata"]?["inferway"];
        Assert.Single(result["data"]!.AsArray());
        Assert.Equal(1, (int?)metadata?["delivered_images"]);
        Assert.Equal(1, (int?)metadata?["images_missing"]);
        Assert.Equal("CNY", (string?)metadata?["catalog_pricing"]?["currency"]);
        Assert.Contains("expires_at", result.ToJsonString());
        Assert.Null(result["usage"]);
        using var video = await host.PostAsync("/api/videos", """{"model":"inferway/inferway/video-fixture","prompt":"sunlight","duration":5}""",
            InferwayKey, ("Idempotency-Key", "video-idempotency"));
        var op = (string?)(await Body(video))["operation"];
        Assert.StartsWith("inferway/", op);
        using var pending = await host.GetAsync($"/api/videos/{op}", InferwayKey);
        Assert.Equal("pending", (string?)(await Body(pending))["status"]);
        using var done = await host.GetAsync($"/api/videos/{op}", InferwayKey);
        var completed = await Body(done);
        Assert.Equal("AQID", (string?)completed["videos"]?[0]?["data"]);
        Assert.DoesNotContain("download_url", completed.ToJsonString());
        Assert.DoesNotContain("video_seconds", completed.ToJsonString());
        Assert.Single(host.Requests, request => (string?)request.Body?["op"] == "create");
    }

    [Fact]
    public async Task Inferway_decisions_use_the_unwrapped_system_one_reply_and_return_both_token_meters()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/models") return Json(Catalog);
            Assert.Equal("/v1/systemone", request.Path);
            Assert.Equal("noul", (string?)request.Body?["questions"]?["check"]?["type"]);
            var response = Json("""{"id":"inference-1","model":"typesafe/jev-1.14","answers":{"check":{"type":"noul","noul":0.9}},"usage":{"input_tokens":9,"output_tokens":2}}""");
            response.Headers.Add("Inference-Id", "inference-1");
            return response;
        });
        using var decision = await host.PostAsync("/v1/decisions", """{"model":"inferway/typesafe/jev-1.14","input":"The report is signed.","questions":[{"name":"check","type":"predicate","instructions":"Is the report signed?"}]}""", InferwayKey);
        var body = await Body(decision);
        Assert.Equal(0.9, (double?)body["answers"]?[0]?["probability"]);
        Assert.Equal(9, (int?)body["usage"]?["input_tokens"]);
        Assert.Equal(2, (int?)body["usage"]?["output_tokens"]);
        Assert.Null(body["usage"]?["input_tokens_details"]);
        Assert.Equal("inference-1", (string?)body["providerMetadata"]?["inferway"]?["id"]);
    }

    [Fact]
    public async Task Xpander_recovery_uses_a_caller_bound_receipt_and_never_resubmits_or_reconnects()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(XpanderKey.Item2, request.Headers["x-api-key"]);
            Assert.DoesNotContain("Last-Event-ID", request.Headers.Keys);
            return request.Path switch
            {
                Conversation + "/invoke/stream" => Sse(Created, Started, """{"type":"chunk","task_id":"conversation-1","data":"Hello"}""",
                    """{"type":"tool_call_result","task_id":"conversation-1","data":{"name":"lookup","result":"xpander-fixture-key"}}"""),
                Session when request.Method == "GET" => Json("""{"conversation_id":"conversation-1","execution":{"id":"conversation-1","agent_id":"agent-1","status":"completed","result":"Hello world"},"activity":[],"usage":{"input_tokens":900,"output_tokens":81,"cost":0.20}}"""),
                Session + "/run-state" => Json("""{"conversation_id":"conversation-1","is_running":true} """),
                Session + "/stop" when (bool?)request.Body?["clear_queue"] == false => Json("""{"stopped":true,"queue_cleared":false}"""),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"xpander/agent-1","input":"Hello"}""", XpanderKey);
        var incomplete = await Body(first);
        Assert.Equal("incomplete", (string?)incomplete["status"]);
        Assert.Contains(incomplete["output"]!.AsArray(), item => (string?)item?["name"] == "tool_call_result" && (string?)item?["type"] == "mcp_call");
        Assert.DoesNotContain(XpanderKey.Item2, incomplete.ToJsonString());
        var receipt = Receipt(incomplete);
        var replay = new JsonObject { ["model"] = "xpander/agent-1", ["input"] = new JsonArray(receipt.DeepClone()) };
        using var recovered = await host.PostAsync("/v1/responses", replay.ToJsonString(), XpanderKey);
        var final = await Body(recovered);
        Assert.Equal("completed", (string?)final["status"]);
        Assert.Contains("Hello world", final["output"]!.ToJsonString());
        Assert.Null(final["usage"]);
        var upstreamCount = host.Requests.Count;
        using var otherCaller = await host.PostAsync("/v1/responses", replay.ToJsonString(), (XpanderKey.Item1, "another-fixture-key"));
        Assert.Equal(HttpStatusCode.Forbidden, otherCaller.StatusCode);
        Assert.Equal(upstreamCount, host.Requests.Count);
        var token = receipt["output"]!["receipt"]!.GetValue<string>();
        var control = new JsonObject { ["session_reference"] = token,
            ["session_input"] = new JsonObject { ["submission_id"] = Guid.NewGuid().ToString(), ["text"] = "steer" } };
        var submit = new JsonObject { ["model"] = "xpander/agent-1", ["xpander"] = control };
        using var rejected = await host.PostAsync("/v1/responses", submit.ToJsonString(), XpanderKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        control["session_input"]!.AsObject().Remove("text");
        control["session_input"]!["cancel"] = true;
        using var stopped = await host.PostAsync("/v1/responses", submit.ToJsonString(), XpanderKey);
        Assert.True((bool?)(await Body(stopped))["accepted"]);
        Assert.Single(host.Requests, request => request.Path == Conversation + "/invoke/stream");
    }

    [Fact]
    public async Task Xpander_discovers_only_active_agent_ids_and_continues_a_deliberate_follow_up()
    {
        var invokes = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/agents?page=1&per_page=50" => Json("""{"items":[{"id":"agent-1","name":"Research","status":"ACTIVE","model_name":"ignored"},{"id":"draft","status":"DRAFT"}],"page":1,"total_pages":2}"""),
            "/v1/agents?page=2&per_page=50" => Json("""{"items":[{"id":"agent-2","name":"Writer","status":"ACTIVE"}],"page":2,"total_pages":2}"""),
            Session + "/run-state" => Json("""{"conversation_id":"conversation-1","is_running":false,"execution_status":"completed"}"""),
            Conversation + "/invoke/stream" when ++invokes == 1 && request.Body?["id"] is null => Sse(Created, Started, Finished),
            Conversation + "/invoke/stream" when (string?)request.Body?["id"] == "conversation-1" && (string?)request.Body?["input"]?["text"] == "Next" => Sse(Created, Started, Finished),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var discovery = await host.GetAsync("/v1/models", XpanderKey);
        var agents = (await Body(discovery))["data"]!.AsArray().Where(item => ((string?)item?["id"])?.StartsWith("xpander/") == true).ToArray();
        Assert.Equal(new[] { "xpander/agent-1", "xpander/agent-2" }, agents.Select(item => (string)item!["id"]!).Order());
        Assert.All(agents, item => Assert.Equal("agent", (string?)item!["tags"]?[0]));
        using var first = await host.PostAsync("/v1/responses", """{"model":"xpander/agent-1","input":"Hello"}""", XpanderKey);
        var replay = new JsonObject { ["model"] = "xpander/agent-1", ["input"] = new JsonArray(Receipt(await Body(first)).DeepClone(),
            new JsonObject { ["role"] = "user", ["content"] = "Next" }) };
        using var followup = await host.PostAsync("/v1/responses", replay.ToJsonString(), XpanderKey);
        Assert.Equal("completed", (string?)(await Body(followup))["status"]);
        Assert.Equal(2, invokes);
    }

    [Fact]
    public async Task Xpander_resolves_only_the_documented_persisted_question_and_rejects_stale_answers()
    {
        const string pause = """{"type":"turn_finished","task_id":"conversation-1","data":{"conversation_id":"conversation-1","turn":1,"status":"paused","awaiting_input":true,"ended":true}}""";
        const string card = """
            {"conversation_id":"conversation-1","execution":{"id":"conversation-1","agent_id":"agent-1","status":"paused"},
             "activity":{"messages":[{"id":"message-1","role":"user","content":{"text":"Schedule it"}},
              {"id":"decision-1","agent_id":"agent-1","action":"ask_user_questions","description":"How often?","questions":[
                {"id":"q1","text":"Select frequency","options":[{"id":"weekly","label":"Weekly"}],"allow_free_text":false,"multi_select":false},
                {"id":"q2","text":"What time?","allow_free_text":true,"multi_select":false}]}]}}
            """;
        var answered = false;
        await using var host = await Start(request =>
        {
            if (request.Path == Conversation + "/invoke/stream") return Sse(Created, Started, pause);
            if (request.Path == Session) return answered
                ? Json("""{"conversation_id":"conversation-1","execution":{"id":"conversation-1","agent_id":"agent-1","status":"completed","result":"Scheduled"},"activity":[]}""") : Json(card);
            Assert.Equal(Session + "/answers", request.Path);
            Assert.Equal("decision-1", (string?)request.Body?["decision_id"]);
            Assert.Equal("weekly", (string?)request.Body?["answers"]?[0]?["selected_option_ids"]?[0]);
            Assert.Equal("Mondays at 9", (string?)request.Body?["answers"]?[1]?["free_text"]);
            answered = true;
            return Json("""{"id":"conversation-1","agent_id":"agent-1","status":"completed","result":"Scheduled"}""");
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"xpander/agent-1","input":"Schedule it"}""", XpanderKey);
        var paused = await Body(first);
        var form = paused["output"]!.AsArray().Single(item => (string?)item?["name"] == "ai_input_required")!;
        Assert.Contains("Weekly", (string?)form["arguments"]);
        var input = new JsonObject { ["type"] = "function_call_output", ["call_id"] = form["call_id"]!.DeepClone(),
            ["output"] = """{"action":"accept","content":{"q1":"bogus","q2":"Mondays at 9"}}""" };
        var next = new JsonObject { ["model"] = "xpander/agent-1", ["input"] = new JsonArray(Receipt(paused).DeepClone(), input) };
        using var invalid = await host.PostAsync("/v1/responses", next.ToJsonString(), XpanderKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.DoesNotContain(host.Requests, request => request.Path.EndsWith("/answers", StringComparison.Ordinal));
        input["output"] = """{"action":"accept","content":{"q1":"weekly","q2":"Mondays at 9"}}""";
        using var completion = await host.PostAsync("/v1/responses", next.ToJsonString(), XpanderKey);
        Assert.Contains("Scheduled", (await Body(completion))["output"]!.ToJsonString());
        using var stale = await host.PostAsync("/v1/responses", next.ToJsonString(), XpanderKey);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Single(host.Requests, request => request.Path == Session + "/answers");
    }

    [Fact]
    public async Task Xpander_ambiguous_continuation_can_only_be_recovered_by_reading_the_conversation()
    {
        var invokes = 0;
        await using var host = await Start(request => request.Path switch
        {
            Conversation + "/invoke/stream" when ++invokes == 1 => Sse(Created, Started, Finished),
            Conversation + "/invoke/stream" => throw new HttpRequestException("Connection closed before the first event."),
            Session + "/run-state" => Json("""{"conversation_id":"conversation-1","is_running":false,"execution_status":"completed"}"""),
            Session when request.Method == "GET" => Json("""{"conversation_id":"conversation-1","execution":{"id":"conversation-1","agent_id":"agent-1","status":"completed","result":"Recovered second turn"},"activity":[]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"xpander/agent-1","input":"Hello"}""", XpanderKey);
        var next = new JsonObject { ["model"] = "xpander/agent-1", ["input"] = new JsonArray(Receipt(await Body(first)).DeepClone(),
            new JsonObject { ["role"] = "user", ["content"] = "Next" }) };
        using var lost = await host.PostAsync("/v1/responses", next.ToJsonString(), XpanderKey);
        var checkpoint = await Body(lost);
        Assert.Equal("incomplete", (string?)checkpoint["status"]);
        next["input"] = new JsonArray(Receipt(checkpoint).DeepClone());
        using var recovered = await host.PostAsync("/v1/responses", next.ToJsonString(), XpanderKey);
        Assert.Contains("Recovered second turn", (await Body(recovered))["output"]!.ToJsonString());
        Assert.Equal(2, invokes);
        Assert.Single(host.Requests, request => request.Path == Session && request.Method == "GET");
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> upstream)
        => StartAsync(upstream, configure: services => services.AddInferway().AddXpander().AddStreaikReferences(),
            additionalHttpClients: ["inferway", "inferway-assets", "xpander"], fixtureProviderSettings: false);

    private static JsonNode Receipt(JsonNode result) => result["output"]!.AsArray().Last(item => (string?)item?["name"] == "xpander_session")!;

    private static async Task<JsonNode> Body(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }
}
