using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.TeamDay;
using Streaik.Providers.Thalam;
using Streaik.Providers.WAYSCloud;

namespace Streaik.Gateway.Tests;

public sealed class WAYSCloudTeamDayThalamTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private static readonly (string, string) Ways = ("x-wayscloud-key", "ways-fixture-key");
    private static readonly (string, string) Team = ("x-teamday-key", "team-fixture-key");
    private static readonly (string, string) Thalam = ("x-thalam-key", "thalam-fixture-key");

    [Fact]
    public async Task Discovers_provider_models_and_media_types()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("api.wayscloud.services", "/v1/models") => Json("""{"data":[{"id":"vendor/chat"},{"id":"embed-v2","type":"embedding"}]}"""),
            ("api.wayscloud.services", "/v1/chatbot/api/bots") => Json("""{"bots":[{"id":"bot-id","slug":"docs","name":"Docs bot"}]}"""),
            ("us.teamday.ai", "/api/v1/agents") => Json("""{"agents":[{"id":"writer","name":"Writer"}]}"""),
            ("api.thalam.ai", "/v1/models") => ModelCatalog(),
            _ => Unexpected(request)
        });
        using var response = await host.GetAsync("/v1/models", Ways, Team, Thalam);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("Docs bot", (string?)models["wayscloud/chatbot/docs"]!["name"]);
        Assert.Equal("transcription", (string?)models["wayscloud/transcription"]!["type"]);
        Assert.Equal("embedding", (string?)models["wayscloud/embed-v2"]!["type"]);
        Assert.Equal("Writer", (string?)models["teamday/writer"]!["name"]);
        Assert.Equal("image", (string?)models["thalam/diffuse"]!["type"]);
        Assert.Equal("speech", (string?)models["thalam/narrate"]!["type"]);
        Assert.Equal("video", (string?)models["thalam/animate"]!["type"]);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(Web)]
    public async Task WAYSCloud_language_models_use_existing_chat_and_translation_routes(string route)
    {
        await using var host = await Start(request => request.Path == Chat ? Language(request.Stream) : Unexpected(request));
        var request = GatewayTests.Request(route, "wayscloud/vendor/chat", route == Web);
        if (route == Web) request["providerMetadata"] = JsonNode.Parse("""{"wayscloud":{"future":[0,false,null]}}""");
        else request["wayscloud"] = JsonNode.Parse("""{"future":[0,false,null]}""");
        using var response = await host.PostAsync(route, request.ToJsonString(), Ways);
        Assert.Contains("native answer", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.wayscloud.services", sent.Host);
        Assert.Equal("Bearer " + Ways.Item2, sent.Headers["Authorization"]);
        Assert.Equal("vendor/chat", (string?)sent.Body!["model"]);
        Assert.Equal("[0,false,null]", sent.Body["future"]!.ToJsonString());
        Assert.Null(sent.Body["store"]);
        Assert.Null(sent.Body["stream_options"]);
    }

    [Fact]
    public async Task WAYSCloud_embeddings_return_raw_response_metadata_to_Vercel()
    {
        await using var host = await Start(request => request.Path == "/v1/embeddings"
            ? Json("""{"object":"list","model":"embed-v2","data":[{"object":"embedding","index":0,"embedding":[0.1,0.2]}],"usage":{"prompt_tokens":3,"total_tokens":3},"trace":{"flags":[0,false,null]},"api_key":"ways-fixture-key"}""")
            : Unexpected(request));
        using var response = await host.PostAsync("/api/embeddings", """
            {"model":"wayscloud/embed-v2","values":["a"],"providerOptions":{"wayscloud":{"native":{"purpose":"query"}}}}
            """, Ways);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("[0.1,0.2]", wire);
        Assert.Contains("[0,false,null]", wire);
        Assert.DoesNotContain(Ways.Item2, wire);
        Assert.Equal("query", (string?)Assert.Single(host.Requests).Body!["native"]!["purpose"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WAYSCloud_chatbot_keeps_citations_metadata_and_session_continuation(bool stream)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/chatbot/api/chat" => Json("""{"response":"bot answer","session_id":"s1","message_id":"m1","tokens_input":3,"tokens_output":2,"citations":[{"url":"https://docs.example/topic","title":"Topic","snippet":"source snippet"}],"trace":[0,false,null]}"""),
            "/v1/chatbot/api/chat/stream" => Sse("""
                data: {"type":"meta","data":{"session_id":"s1","citations":[{"url":"https://docs.example/topic","title":"Topic","snippet":"source snippet"}],"trace":[0,false,null]}}

                data: {"type":"token","content":"bot answer"}

                data: {"type":"done","data":{"message_id":"m1","tokens_input":3,"tokens_output":2}}
                """),
            _ => Unexpected(request)
        });
        var first = JsonNode.Parse("""
            {"model":"wayscloud/chatbot/docs","input":"hello","wayscloud":{"future":{"flags":[false,null]},"bot_id":"forged","message":"forged"}}
            """)!;
        first["stream"] = stream;
        using var response = await host.PostAsync(Responses, first.ToJsonString(), Ways);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("bot answer", wire);
        Assert.Contains("source snippet", wire);
        Assert.Contains("url_citation", wire);
        Assert.Contains("[0,false,null]", wire);
        var reply = stream ? Terminal(wire) : JsonNode.Parse(wire)!;
        Assert.Equal("s1", (string?)reply["providerMetadata"]!["wayscloud"]!["session_id"]);
        var receipt = Assert.Single(reply["output"]!.AsArray(), item => (string?)item!["type"] == "mcp_call");

        var next = new JsonObject { ["model"] = "wayscloud/chatbot/docs", ["input"] = new JsonArray(receipt!.DeepClone(), UserMessage("continue")) };
        using var continued = await host.PostAsync(Responses, next.ToJsonString(), Ways);
        await GatewayTests.Success(continued);
        Assert.Equal("[false,null]", host.Requests.First().Body!["future"]!["flags"]!.ToJsonString());
        Assert.Equal("docs", (string?)host.Requests.First().Body!["bot_id"]);
        Assert.Equal("hello", (string?)host.Requests.First().Body!["message"]);
        Assert.Equal("s1", (string?)host.Requests.Last().Body!["session_id"]);
        Assert.Equal("continue", (string?)host.Requests.Last().Body!["message"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WAYSCloud_transcript_upload_is_credential_free_and_jobs_are_cleaned_up(bool failUpload)
    {
        await using var host = await Start(request => (request.Method, request.Path) switch
        {
            ("POST", "/v1/transcript/jobs") => Json("""{"job_id":"job1","upload_url":"https://files.example/audio?sig=private"}"""),
            ("PUT", "/audio?sig=private") => new(failUpload ? HttpStatusCode.BadRequest : HttpStatusCode.OK),
            ("POST", "/v1/transcript/jobs/job1/upload-complete") => new(HttpStatusCode.NoContent),
            ("GET", "/v1/transcript/jobs/job1") => Json("""{"job_id":"job1","status":"ready","audio_duration_sec":1.4,"language":"nl","segments":[{"content":"Hallo","start_sec":0.2,"end_sec":1.4,"speaker":"a"}],"upload_url":"https://files.example/audio?sig=private"}"""),
            ("DELETE", "/v1/transcript/jobs/job1") => new(HttpStatusCode.NoContent),
            _ => Unexpected(request)
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"wayscloud/transcription","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"wayscloud":{"filename":"voice.wav","language":"nl","future":[0,false,null],"file_size_bytes":50}}}
            """, Ways);
        if (failUpload) Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        else
        {
            var body = await Body(response);
            Assert.Equal("Hallo", (string?)body["text"]);
            Assert.Equal(0.2, (double?)body["segments"]![0]!["startSecond"]);
            Assert.Equal("a", (string?)body["providerMetadata"]!["wayscloud"]!["segments"]![0]!["speaker"]);
            Assert.DoesNotContain("sig=private", body.ToJsonString());
        }
        Assert.Equal(failUpload ? ["POST", "PUT", "DELETE"] : new[] { "POST", "PUT", "POST", "GET", "DELETE" }, host.Requests.Select(request => request.Method));
        var create = host.Requests.First().Body!;
        Assert.Equal(3, (int?)create["file_size_bytes"]);
        Assert.Equal("voice.wav", (string?)create["filename"]);
        Assert.Equal("[0,false,null]", create["future"]!.ToJsonString());
        var transfer = Assert.Single(host.Requests, request => request.Host == "files.example");
        Assert.False(transfer.Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer " + Ways.Item2, host.Requests.Last().Headers["Authorization"]);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Chat, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task TeamDay_preserves_session_and_raw_options_across_agent_routes(string route, bool stream)
    {
        await using var host = await Start(TeamReply);
        var request = GatewayTests.Request(route, "teamday/writer", stream);
        if (route == Web) request["providerMetadata"] = JsonNode.Parse("""{"teamday":{"spaceId":"sp1","future":{"x":[0,false,null]}}}""");
        else request["teamday"] = JsonNode.Parse("""{"spaceId":"sp1","future":{"x":[0,false,null]}}""");
        using var response = await host.PostAsync(route, request.ToJsonString(), Team);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("team answer", wire);
        Assert.Contains("ses1", wire);
        Assert.Contains("[1,false,null]", wire);
        Assert.DoesNotContain(Team.Item2, wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("us.teamday.ai", sent.Host);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("sp1", (string?)sent.Body!["spaceId"]);
        Assert.Equal("[0,false,null]", sent.Body["future"]!["x"]!.ToJsonString());
    }

    [Fact]
    public async Task TeamDay_uses_an_agent_bound_receipt_to_replay_the_latest_turn()
    {
        await using var host = await Start(TeamReply);
        using var response = await host.PostAsync(Responses, """{"model":"teamday/writer","input":"first","stream":true}""", Team);
        var reply = Terminal(await GatewayTests.Success(response));
        var receipt = Assert.Single(reply["output"]!.AsArray(), item => (string?)item!["type"] == "mcp_call");
        var next = new JsonObject { ["model"] = "teamday/writer", ["input"] = new JsonArray(receipt!.DeepClone(), UserMessage("second")) };
        using var continued = await host.PostAsync(Responses, next.ToJsonString(), Team);
        await GatewayTests.Success(continued);
        Assert.Equal("ses1", (string?)host.Requests.Last().Body!["sessionId"]);
        Assert.Equal("chat1", (string?)host.Requests.Last().Body!["chatId"]);
        Assert.Equal("user: second", (string?)host.Requests.Last().Body!["message"]);
        next["model"] = "teamday/other";
        using var mismatched = await host.PostAsync(Responses, next.ToJsonString(), Team);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatched.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Vercel_replays_the_provider_executed_receipt_on_a_fresh_turn(bool teamDay)
    {
        await using var host = await Start(request => teamDay ? TeamReply(request) : request.Path == "/v1/chatbot/api/chat/stream" ? Sse("""
            data: {"type":"meta","data":{"session_id":"s1"}}

            data: {"type":"token","content":"bot answer"}

            data: {"type":"done"}
            """) : Unexpected(request));
        var model = teamDay ? "teamday/writer" : "wayscloud/chatbot/docs";
        var key = teamDay ? Team : Ways;
        var initial = GatewayTests.Request(Web, model, true);
        using var response = await host.PostAsync(Web, initial.ToJsonString(), key);
        var frames = Frames(await GatewayTests.Success(response)).ToArray();
        var start = Assert.Single(frames, frame => (string?)frame["type"] == "tool-input-available");
        var output = Assert.Single(frames, frame => (string?)frame["type"] == "tool-output-available");
        Assert.True((bool?)output["providerExecuted"]);
        var receipt = new JsonObject { ["type"] = "tool-" + (string?)start["toolName"], ["state"] = "output-available",
            ["toolCallId"] = start["toolCallId"]!.DeepClone(), ["providerExecuted"] = true, ["output"] = output["output"]!.DeepClone() };
        initial["messages"] = new JsonArray(
            new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(receipt) },
            new JsonObject { ["id"] = "b", ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "follow up" }) });
        using var replay = await host.PostAsync(Web, initial.ToJsonString(), key);
        Assert.Contains(teamDay ? "team answer" : "bot answer", await GatewayTests.Success(replay));
        var sent = host.Requests.Last().Body!;
        Assert.Equal(teamDay ? "ses1" : "s1", (string?)sent[teamDay ? "sessionId" : "session_id"]);
        Assert.Equal(teamDay ? "user: follow up" : "follow up", (string?)sent["message"]);
    }

    [Fact]
    public async Task TeamDay_replays_a_chat_completion_message_with_its_session_receipt()
    {
        await using var host = await Start(TeamReply);
        var request = GatewayTests.Request(Chat, "teamday/writer", false);
        using var first = await host.PostAsync(Chat, request.ToJsonString(), Team);
        var assistant = (await Body(first))["choices"]![0]!["message"]!;
        request["messages"]!.AsArray().Add(assistant.DeepClone());
        request["messages"]!.AsArray().Add(new JsonObject { ["role"] = "user", ["content"] = "continue" });
        using var second = await host.PostAsync(Chat, request.ToJsonString(), Team);
        Assert.Contains("team answer", await GatewayTests.Success(second));
        Assert.Equal("ses1", (string?)host.Requests.Last().Body!["sessionId"]);
        Assert.Equal("user: continue", (string?)host.Requests.Last().Body!["message"]);
    }

    [Fact]
    public async Task Thalam_image_edits_forward_native_fields_and_inline_assets_without_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/images/generations" => Json("""{"created":1700000000,"data":[{"url":"https://cdn.example/image.webp?sig=private","seed":9}],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3},"native":[0,false,null]}"""),
            "/image.webp?sig=private" => Bytes("image/webp"),
            _ => Unexpected(request)
        });
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"thalam/diffuse","prompt":"recolor","images":[{"image_url":"https://ref.example/input.png"},{"image_url":"data:image/png;base64,AQID"}],
             "providerOptions":{"thalam":{"aspect_ratio":"4:3","future":{"detail":[0,false,null]}}}}
            """, Thalam);
        var body = await Body(response);
        Assert.Equal("webp", (string?)body["output_format"]);
        Assert.Equal("AQID", (string?)body["data"]![0]!["b64_json"]);
        Assert.Equal(9, (int?)body["providerMetadata"]!["thalam"]!["response"]!["data"]![0]!["seed"]);
        Assert.DoesNotContain("sig=private", body.ToJsonString());
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("[\"https://ref.example/input.png\",\"data:image/png;base64,AQID\"]", sent.Body!["image"]!.ToJsonString());
        Assert.Equal("4:3", (string?)sent.Body["aspect_ratio"]);
        Assert.Equal("[0,false,null]", sent.Body["future"]!["detail"]!.ToJsonString());
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("/api/images", "diffuse", "image_generation", "images/generations")]
    [InlineData("/api/speech", "narrate", "AQID", "audio/speech")]
    public async Task Thalam_media_uses_existing_Vercel_contracts(string route, string model, string marker, string endpoint)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/images/generations" => Json("""{"data":[{"b64_json":"AQID"}],"image_generation":{"quality":"native"}}"""),
            "/v1/audio/speech" => Bytes("audio/mpeg"),
            _ => Unexpected(request)
        });
        using var response = await host.PostAsync(route, $$$$"""
            {"model":"thalam/{{{{model}}}}","prompt":"create it","text":"say this","voice":"speaker","providerOptions":{"thalam":{"future":[0,false,null]}}}
            """, Thalam);
        Assert.Contains(marker, await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/" + endpoint, sent.Path);
        Assert.Equal("[0,false,null]", sent.Body!["future"]!.ToJsonString());
    }

    [Fact]
    public async Task Thalam_video_can_be_polled_with_an_opaque_operation_and_keeps_native_states()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/videos/generations" => Json("""{"task_id":"video1","status":"queued"}"""),
            "/v1/videos/tasks/video1" => Interlocked.Increment(ref polls) == 1
                ? Json("""{"task":{"status":"running","progress":25}}""")
                : Json("""{"task":{"status":"TASK_STATUS_SUCCEED"},"videos":[{"video_url":"https://cdn.example/clip.mp4?sig=private","duration":5}],"trace":[false,null]}"""),
            "/clip.mp4?sig=private" => Bytes("video/mp4"),
            _ => Unexpected(request)
        });
        using var began = await host.PostAsync("/api/videos", """
            {"model":"thalam/animate","prompt":"animate","image":{"type":"url","url":"https://ref.example/first.png"},
             "duration":5,"aspectRatio":"16:9","providerOptions":{"thalam":{"future":[0,false,null],"model":"override"}}}
            """, Thalam);
        var operation = (string)(await Body(began))["operation"]!;
        using var pending = await host.GetAsync($"/api/videos/{operation}", Thalam);
        Assert.Equal(25, (int?)(await Body(pending))["providerMetadata"]!["thalam"]!["task"]!["progress"]);
        using var done = await host.GetAsync($"/api/videos/{operation}", Thalam);
        var output = await Body(done);
        Assert.Equal("completed", (string?)output["status"]);
        Assert.Equal("AQID", (string?)output["videos"]![0]!["data"]);
        Assert.Equal("[false,null]", output["providerMetadata"]!["thalam"]!["trace"]!.ToJsonString());
        Assert.DoesNotContain("sig=private", output.ToJsonString());
        Assert.Equal("animate", (string?)host.Requests.First().Body!["model"]);
        Assert.Equal("https://ref.example/first.png", (string?)host.Requests.First().Body!["image_url"]);
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    private static HttpResponseMessage ModelCatalog() => Json("""
        {"data":[{"id":"diffuse","capabilities":{"image":true}},{"id":"narrate","modality":"tts"},{"id":"animate","type":"video"},{"id":"vendor/chat","type":"llm"}]}
        """);
    private static HttpResponseMessage TeamReply(FixtureHost.UpstreamRequest request) => request.Path == "/api/v1/agents/writer/execute"
        ? request.Stream ? Sse("""
            event: meta
            data: {"executionId":"e1","chatId":"chat1","sessionId":"ses1","trace":[1,false,null]}

            event: message
            data: {"delta":{"type":"text_delta","text":"team answer"}}

            event: result
            data: {"sessionId":"ses1","usage":{"input_tokens":3,"output_tokens":2}}
            """) : Json("""
            {"executionId":"e1","chatId":"chat1","sessionId":"ses1","result":"team answer","usage":{"input_tokens":3,"output_tokens":2},"trace":[1,false,null],"api_key":"team-fixture-key"}
            """) : Unexpected(request);
    private static HttpResponseMessage Language(bool stream) => stream ? Sse("""
        data: {"id":"reply","object":"chat.completion.chunk","created":1700000000,"model":"vendor/chat","choices":[{"index":0,"delta":{"role":"assistant","content":"native answer"},"finish_reason":null}]}

        data: {"id":"reply","object":"chat.completion.chunk","created":1700000000,"model":"vendor/chat","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

        data: [DONE]
        """) : Json("""
        {"id":"reply","object":"chat.completion","created":1700000000,"model":"vendor/chat","choices":[{"index":0,"message":{"role":"assistant","content":"native answer"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":2,"total_tokens":5}}
        """);
    private static HttpResponseMessage Unexpected(FixtureHost.UpstreamRequest request) => throw new InvalidOperationException($"Unexpected fixture: {request.Method} {request.Host}{request.Path}");
    private static HttpResponseMessage Json(string body) => FixtureHost.Json(body);
    private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body + "\n\n", Encoding.UTF8, "text/event-stream") };
    private static HttpResponseMessage Bytes(string mime) => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
    private static JsonNode UserMessage(string text) => new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = text };
    private static IEnumerable<JsonNode> Frames(string wire) => wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[6..])!);
    private static JsonNode Terminal(string wire) => Frames(wire).Single(frame => (string?)frame["type"] == "response.completed")["response"]!;
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddWAYSCloud().AddTeamDay().AddThalam().AddStreaikReferences(),
            additionalHttpClients: ["wayscloud", "wayscloud-upload", "teamday", "thalam", "thalam-assets"]);
}
