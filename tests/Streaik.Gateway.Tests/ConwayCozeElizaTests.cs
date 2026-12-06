using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class ConwayCozeElizaTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Vercel = "/api/chat";

    [Fact]
    public async Task Catalog_discovers_models_pricing_bots_and_characters()
    {
        await using var host = await Start(request => request.Host switch
        {
            "inference.conway.tech" when request.Path == "/v1/models" => FixtureHost.Json("""
                {"models":[{"id":"vendor/model","display_name":"Conway Model","context_window":64000,"max_tokens":4096,"provider":"Vendor",
                    "supports_tools":true,"supports_vision":true,"pricing":{"input_per_million":2,"output_per_1k":0.005}},
                    {"id":"unavailable","available":false}]}
                """),
            "api.coze.com" when request.Path == "/v1/workspaces?page_size=20&page_num=1" => FixtureHost.Json("""
                {"code":0,"data":{"total_count":1,"workspaces":[{"id":"team"}]}}
                """),
            "api.coze.com" when request.Path.Contains("/v1/bots?workspace_id=team") && request.Path.EndsWith("page_index=1") => FixtureHost.Json(
                new JsonObject { ["code"] = 0, ["data"] = new JsonObject { ["total"] = 21,
                    ["items"] = new JsonArray(Enumerable.Range(1, 20).Select(i => (JsonNode)new JsonObject { ["id"] = i }).ToArray()) } }.ToJsonString()),
            "api.coze.com" when request.Path.Contains("publish_status=published_online") && request.Path.EndsWith("page_index=2") => FixtureHost.Json("""
                {"code":0,"data":{"total":21,"items":[{"id":21,"name":"Published Bot"}]}}
                """),
            "elizacloud.ai" when request.Path == "/api/v1/models" => FixtureHost.Json("""
                {"data":[{"id":"vendor/model","owned_by":"vendor","context_window":2048},{"id":"fal-ai/flux/dev","type":"image"}]}
                """),
            "elizacloud.ai" when request.Path == "/api/my-agents/characters?limit=1000" => FixtureHost.Json("""
                {"data":{"characters":[{"id":"character","name":"Eliza Character","bio":["First line","Second line"]}]}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Key("conway"), Key("coze"), Key("eliza"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(model => model!["id"]!.GetValue<string>());
        var conway = models["conway/vendor/model"]!;
        Assert.Equal(64000, (int?)conway["context_window"]);
        Assert.Equal(4096, (int?)conway["max_tokens"]);
        Assert.Equal(0.000002m, (decimal?)conway["pricing"]!["input"]);
        Assert.Equal(0.000005m, (decimal?)conway["pricing"]!["output"]);
        // The public catalog only allows its existing tag vocabulary.
        Assert.Equal("language", (string?)conway["type"]);
        Assert.False(models.ContainsKey("conway/unavailable"));
        Assert.Equal("Published Bot", (string?)models["coze/team/21"]!["name"]);
        Assert.Contains("agent", models["coze/team/21"]!["tags"]!.AsArray().Select(tag => (string?)tag));
        Assert.Equal("First line\nSecond line", (string?)models["eliza/character"]!["description"]);
        Assert.Equal("image", (string?)models["eliza/fal-ai/flux/dev"]!["type"]);
        Assert.Equal("video", (string?)models["eliza/fal-ai/veo3"]!["type"]);
        Assert.Equal("speech", (string?)models["eliza/eleven_v3"]!["type"]);
        Assert.Equal("transcription", (string?)models["eliza/voice/stt"]!["type"]);
        Assert.All(host.Requests.Where(req => req.Host == "api.coze.com"), req => Assert.Equal("Bearer coze-fixture", req.Headers["Authorization"]));
        Assert.Equal("Bearer conway-fixture", host.Requests.Single(req => req.Host == "inference.conway.tech").Headers["Authorization"]);
        Assert.Equal("Bearer eliza-fixture", host.Requests.Single(req => req.Path.StartsWith("/api/my-agents/")).Headers["Authorization"]);
    }

    [Theory]
    [InlineData("conway", Chat, false)]
    [InlineData("conway", Chat, true)]
    [InlineData("conway", Responses, false)]
    [InlineData("conway", Messages, true)]
    [InlineData("conway", Vercel, true)]
    [InlineData("eliza", Chat, false)]
    [InlineData("eliza", Responses, true)]
    [InlineData("eliza", Messages, false)]
    [InlineData("eliza", Vercel, true)]
    public async Task Compatible_chat_preserves_extensions_across_routes(string provider, string route, bool stream)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = Chat }));
        var payload = ChatPayload(provider, "vendor/model", route, stream,
            """{"future_request":{"fields":[1,false,null]},"model":"unsafe","stream":false,"authorization":"unsafe"}""");
        using var response = await host.PostAsync(route, payload.ToJsonString(), Key(provider));
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello", result);
        Assert.Contains("future_response", result);
        var request = Assert.Single(host.Requests);
        Assert.Equal(provider == "conway" ? "inference.conway.tech" : "elizacloud.ai", request.Host);
        Assert.Equal(provider == "conway" ? Chat : "/api" + Chat, request.Path);
        Assert.Equal($"Bearer {provider}-fixture", request.Headers["Authorization"]);
        Assert.Equal("vendor/model", (string?)request.Body!["model"]);
        Assert.Equal(stream, request.Stream);
        Assert.Equal(3, request.Body["future_request"]!["fields"]!.AsArray().Count);
        Assert.Null(request.Body["authorization"]);
        Assert.Null(request.Body[provider]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Coze_bridges_named_events_and_retains_conversation_metadata(string route, bool stream)
    {
        await using var host = await Start(_ => CozeSse(
            ("conversation.chat.created", """{"id":"chat-id","conversation_id":"conversation-id","created_at":1700000000,"activity":{"flag":true}}"""),
            ("conversation.message.delta", """{"id":"m","role":"assistant","type":"answer","content_type":"text","content":"hello"}"""),
            ("conversation.message.completed", """{"id":"m","role":"assistant","type":"answer","content_type":"text","content":"duplicate"}"""),
            ("conversation.chat.completed", """{"id":"chat-id","conversation_id":"conversation-id","usage":{"input_count":2,"output_count":3,"token_count":5},"marker":"raw-usage"}"""),
            ("done", "[DONE]")));
        var payload = ChatPayload("coze", "workspace/bot", route, stream,
            """{"user_id":"user-123","conversation_id":"thread & one","bot_id":"override","stream":false,"future_option":{"hold":null}}""");
        if (route == Chat && stream) payload["stream_options"] = JsonNode.Parse("""{"include_usage":true}""");
        using var response = await host.PostAsync(route, payload.ToJsonString(), Key("coze"));
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        Assert.Contains("conversation-id", body);
        Assert.Contains("raw-usage", body);
        Assert.Contains("\"activity\"", body);
        if (!stream && route == Chat)
        {
            var parsed = JsonNode.Parse(body)!;
            Assert.Equal("hello", (string?)parsed["choices"]![0]!["message"]!["content"]);
            Assert.Equal(5, (int?)parsed["usage"]!["total_tokens"]);
            Assert.Equal(4, parsed["coze_events"]!.AsArray().Count);
        }
        var outbound = Assert.Single(host.Requests);
        Assert.Equal("api.coze.com", outbound.Host);
        Assert.Equal("/v3/chat?conversation_id=thread%20%26%20one", outbound.Path);
        Assert.Equal("Bearer coze-fixture", outbound.Headers["Authorization"]);
        Assert.Equal("bot", (string?)outbound.Body!["bot_id"]);
        Assert.Equal("user-123", (string?)outbound.Body["user_id"]);
        Assert.True((bool?)outbound.Body["stream"]);
        Assert.Equal("question", (string?)outbound.Body["additional_messages"]![0]!["type"]);
        Assert.True(outbound.Body["future_option"]!.AsObject().ContainsKey("hold"));
        Assert.Null(outbound.Body["conversation_id"]);
    }

    [Theory]
    [InlineData("conversation.chat.failed", """{"last_error":{"msg":"Bot could not run"}}""")]
    [InlineData("error", "Bad request")]
    [InlineData("done", "[DONE]")]
    [InlineData("conversation.chat.requires_action", "{}")]
    public async Task Coze_never_reports_failed_or_truncated_stream_as_success(string name, string data)
    {
        await using var host = await Start(_ => CozeSse((name, data)));
        using var response = await host.PostAsync(Chat, ChatPayload("coze", "workspace/bot", Chat, false, "{}").ToJsonString(), Key("coze"));
        Assert.False(response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Coze_cancels_the_upstream_event_read_when_the_client_disconnects()
    {
        using var input = new WaitingEventStream();
        await using var host = await Start(_ => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(input) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } }
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
        {
            Content = new StringContent(ChatPayload("coze", "workspace/bot", Chat, true, "{}").ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Coze-Key", "coze-fixture");
        using var abort = new CancellationTokenSource();
        var pending = host.Client.SendAsync(request, abort.Token);
        try { await input.Started.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await abort.CancelAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var _ = await pending; });
        await input.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Eliza_image_returns_inline_assets_warnings_and_metadata_without_forwarding_credentials_to_delivery()
    {
        await using var host = await Start(request => request.Host == "assets.example.com"
            ? Binary("image/png")
            : FixtureHost.Json("""{"images":[{"url":"https://assets.example.com/out.png?sig=private","format":"png"}],"future":{"tags":[false]}}"""));
        using var response = await host.PostAsync("/api/images", """
            {"model":"eliza/fal-ai/flux/dev","prompt":"paint","aspectRatio":"16:9","n":5,"size":"1024x1024","seed":4,
             "files":[{"type":"file","data":"AQID","mediaType":"image/png"}],
             "providerOptions":{"eliza":{"style_preset":"cinematic","future_option":[null,2],"authorization":"unsafe"}}}
            """, Key("eliza"));
        var result = await Body(response);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.False((bool?)result["providerMetadata"]!["eliza"]!["future"]!["tags"]![0]);
        Assert.DoesNotContain("sig=private", result.ToJsonString());
        var warnings = result["warnings"]!.AsArray().Select(item => (string?)item!["feature"]).ToArray();
        Assert.Contains("numImages", warnings);
        Assert.Contains("size", warnings);
        Assert.Contains("seed", warnings);
        var requests = host.Requests.ToArray();
        Assert.Collection(requests, sent =>
        {
            Assert.Equal("/api/v1/generate-image", sent.Path);
            Assert.Equal("Bearer eliza-fixture", sent.Headers["Authorization"]);
            Assert.Equal("16:9", (string?)sent.Body!["aspectRatio"]);
            Assert.Equal(4, (int?)sent.Body["numImages"]);
            Assert.Equal("cinematic", (string?)sent.Body["stylePreset"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)sent.Body["sourceImage"]);
            Assert.Equal(2, sent.Body["future_option"]!.AsArray().Count);
        }, asset =>
        {
            Assert.Equal("assets.example.com", asset.Host);
            Assert.False(asset.Headers.ContainsKey("Authorization"));
            Assert.False(asset.Headers.ContainsKey("X-API-Key"));
        });
    }

    [Fact]
    public async Task Eliza_voice_endpoints_use_api_key_and_preserve_native_metadata()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/voice/tts" => Binary("audio/mpeg"),
            "/api/v1/voice/stt" => FixtureHost.Json("""{"transcript":"heard words","durationMs":"2500","extension":{"words":[1,2]}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"eliza/eleven_v3","text":"speak","voice":"voice-1","language":"en","outputFormat":"wav",
             "providerOptions":{"eliza":{"similarityBoost":"0.75","future":[true,null]}}}
            """, Key("eliza"));
        var audio = await Body(speech);
        Assert.Equal("AQID", (string?)audio["audio"]!["base64"]);
        Assert.Equal("mp3", (string?)audio["audio"]!["format"]);
        Assert.Equal(new[] { "outputFormat", "language" }, audio["warnings"]!.AsArray().Select(item => (string?)item!["feature"]));
        Assert.Equal("voice-1", (string?)audio["providerMetadata"]!["eliza"]!["voiceId"]);
        using var transcription = await host.PostAsync("/api/transcriptions", """
            {"model":"eliza/voice/stt","audio":"AQID","mediaType":"audio/wav","providerOptions":{"eliza":{"diarization":true}}}
            """, Key("eliza"));
        var result = await Body(transcription);
        Assert.Equal("heard words", (string?)result["text"]);
        Assert.Equal(2.5, (double?)result["durationInSeconds"]);
        Assert.Equal(2, (int?)result["providerMetadata"]!["eliza"]!["extension"]!["words"]![1]);
        var requests = host.Requests.ToArray();
        Assert.All(requests, request =>
        {
            Assert.Equal("eliza-fixture", request.Headers["X-API-Key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
        });
        Assert.Equal("eleven_v3", (string?)requests[0].Body!["modelId"]);
        Assert.Equal(0.75, (double?)requests[0].Body!["similarity_boost"]);
        Assert.True((bool?)requests[0].Body!["future"]![0]);
        Assert.Null(requests[0].Body!["language"]);
        Assert.Contains("name=audio", requests[1].RawBody);
        Assert.Contains("name=diarization", requests[1].RawBody);
    }

    [Fact]
    public async Task Eliza_video_uses_existing_polling_contract_and_keeps_results_credential_scoped()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"video":{"base64":"AQID","mime_type":"video/mp4"},"model":"fal-ai/veo3","future":{"frames":2}}
            """));
        using var start = await host.PostAsync("/api/videos", """
            {"model":"eliza/fal-ai/veo3","prompt":"make a movie","duration":3,
             "providerOptions":{"eliza":{"native":{"tone":null},"model":"unsafe","prompt":"unsafe"}}}
            """, Key("eliza"));
        var begun = await Body(start);
        Assert.Equal("duration", (string?)begun["warnings"]![0]!["feature"]);
        var operation = (string)begun["operation"]!;
        var path = $"/api/videos/{operation}";
        using var denied = await host.GetAsync(path, ("X-Eliza-Key", "different-fixture-key"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using var poll = await host.GetAsync(path, Key("eliza"));
        var result = await Body(poll);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal(2, (int?)result["providerMetadata"]!["eliza"]!["future"]!["frames"]);
        var outbound = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/generate-video", outbound.Path);
        Assert.Equal("make a movie", (string?)outbound.Body!["prompt"]);
        Assert.Equal("fal-ai/veo3", (string?)outbound.Body["model"]);
        Assert.True(outbound.Body["native"]!.AsObject().ContainsKey("tone"));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddConway().AddCoze().AddEliza().AddStreaikReferences(),
            additionalHttpClients: ["conway", "coze", "eliza", "eliza-assets"]);

    private static (string Name, string Value) Key(string provider) => ($"X-{provider}-Key", $"{provider}-fixture");

    private static JsonObject ChatPayload(string provider, string model, string route, bool stream, string options)
    {
        var body = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"max_tokens":64,"messages":[{"role":"user","content":"hello"}]}""",
            Vercel => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        body["model"] = $"{provider}/{model}";
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(options) };
        else { body["stream"] = stream; body[provider] = JsonNode.Parse(options); }
        return body;
    }

    private static HttpResponseMessage CozeSse(params (string Event, string Data)[] frames) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(frames.Select(frame => $"event: {frame.Event}\r\ndata: {frame.Data}\r\n\r\n")), Encoding.UTF8, "text/event-stream")
    };

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } }
    };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private sealed class WaitingEventStream : MemoryStream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) { Canceled.TrySetResult(); throw; }
            return 0;
        }
    }
}
