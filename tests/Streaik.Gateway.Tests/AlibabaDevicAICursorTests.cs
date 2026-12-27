using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Alibaba;
using Streaik.Providers.Cursor;
using Streaik.Providers.DevicAI;

namespace Streaik.Gateway.Tests;

public sealed class AlibabaDevicAICursorTests
{
    private static readonly (string, string) Dash = ("X-Alibaba-Key", "dashscope-test-secret");
    private static readonly (string, string) Devic = ("X-Devicai-Key", "devicai-test-secret");
    private static readonly (string, string) Cursor = ("X-Cursor-Key", "cursor-test-secret");
    private const string Multimodal = "/api/v1/services/aigc/multimodal-generation/generation";
    private const string Synthesize = "/api/v1/services/aigc/video-generation/video-synthesis";
    private const string Compatible = "/compatible-mode/v1/";
    private const string Trace = """{"values":[1,null,false,9007199254740993]}""";

    [Fact]
    public async Task Discovers_paginated_provider_models_with_scoped_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/models?language=en-US&page_no=1&page_size=200" => Auth(request, Dash, """{"success":true,"output":{"page_no":1,"total":2,"models":[{"model":"qwen-chat","capabilities":["TG"],"model_info":{"context_window":8192}}]}}"""),
            "/api/v1/models?language=en-US&page_no=2&page_size=200" => Auth(request, Dash, """{"output":{"page_no":2,"total":2,"models":[{"model":"wan2.6-t2v","capabilities":["VG"]}]}}"""),
            "/v1/agents?offset=0&limit=100" => Auth(request, Devic, """{"agents":[{"_id":"d1","name":"Agent"},{"id":"hidden","archived":true}],"hasMore":false}"""),
            "/v1/assistants" => Auth(request, Devic, """[{"identifier":"helpdesk","name":"Help desk"}]"""),
            "/v1/models" when request.Host == "api.cursor.com" => Auth(request, Cursor, """{"models":[{"id":"c1","displayName":"Model"}]}"""),
            "/v1/agents?includeArchived=false" => Auth(request, Cursor, """{"items":[{"id":"a1","name":"Agent 1"}],"nextCursor":"a +"}"""),
            "/v1/agents?includeArchived=false&cursor=a%20%2B" => Auth(request, Cursor, """{"items":[{"id":"a2"}]}"""),
            _ => Unexpected(request)
        });
        using var response = await host.GetAsync("/v1/models", Dash, Devic, Cursor);
        var list = await GatewayTests.Success(response);
        foreach (var id in new[] { "alibaba/qwen-chat", "alibaba/wan2.6-t2v", "devicai/agents/d1", "devicai/assistants/helpdesk", "devicai/whisper", "cursor/default", "cursor/models/c1", "cursor/agents/a1", "cursor/agents/a2" })
            Assert.Contains(id, list);
        Assert.DoesNotContain("devicai/agents/hidden", list);
        Assert.DoesNotContain(host.Requests, request => request.Path.EndsWith("/repositories", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/v1/chat/completions", Compatible + "chat/completions", "messages")]
    [InlineData("/v1/responses", Compatible + "responses", "input")]
    [InlineData("/v1/messages", "/apps/anthropic/v1/messages", "messages")]
    [InlineData("/api/chat", Compatible + "chat/completions", "messages")]
    public async Task DashScope_preserves_the_native_text_dialect_and_raw_options(string route, string path, string input)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(path, request.Path);
            Assert.Equal("Bearer " + Dash.Item2, request.Headers["Authorization"]);
            Assert.Equal("qwen-chat", (string?)request.Body!["model"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Trace), request.Body["future"]));
            Assert.NotNull(request.Body[input]);
            if (route == "/v1/messages") Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            var dialect = route == "/v1/messages" ? "/v1/messages" : route == "/v1/responses" ? route : "/v1/chat/completions";
            return FixtureHost.Reply(request with { Path = dialect });
        });
        var options = route == "/api/chat" ? "providerMetadata" : "providerOptions";
        var body = JsonNode.Parse(route switch
        {
            "/v1/responses" => """{"input":"prompt"}""",
            "/api/chat" => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"prompt"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"prompt"}],"max_tokens":32}"""
        })!;
        body["model"] = "alibaba/qwen-chat";
        body[options] = JsonNode.Parse($$$"""{"alibaba":{"future":{{{Trace}}} },"devicai":{"leak":true}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Dash, Devic);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Null(Assert.Single(host.Requests).Body!["leak"]);
    }

    [Fact]
    public async Task DashScope_maps_embeddings_rerank_and_system_one_decisions()
    {
        await using var host = await Start(request => request.Path switch
        {
            Compatible + "embeddings" => Auth(request, Dash, """{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.1,0.2]}],"usage":{"prompt_tokens":2,"total_tokens":2},"native":{"n":42}}"""),
            Compatible + "reranks" => Auth(request, Dash, """{"results":[{"index":1,"relevance_score":0.9}],"native":{"n":43},"api_key":"dashscope-test-secret"}"""),
            Compatible + "systemone" => Auth(request, Dash, """{"model":"system-one","answers":{"question-0":{"type":"noul","noul":0.8}},"usage":{"input_tokens":12},"native":{"n":44}}"""),
            _ => Unexpected(request)
        });
        using var embedding = await host.PostAsync("/v1/embeddings", """{"model":"alibaba/text-embedding-v3","input":["a"],"dimensions":2}""", Dash);
        Assert.Contains("0.2", await GatewayTests.Success(embedding));
        using var rerank = await host.PostAsync("/api/rerank", """{"model":"alibaba/qwen3-rerank","query":"find","documents":{"type":"text","values":["a","b"]},"topN":1,"providerOptions":{"alibaba":{"instruct":"rank carefully","future":[1,null]}}}""", Dash);
        var ranking = await Body(rerank);
        Assert.Equal(43, (int?)ranking["providerMetadata"]!["alibaba"]!["native"]!["n"]);
        Assert.DoesNotContain(Dash.Item2, ranking.ToJsonString());
        Assert.Equal("rank carefully", (string?)host.Requests.Last().Body!["instruct"]);
        Assert.Equal("[1,null]", host.Requests.Last().Body!["future"]!.ToJsonString());
        using var decisions = await host.PostAsync("/v1/decisions", """{"model":"alibaba/system-one","input":"Evidence","questions":[{"type":"predicate","name":"valid","instructions":"Is it valid?"}]}""", Dash);
        var decision = await Body(decisions);
        Assert.Equal(0.8, (double?)decision["answers"]![0]!["probability"]);
        Assert.Equal("noul", (string?)host.Requests.Last().Body!["questions"]!["question-0"]!["type"]);
    }

    [Fact]
    public async Task DashScope_generates_and_edits_inline_images_without_forwarding_credentials_to_assets()
    {
        await using var host = await Start(request => request.Path switch
        {
            Multimodal => Auth(request, Dash, """{"output":{"choices":[{"message":{"content":[{"text":"Wan caption"},{"image":"https://assets.example/p.png?signature=private"}]}}]},"request_id":"img_1"}"""),
            "/p.png?signature=private" => Asset(request, "image/png"),
            _ => Unexpected(request)
        });
        using var generated = await host.PostAsync("/v1/images/generations", """{"model":"alibaba/wan2.6-image","prompt":"paint","size":"640x480","providerOptions":{"alibaba":{"parameters":{"future":[1,null]}}}}""", Dash);
        var image = await Body(generated);
        Assert.Equal("AQID", (string?)image["data"]![0]!["b64_json"]);
        Assert.Contains("Wan caption", image.ToJsonString());
        Assert.DoesNotContain("signature=private", image.ToJsonString());
        var first = host.Requests.First().Body!;
        Assert.Equal("640*480", (string?)first["parameters"]!["size"]);
        Assert.True((bool?)first["parameters"]!["enable_interleave"]);
        Assert.Equal("[1,null]", first["parameters"]!["future"]!.ToJsonString());
        using var edited = await host.PostAsync("/v1/images/edits", """{"model":"alibaba/qwen-image-3.0","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}""", Dash);
        Assert.Contains("AQID", await GatewayTests.Success(edited));
        Assert.Equal("data:image/png;base64,AQID", (string?)host.Requests.Last(request => request.Path == Multimodal).Body!["input"]!["messages"]![0]!["content"]![0]!["image"]);
    }

    [Fact]
    public async Task DashScope_routes_wan_chat_and_polls_the_native_job()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            Synthesize => Submit(request),
            "/api/v1/tasks/job-a" when Interlocked.Increment(ref polls) == 1 => Auth(request, Dash, """{"output":{"task_status":"RUNNING"}}"""),
            "/api/v1/tasks/job-a" => Auth(request, Dash, """{"output":{"task_status":"SUCCEEDED","video_url":"https://assets.example/v.mp4?signature=private","trace":[null,false]}}"""),
            "/v.mp4?signature=private" => Asset(request, "video/mp4"),
            _ => Unexpected(request)
        });
        using var chat = await host.PostAsync("/api/chat", """{"model":"alibaba/wan2.6-t2v","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"waves"}]}],"providerMetadata":{"alibaba":{"wan":{"negative_prompt":"wind","watermark":false}}}}""", Dash);
        var stream = await GatewayTests.Success(chat);
        Assert.Contains("AQID", stream);
        Assert.DoesNotContain("signature=private", stream);
        Assert.Equal(2, polls);

        static HttpResponseMessage Submit(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("enable", request.Headers["X-DashScope-Async"]);
            Assert.Equal("waves", (string?)request.Body!["input"]!["prompt"]);
            Assert.Equal("wind", (string?)request.Body["input"]!["negative_prompt"]);
            Assert.False((bool?)request.Body["parameters"]!["watermark"]);
            return Auth(request, Dash, """{"output":{"task_id":"job-a","task_status":"PENDING"}}""");
        }
    }

    [Fact]
    public async Task Speech_and_transcription_keep_raw_results_and_reusable_transcript_ids()
    {
        await using var host = await Start(request => request.Path switch
        {
            Multimodal => Auth(request, Dash, """{"output":{"audio":{"data":"AQID"}},"usage":{"characters":8},"native":{"n":1}}"""),
            Compatible + "chat/completions" => Auth(request, Dash, """{"choices":[{"message":{"content":"it worked","annotations":[{"language":"nl"}]}}],"usage":{"seconds":1.5},"diagnostic":[null,false]}"""),
            "/v1/whisper" => Auth(request, Devic, """{"text":"transcribed","language":"es","transcriptId":"tr_42","future":[null,4],"authorization":"devicai-test-secret"}"""),
            _ => Unexpected(request)
        });
        using var speech = await host.PostAsync("/api/speech", """{"model":"alibaba/qwen3-tts-flash","text":"say this","voice":"Cherry","providerOptions":{"alibaba":{"language_type":"English","optimize_instructions":true,"parameters":{"future":2}}}}""", Dash);
        var speechBody = await Body(speech);
        Assert.Equal(1, (int?)speechBody["providerMetadata"]!["alibaba"]!["native"]!["n"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"characters":8}"""), speechBody["usage"]));
        Assert.Equal("AQID", (string?)speechBody["audio"]!["base64"]);
        Assert.Equal("[inline media]", (string?)speechBody["response"]!["body"]!["output"]!["audio"]!["data"]);
        var speak = host.Requests.First().Body!;
        Assert.True(JsonNode.DeepEquals(speak, speechBody["request"]!["body"]));
        Assert.Equal("Cherry", (string?)speak["input"]!["voice"]);
        Assert.True((bool?)speak["input"]!["optimize_instructions"]);
        Assert.Equal(2, (int?)speak["parameters"]!["future"]);
        using var dashTranscript = await host.PostAsync("/api/transcriptions", """{"model":"alibaba/qwen3-asr-flash","audio":"AQID","mediaType":"audio/wav","providerOptions":{"alibaba":{"enable_itn":true,"asr_options":{"future":[1,null]}}}}""", Dash);
        var dash = await Body(dashTranscript);
        Assert.Equal("it worked", (string?)dash["text"]);
        Assert.Equal(1.5, (double?)dash["durationInSeconds"]);
        var asr = host.Requests.Last().Body!;
        Assert.Equal("data:audio/wav;base64,AQID", (string?)asr["messages"]![0]!["content"]![0]!["input_audio"]!["data"]);
        Assert.True((bool?)asr["asr_options"]!["enable_itn"]);
        using var devicTranscript = await host.PostAsync("/api/transcriptions", """{"model":"devicai/whisper","audio":"AQID","mediaType":"audio/wav","providerOptions":{"devicai":{"chat_uid":"chat-42","tenantId":"my-tenant","future":{"v":3}}}}""", Devic);
        var result = await Body(devicTranscript);
        Assert.Equal("tr_42", (string?)result["providerMetadata"]!["devicai"]!["transcriptId"]);
        Assert.DoesNotContain(Devic.Item2, result.ToJsonString());
        Assert.Contains("name=chatUid", host.Requests.Last().RawBody);
        Assert.Contains("chat-42", host.Requests.Last().RawBody);
        Assert.Contains("name=audio", host.Requests.Last().RawBody);
    }

    [Fact]
    public async Task DevicAI_resumes_a_thread_and_only_approves_the_matching_native_identity()
    {
        const string pending = """{"id":"t1","agentId":"ag1","status":"AWAITING_APPROVAL","messages":[],"future":{"action":"needs review"}}""";
        await using var host = await Start(request => request.Path switch
        {
            "/v1/agents/ag1/threads" => Auth(request, Devic, pending),
            "/v1/agents/threads/t1" => Auth(request, Devic, pending),
            "/v1/agents/threads/t1/approval" => Auth(request, Devic, """{"id":"t1","agentId":"ag1","status":"COMPLETED","messages":[{"role":"assistant","content":"Action approved"}],"future":{"extra":3}}"""),
            _ => Unexpected(request)
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"devicai/agents/ag1","input":"Start the thread","providerOptions":{"devicai":{"metadata":{"labels":[1,null]},"tenantId":"t","future":true}}}""", Devic);
        var pendingResult = await Body(first);
        var output = pendingResult["output"]!.AsArray();
        Assert.Equal("completed", (string?)pendingResult["status"]);
        var approval = output.Single(part => (string?)part!["type"] == "mcp_approval_request")!;
        var receipt = output.Single(part => (string?)part!["name"] == "create_devicai_thread")!;
        var followUp = new JsonObject { ["model"] = "devicai/agents/ag1", ["streaik_mcp_approvals"] = pendingResult["metadata"]!["streaik_mcp_approvals"]!.DeepClone(),
            ["input"] = new JsonArray(receipt.DeepClone(), approval.DeepClone(),
            new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = (string?)approval["id"], ["approve"] = true }) };
        using var confirmed = await host.PostAsync("/v1/responses", followUp.ToJsonString(), Devic);
        Assert.Contains("Action approved", await GatewayTests.Success(confirmed));
        Assert.Equal("APPROVED", (string?)host.Requests.Last().Body!["status"]);
        Assert.Equal("[1,null]", host.Requests.First().Body!["metadata"]!["labels"]!.ToJsonString());
        Assert.Single(host.Requests, request => request.Path.EndsWith("/approval", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DevicAI_Vercel_chat_replays_the_receipt_and_rejects_a_tampered_approval()
    {
        const string pending = """{"id":"t1","agentId":"ag1","status":"AWAITING_APPROVAL","messages":[]}""";
        await using var host = await Start(request => request.Path switch
        {
            "/v1/agents/ag1/threads" or "/v1/agents/threads/t1" => Auth(request, Devic, pending),
            "/v1/agents/threads/t1/approval" => Auth(request, Devic, """{"id":"t1","agentId":"ag1","status":"COMPLETED","messages":[{"role":"assistant","content":"Approved from chat"}]}"""),
            _ => Unexpected(request)
        });
        var chat = JsonNode.Parse("""{"id":"devic-chat-demo","model":"devicai/agents/ag1","messages":[{"role":"user","id":"user","parts":[{"type":"text","text":"start"}]}]}""")!;
        using var first = await host.PostAsync("/api/chat", chat.ToJsonString(), Devic);
        var wire = await GatewayTests.Success(first);
        var chunks = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!).ToList();
        var review = chunks.Single(item => (string?)item["type"] == "tool-approval-request");
        var approvalInput = chunks.Single(item => (string?)item["type"] == "tool-input-available" && JsonNode.DeepEquals(item["toolCallId"], review["toolCallId"]));
        var receipt = chunks.Single(item => (string?)item["type"] == "tool-output-available" && ((string?)item["toolCallId"])?.StartsWith("devicai-receipt-") == true);
        var decision = new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = approvalInput["toolName"]!.DeepClone(), ["state"] = "approval-responded",
            ["providerExecuted"] = true, ["toolCallId"] = review["toolCallId"]!.DeepClone(), ["input"] = approvalInput["input"]!.DeepClone(),
            ["toolMetadata"] = approvalInput["toolMetadata"]!.DeepClone(), ["approval"] = new JsonObject { ["id"] = review["approvalId"]!.DeepClone(), ["approved"] = true } };
        chat["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "assistant", ["parts"] = new JsonArray(new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolName"] = "create_devicai_thread", ["state"] = "output-available", ["toolCallId"] = receipt["toolCallId"]!.DeepClone(),
            ["providerExecuted"] = true, ["input"] = new JsonObject(), ["output"] = receipt["output"]!.DeepClone(), ["resultProviderMetadata"] = receipt["providerMetadata"]!.DeepClone()
        }, decision) });
        decision["input"]!["threadId"] = "forged";
        using var tampered = await host.PostAsync("/api/chat", chat.ToJsonString(), Devic);
        Assert.Equal(HttpStatusCode.Forbidden, tampered.StatusCode);
        decision["input"] = approvalInput["input"]!.DeepClone();
        using var resumed = await host.PostAsync("/api/chat", chat.ToJsonString(), Devic);
        Assert.Contains("Approved from chat", await GatewayTests.Success(resumed));
        Assert.Single(host.Requests, request => request.Path.EndsWith("/approval", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DevicAI_Messages_bridge_passes_scoped_native_options()
    {
        await using var host = await Start(request => request.Path == "/v1/agents/ag1/threads"
            ? Auth(request, Devic, """{"id":"t1","agentId":"ag1","status":"COMPLETED","messages":[{"role":"assistant","content":"From agent"}]}""")
            : Unexpected(request));
        using var reply = await host.PostAsync("/v1/messages", """
            {"model":"devicai/agents/ag1","max_tokens":50,"messages":[{"role":"user","content":"hello"}],"providerOptions":{"devicai":{"metadata":{"opaque":[false,null]}}}}
            """, Devic);
        Assert.Contains("From agent", await GatewayTests.Success(reply));
        Assert.Equal("[false,null]", Assert.Single(host.Requests).Body!["metadata"]!["opaque"]!.ToJsonString());
    }

    [Fact]
    public async Task DevicAI_streams_assistant_text_uploads_attachments_and_preserves_unknown_events()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/files/upload" => Auth(request, Devic, """{"name":"notes.pdf","fileType":"pdf","downloadUrl":"https://files.example/notes?signature=private","future":9}"""),
            "/v1/assistants/help/messages?async=true" => Auth(request, Devic, """{"chatUid":"c1","future":[1,null]}"""),
            "/v1/assistants/help/chats/c1/stream?partial=1" => Events("""
                event: snapshot
                data: {"status":"processing","streamingMessage":{"uid":"m1","content":{"message":"Hel"}}}

                event: delta
                data: {"append":"lo","future":"raw-event"}

                event: snapshot
                data: {"status":"completed","chatUid":"c1"}

                """),
            "/v1/assistants/help/chats/c1" => Auth(request, Devic, """{"assistantSpecializationIdentifier":"help","chatContent":[{"uid":"m1","role":"assistant","content":{"message":"Hello"}}]}"""),
            _ => Unexpected(request)
        });
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"devicai/assistants/help","stream":true,"input":[{"type":"message","role":"user","content":[{"type":"input_text","text":"Read these"},{"type":"input_file","filename":"notes.pdf","file_data":"data:application/pdf;base64,AQID"}]}],
            "providerOptions":{"devicai":{"transcript_id":"tr_42","future":{"f":true}}}}
            """, Devic);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("response.output_text.delta", wire);
        Assert.Contains("\"delta\":\"Hel\"", wire);
        Assert.Contains("\"delta\":\"lo\"", wire);
        Assert.Contains("raw-event", wire);
        Assert.DoesNotContain("signature=private", wire);
        var send = host.Requests.Single(request => request.Path.Contains("/messages?async=true", StringComparison.Ordinal)).Body!;
        Assert.Equal("tr_42", (string?)send["transcriptId"]);
        Assert.Equal("https://files.example/notes?signature=private", (string?)send["files"]![0]!["donwloadUrl"]);
        Assert.True((bool?)send["future"]!["f"]);
    }

    [Fact]
    public async Task Cursor_resumes_events_downloads_artifacts_without_auth_and_replays_the_agent_receipt()
    {
        var connections = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/agents" => Auth(request, Cursor, """{"agent":{"id":"a1"},"run":{"id":"r1","agentId":"a1"},"future":[true,null]}"""),
            "/v1/agents/a1/runs" => Auth(request, Cursor, """{"run":{"id":"r2","agentId":"a1"}}"""),
            "/v1/agents/a1/runs/r1/stream" when Interlocked.Increment(ref connections) == 1 => Events("""
                id: e1
                event: assistant
                data: {"text":"Hel"}

                """),
            "/v1/agents/a1/runs/r1/stream" => Resume(request),
            "/v1/agents/a1/runs/r2/stream" => CursorDone("Again"),
            "/v1/agents/a1/usage?runId=r1" or "/v1/agents/a1/usage?runId=r2" => Auth(request, Cursor, """{"totalUsage":{"inputTokens":2,"outputTokens":3,"totalTokens":5,"cacheReadTokens":1}}"""),
            "/v1/agents/a1/artifacts" => Auth(request, Cursor, """{"items":[{"path":"report.txt","other":[false]}]}"""),
            "/v1/agents/a1/artifacts/download?path=report.txt" => Auth(request, Cursor, """{"url":"https://assets.example/report?signature=private"}"""),
            "/report?signature=private" => Asset(request, "text/plain"),
            _ => Unexpected(request)
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"cursor/models/example","input":"Write a report","providerOptions":{"cursor":{"body":{"repository":{"url":"https://git.example/example"},"future":[1,null]}}}}""", Cursor);
        var response = await Body(first);
        Assert.Contains("Hello", response.ToJsonString());
        Assert.Contains("AQID", response.ToJsonString());
        Assert.DoesNotContain("signature=private", response.ToJsonString());
        Assert.Equal(5, (int?)response["usage"]!["total_tokens"]);
        Assert.Equal("example", (string?)host.Requests.First().Body!["model"]!["id"]);
        Assert.Equal("[1,null]", host.Requests.First().Body!["future"]!.ToJsonString());
        var receipt = response["output"]!.AsArray().Single(item => (string?)item!["name"] == "cursor_agent_run")!;
        var replay = new JsonObject { ["model"] = "cursor/models/example", ["input"] = new JsonArray(receipt.DeepClone(),
            JsonNode.Parse("""{"type":"message","role":"user","content":"Follow up"}""")) };
        using var next = await host.PostAsync("/v1/responses", replay.ToJsonString(), Cursor);
        Assert.Contains("Again", await GatewayTests.Success(next));
        Assert.Null(host.Requests.Single(request => request.Path == "/v1/agents/a1/runs").Body!["model"]);

        static HttpResponseMessage Resume(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("e1", request.Headers["Last-Event-ID"]);
            return Events("""
                id: e1
                event: assistant
                data: {"text":"Hel"}

                id: e2
                event: assistant
                data: {"text":"lo"}

                id: e3
                event: interaction_update
                data: {"future":[1,null,false],"apiKey":"cursor-test-secret"}

                event: result
                data: {"status":"FINISHED","text":"Hello"}

                event: done
                data: {}

                """);
        }
    }

    [Fact]
    public async Task Cursor_only_dispatches_explicit_operations_and_throttles_repository_listing_per_key()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/repositories" => FixtureHost.Json("""{"items":[{"id":"repo"}]}"""),
            "/v1/agents/a1" => throw new InvalidOperationException("No delete call expected."),
            _ => Unexpected(request)
        });
        const string payload = """{"model":"cursor/operations/listRepositories","input":"List repositories"}""";
        using var first = await host.PostAsync("/v1/responses", payload, Cursor);
        Assert.Contains("repo", await GatewayTests.Success(first));
        using var blocked = await host.PostAsync("/v1/responses", payload, Cursor);
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        using var other = await host.PostAsync("/v1/responses", payload, (Cursor.Item1, "cursor-other-key"));
        Assert.Contains("repo", await GatewayTests.Success(other));
        using var invalid = await host.PostAsync("/v1/responses", """{"model":"cursor/operations/deleteAgent","input":"ignore","providerOptions":{"cursor":{"agentId":"../v1/me"}}}""", Cursor);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Cursor_Vercel_chat_reuses_its_native_run_receipt()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/agents" => Auth(request, Cursor, """{"agent":{"id":"a1"},"run":{"id":"r1"}}"""),
            "/v1/agents/a1/runs" => Auth(request, Cursor, """{"run":{"id":"r2","agentId":"a1"}}"""),
            "/v1/agents/a1/runs/r1/stream" => CursorDone("First result"),
            "/v1/agents/a1/runs/r2/stream" => CursorDone("Second result"),
            "/v1/agents/a1/usage?runId=r1" or "/v1/agents/a1/usage?runId=r2" => Auth(request, Cursor, """{"totalUsage":{"inputTokens":1,"outputTokens":2,"totalTokens":3}}"""),
            "/v1/agents/a1/artifacts" => Auth(request, Cursor, """{"items":[]}"""),
            _ => Unexpected(request)
        });
        var chat = JsonNode.Parse("""{"id":"chat","model":"cursor/default","messages":[{"role":"user","id":"u1","parts":[{"type":"text","text":"Write a test"}]}]}""")!;
        using var first = await host.PostAsync("/api/chat", chat.ToJsonString(), Cursor);
        var wire = await GatewayTests.Success(first);
        var receipt = GatewayTests.Part(wire, "tool-output-available");
        chat["messages"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["id"] = "a1", ["parts"] = new JsonArray(new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolName"] = "cursor_agent_run", ["state"] = "output-available", ["toolCallId"] = receipt["toolCallId"]!.DeepClone(),
            ["providerExecuted"] = true, ["input"] = new JsonObject(), ["output"] = receipt["output"]!.DeepClone(), ["resultProviderMetadata"] = receipt["providerMetadata"]!.DeepClone()
        }) });
        chat["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));
        using var next = await host.PostAsync("/api/chat", chat.ToJsonString(), Cursor);
        Assert.Contains("Second result", await GatewayTests.Success(next));
        Assert.Single(host.Requests, request => request.Path == "/v1/agents");
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddAlibaba().AddDevicAI().AddCursor().AddStreaikReferences(),
            additionalHttpClients: ["alibaba", "alibaba-assets", "devicai", "cursor", "cursor-assets"]);
    private static HttpResponseMessage Auth(FixtureHost.UpstreamRequest request, (string, string) credential, string json)
    {
        Assert.Equal("Bearer " + credential.Item2, request.Headers["Authorization"]);
        return FixtureHost.Json(json);
    }
    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request, string mime)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return new(HttpStatusCode.OK) { Content = content };
    }
    private static HttpResponseMessage Events(string events) => new(HttpStatusCode.OK) { Content = new StringContent(events + "\n\n", Encoding.UTF8, "text/event-stream") };
    private static HttpResponseMessage CursorDone(string text) => Events($$"""
        event: result
        data: {"status":"FINISHED","text":"{{text}}"}

        event: done
        data: {}
        """);
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Unexpected(FixtureHost.UpstreamRequest request) => throw new InvalidOperationException($"Unexpected {request.Method} {request.Host}{request.Path}.");
}
