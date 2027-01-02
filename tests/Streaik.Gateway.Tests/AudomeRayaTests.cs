using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class AudomeRayaTests
{
    private static readonly (string, string) Audome = ("X-Audome-Key", "audome-fixture");
    private static readonly (string, string) Raya = ("X-Raya-Key", "raya-fixture");
    // Representative rows from the public Audome discovery contract, not a static model list.
    private const string Models = """
        {"object":"list","data":[
          {"id":"tencent/hy4.1-flash","name":"Tencent: Hy4.1 flash","context_length":1048576,"pricing":{"prompt":"0.00000004025"},
           "audome":{"kind":"chat","endpoint":"/api/v1/chat/completions","available":true,"prices":[{"label":"Input","unit":"1M tokens","usd":0.04025,"credits":4.025}]}},
          {"id":"cohere/embed-multilingual-v3.0","audome":{"kind":"embedding","endpoint":"/api/v1/embeddings","available":true}},
          {"id":"audome/tilawa","audome":{"kind":"stt","endpoint":"/api/v1/quran/recognize","available":true}},
          {"id":"black-forest-labs/flux-video-upscale","audome":{"kind":"video","endpoint":"/api/v1/videos","available":true}},
          {"id":"google/lyria-3-pro-preview","audome":{"kind":"music","endpoint":"/api/v1/audio/music","available":true}},
          {"id":"bytedance-seed/seed-audio-1-0","audome":{"kind":"sfx","endpoint":"/api/v1/audio/sfx","available":true}},
          {"id":"fixture/hidden","audome":{"kind":"chat","endpoint":"/api/v1/chat/completions","available":false}}
        ]}
        """;

    [Fact]
    public async Task Discovery_keeps_nested_ids_and_uses_only_the_current_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/models" when request.Headers.GetValueOrDefault("Authorization") == "Bearer audome-fixture" => FixtureHost.Json(Models),
            "/api/v1/models" when request.Headers.GetValueOrDefault("Authorization") == "Bearer restricted" => FixtureHost.Json("""{"object":"list","data":[]}"""),
            "/v1/voices" when request.Headers.GetValueOrDefault("X-API-Key") == "raya-fixture" => FixtureHost.Json("""
                {"count":2,"voices":[{"id":"voice_001","name":"Hindi","language":"hi","model":"standard"},
                {"id":"voice_001","name":"Marathi","language":"mr","model":"m1"}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.GetAsync("/v1/models", Audome, Raya);
        var wire = await GatewayTests.Success(first);
        Assert.Contains("audome/tencent/hy4.1-flash", wire);
        Assert.Contains("raya/bakbak-tts/standard/hi/voice_001", wire);
        Assert.Contains("raya/bakbak-tts/m1/mr/voice_001", wire);
        Assert.DoesNotContain("voice-agents", wire);
        Assert.DoesNotContain("flux-video-upscale", wire);
        Assert.DoesNotContain("tilawa", wire);
        Assert.DoesNotContain("fixture/hidden", wire);
        using var restricted = await host.GetAsync("/v1/models", ("X-Audome-Key", "restricted"));
        Assert.DoesNotContain("tencent/hy4.1-flash", await GatewayTests.Success(restricted));
    }

    [Fact]
    public async Task Audome_chat_and_embeddings_preserve_native_fields_and_usage()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/models" => FixtureHost.Json(Models),
            "/api/v1/chat/completions" => ReplyToChat(request),
            "/api/v1/embeddings" => FixtureHost.Json("""
                {"object":"list","model":"cohere/embed-multilingual-v3.0","data":[{"object":"embedding","index":0,"embedding":[0.1]}],
                "usage":{"prompt_tokens":1,"total_tokens":1,"cost":0.000000115,"credits":0.0000115}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"audome/tencent/hy4.1-flash","stream":true,"messages":[{"role":"user","content":"Hi"}],"provider":{"zdr":true}}
            """, Audome);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("0.0000307", stream);
        Assert.Contains("0.00307", stream);
        using var embed = await host.PostAsync("/v1/embeddings", """
            {"model":"audome/cohere/embed-multilingual-v3.0","input":"test"}
            """, Audome);
        Assert.Contains("embedding", await GatewayTests.Success(embed));

        static HttpResponseMessage ReplyToChat(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("tencent/hy4.1-flash", request.Body!["model"]!.GetValue<string>());
            Assert.True(request.Body["provider"]!["zdr"]!.GetValue<bool>());
            Assert.True(request.Body["stream_options"]!["include_usage"]!.GetValue<bool>());
            return FixtureHost.Sse("""
                {"id":"cmpl_fixture","object":"chat.completion.chunk","created":1700000000,"model":"tencent/hy4.1-flash","choices":[{"index":0,"delta":{"content":"Hi"},"finish_reason":"stop"}]}
                """, """
                {"id":"cmpl_fixture","object":"chat.completion.chunk","created":1700000000,"model":"tencent/hy4.1-flash","choices":[],"usage":{"prompt_tokens":18,"completion_tokens":42,"total_tokens":60,"cost":0.0000307,"credits":0.00307}}
                """, "[DONE]");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Agent_decision_uses_opaque_conversation_receipt_and_is_not_retried(bool approve)
    {
        var decisions = 0;
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/agent/chat", request.Path);
            Assert.Equal("auto", request.Body!["model"]!.GetValue<string>());
            Assert.False(request.Body["stream"]!.GetValue<bool>());
            if (request.Body["confirm"] is null)
                return FixtureHost.Json("""
                    {"conversation_id":"private-conversation","reply":"Review this first.","steps":[],"results":[],
                    "confirm":{"actionId":"private-action","tool":"generate_video","credits":480},"stop":"confirm","credits":0.14}
                    """);
            Interlocked.Increment(ref decisions);
            Assert.Equal("private-conversation", request.Body["conversation_id"]!.GetValue<string>());
            Assert.Equal("private-action", request.Body["confirm"]!["actionId"]!.GetValue<string>());
            Assert.Equal(approve, request.Body["confirm"]!["approve"]!.GetValue<bool>());
            Assert.Null(request.Body["message"]);
            Assert.False(request.Headers.ContainsKey("Idempotency-Key"));
            return new(HttpStatusCode.ServiceUnavailable);
        });
        using var first = await host.PostAsync("/v1/responses", """{"model":"audome/agent","input":"Review the next step"}""", Audome);
        var wire = await GatewayTests.Success(first);
        Assert.DoesNotContain("private-conversation", wire);
        Assert.DoesNotContain("private-action", wire);
        var result = JsonNode.Parse(wire)!;
        var items = result["output"]!.AsArray();
        var receipt = items.Single(item => item?["name"]?.GetValue<string>() == "audome_conversation")!;
        var approval = items.Single(item => item?["type"]?.GetValue<string>() == "mcp_approval_request")!;
        Assert.Equal("generate_video", approval["name"]!.GetValue<string>());
        var input = new JsonArray(receipt.DeepClone(), approval.DeepClone(), new JsonObject { ["type"] = "mcp_approval_response",
            ["approval_request_id"] = approval["id"]!.GetValue<string>(), ["approve"] = approve });
        var body = new JsonObject { ["model"] = "audome/agent", ["input"] = input,
            ["streaik_mcp_approvals"] = result["metadata"]!["streaik_mcp_approvals"]!.DeepClone() };
        using var other = await host.PostAsync("/v1/responses", body.ToJsonString(), ("X-Audome-Key", "other-key"));
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        Assert.Equal(0, decisions);
        using var reply = await host.PostAsync("/v1/responses", body.ToJsonString(), Audome, ("Idempotency-Key", "do-not-replay"));
        Assert.False(reply.IsSuccessStatusCode);
        Assert.True(decisions == 1, await reply.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Raya_raw_audio_uses_generic_metadata_and_does_not_forward_upstream_audio_headers()
    {
        await using var host = await Start(_ =>
        {
            var response = new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3, 4]) };
            response.Content.Headers.ContentType = new("application/octet-stream");
            response.Headers.Add("X-Audio-Format", "pcm_s16le");
            response.Headers.Add("X-Audio-Sample-Rate", "22050");
            response.Headers.Add("X-Audio-Channels", "1");
            return response;
        });
        using var binary = await host.PostAsync("/v1/audio/speech", """
            {"model":"raya/bakbak-tts/m1/mr/voice_001","input":"test","response_format":"pcm"}
            """, Raya);
        Assert.Equal(HttpStatusCode.OK, binary.StatusCode);
        Assert.Equal("audio/pcm", binary.Content.Headers.ContentType?.MediaType);
        Assert.Equal("22050", Assert.Single(binary.Headers.GetValues("X-Sample-Rate")));
        Assert.DoesNotContain(binary.Headers, pair => pair.Key.StartsWith("X-Audio-", StringComparison.OrdinalIgnoreCase));
        using var batch = await host.PostAsync("/api/speech", """
            {"model":"raya/bakbak-tts/m1/mr/voice_001","text":"test","outputFormat":"pcm"}
            """, Raya);
        var wire = await GatewayTests.Success(batch);
        Assert.DoesNotContain("X-Audio-", wire, StringComparison.OrdinalIgnoreCase);
        var result = JsonNode.Parse(wire)!;
        Assert.Equal("pcm", (string?)result["audio"]?["format"]);
        Assert.Equal(22050, (int?)result["providerMetadata"]?["raya"]?["sampleRate"]);
    }

    [Fact]
    public async Task Raya_gateway_stream_keeps_the_voice_model_language_and_pcm_rate()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/text-to-speech/stream", request.Path);
            Assert.Equal("raya-fixture", request.Headers["X-API-Key"]);
            Assert.Equal("m1", request.Body!["model"]!.GetValue<string>());
            Assert.Equal("mr", request.Body["language"]!.GetValue<string>());
            Assert.Equal("voice_001", request.Body["voice_id"]!.GetValue<string>());
            Assert.Equal("raw", request.Body["output_format"]!["container"]!.GetValue<string>());
            var response = NamedSse("event: chunk\ndata: {\"type\":\"chunk\",\"status_code\":206,\"done\":false,\"data\":\"AQI=\",\"step_time\":0.1}\n\n"
                + "event: done\ndata: {\"type\":\"done\",\"status_code\":200,\"done\":true}\n\n");
            response.Headers.Add("X-Audio-Format", "pcm_s16le");
            response.Headers.Add("X-Audio-Sample-Rate", "22050");
            return response;
        });
        using var response = await host.PostAsync("/api/speech/stream", """
            {"model":"raya/bakbak-tts/m1/mr/voice_001","text":[{"type":"text","text":"नमस्कार"}],"outputFormat":{"type":"pcm","rate":22050}}
            """, Raya);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQI=", wire);
        Assert.Contains("stream-start", wire);
        Assert.Contains("\"audioFormat\":{", wire);
        Assert.DoesNotContain("X-Audio-", wire, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("22050", wire);
        Assert.Contains("finish", wire);
        Assert.DoesNotContain("\"cost\"", wire);
    }

    [Fact]
    public async Task Audome_API_Chat_can_resume_a_paused_native_stream_from_saved_parts()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/v1/agent/chat", request.Path);
            Assert.True(request.Body!["stream"]!.GetValue<bool>());
            if (request.Body["confirm"] is null)
                return NamedSse("event: conversation\ndata: {\"id\":\"private-conversation\"}\n\n"
                    + "event: delta\ndata: {\"text\":\"Review the step.\"}\n\n"
                    + "event: confirm\ndata: {\"action\":{\"actionId\":\"private-action\",\"tool\":\"generate_video\",\"credits\":480}}\n\n"
                    + "event: cost\ndata: {\"turnCredits\":0.14,\"conversationCredits\":9.14}\n\n"
                    + "event: done\ndata: {\"stop\":\"confirm\",\"conversationId\":\"private-conversation\",\"credits\":0.14}\n\n");
            Assert.Equal("private-conversation", request.Body["conversation_id"]!.GetValue<string>());
            Assert.False(request.Body["confirm"]!["approve"]!.GetValue<bool>());
            return NamedSse("event: delta\ndata: {\"text\":\"Step declined.\"}\n\n"
                + "event: done\ndata: {\"stop\":\"end\",\"conversationId\":\"private-conversation\",\"credits\":0}\n\n");
        });
        var chat = JsonNode.Parse("""
            {"id":"audome-test-chat","model":"audome/agent","messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"Check this"}]}]}
            """)!;
        using var first = await host.PostAsync("/api/chat", chat.ToJsonString(), Audome);
        var raw = await GatewayTests.Success(first);
        Assert.DoesNotContain("private-conversation", raw);
        Assert.True(raw.Contains("0.0014", StringComparison.Ordinal), raw);
        var chunks = raw.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        var approval = chunks.Single(item => (string?)item["type"] == "tool-approval-request");
        var proposal = chunks.Single(item => (string?)item["type"] == "tool-input-available" && JsonNode.DeepEquals(item["toolCallId"], approval["toolCallId"]));
        var receipt = chunks.Single(item => (string?)item["type"] == "tool-output-available" && ((string?)item["toolCallId"])?.StartsWith("audome-conversation-", StringComparison.Ordinal) == true);
        chat["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "audome_conversation", ["state"] = "output-available",
                ["providerExecuted"] = true, ["toolCallId"] = receipt["toolCallId"]!.DeepClone(), ["input"] = new JsonObject(), ["output"] = receipt["output"]!.DeepClone() },
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = proposal["toolName"]!.DeepClone(), ["state"] = "approval-responded",
                ["providerExecuted"] = true, ["toolCallId"] = proposal["toolCallId"]!.DeepClone(), ["input"] = proposal["input"]!.DeepClone(),
                ["toolMetadata"] = proposal["toolMetadata"]!.DeepClone(), ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = false } }) });
        using var second = await host.PostAsync("/api/chat", chat.ToJsonString(), Audome);
        Assert.Contains("Step declined.", await GatewayTests.Success(second));
        Assert.Equal(2, host.Requests.Count(request => request.Path == "/api/v1/agent/chat"));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, configure: services => services.AddAudome().AddRaya().AddStreaikReferences(),
            additionalHttpClients: ["audome", "audome-assets", "raya"]);

    private static HttpResponseMessage NamedSse(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
}
