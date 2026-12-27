using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class OpenCodeGoStepFunHeyGenTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Web = "/api/chat";
    private const string Agents = "/v3/video-agents";
    private const string Raw = "[false,null,9007199254740993,{\"nested\":true}]";
    private static readonly (string, string) Go = ("x-opencodego-key", "fixture-opencode");
    private static readonly (string, string) Step = ("x-stepfun-key", "fixture-stepfun");
    private static readonly (string, string) Hey = ("x-heygen-key", "fixture-heygen");

    [Theory]
    [InlineData("opencodego", "gpt-fixture", Responses)]
    [InlineData("opencodego", "claude-fixture", Messages)]
    [InlineData("opencodego", "qwen-fixture", Messages)]
    [InlineData("opencodego", "glm-fixture", Chat)]
    [InlineData("stepfun", "step-3", Chat)]
    public async Task Vercel_chat_uses_the_model_family_protocol_and_forwards_scoped_options(string provider, string model, string route)
    {
        var isGo = provider == "opencodego";
        var key = isGo ? Go : Step;
        await using var host = await Start(request =>
        {
            if (isGo && request.Path == "/inference/go/v1/models") return OpenCodeFixture.TextModels(true);
            Assert.Equal(isGo ? OpenCodeFixture.Path(route, true) : route, request.Path);
            Assert.Equal("Bearer " + key.Item2, request.Headers["Authorization"]);
            if (isGo) Assert.Equal("fixture-session", request.Headers["x-opencode-session"]);
            Assert.Equal(model, (string?)request.Body!["model"]);
            Assert.Equal(Raw, request.Body["future_option"]!.ToJsonString());
            Assert.False(request.Body.AsObject().ContainsKey("api_key"));
            return FixtureHost.Reply(request with { Path = route });
        });
        var body = GatewayTests.Request(Web, provider + "/" + model, true);
        body["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse($$"""{"future_option":{{Raw}},"api_key":"wrong"}""") };
        body["id"] = "fixture-session";
        using var response = await host.PostAsync(Web, body.ToJsonString(), key);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests, request => request.Method == "POST");
    }

    [Theory]
    [InlineData("opencodego", Chat, true)]
    [InlineData("opencodego", Responses, false)]
    [InlineData("opencodego", Messages, false)]
    [InlineData("stepfun", Chat, false)]
    [InlineData("stepfun", Responses, true)]
    [InlineData("stepfun", Messages, true)]
    public async Task Native_text_routes_preserve_upstream_extensions(string provider, string route, bool stream)
    {
        var isGo = provider == "opencodego";
        var key = isGo ? Go : Step;
        await using var host = await Start(request =>
        {
            if (isGo && request.Path == "/inference/go/v1/models") return OpenCodeFixture.TextModels(true);
            Assert.Equal(isGo ? OpenCodeFixture.Path(route, true) : route, request.Path);
            Assert.Equal(stream, request.Stream);
            Assert.Equal(Raw, request.Body!["future_wire"]!.ToJsonString());
            return FixtureHost.Reply(request with { Path = route });
        });
        var body = GatewayTests.Request(route, provider + "/demo", stream);
        body["future_wire"] = JsonNode.Parse(Raw);
        using var response = await host.PostAsync(route, body.ToJsonString(), key);
        var text = await GatewayTests.Success(response);
        Assert.Contains(route == Messages && stream ? "future_content" : "future_response", text);
    }

    [Theory]
    [InlineData("x-claude-code-session-id", Messages)]
    [InlineData("session-id", Responses)]
    public async Task Native_coding_harness_session_headers_are_forwarded_unchanged(string header, string route)
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/inference/go/v1/models")
            {
                Assert.False(request.Headers.ContainsKey(header));
                return OpenCodeFixture.TextModels(true);
            }
            Assert.Equal(OpenCodeFixture.Path(route, true), request.Path);
            Assert.Equal("harness-session", request.Headers[header]);
            Assert.False(request.Headers.ContainsKey("x-opencode-session"));
            return FixtureHost.Reply(request with { Path = route });
        });
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "opencodego/demo", false).ToJsonString(), Go, (header, "harness-session"));
        Assert.Contains("hello", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task Catalog_lists_native_models_voice_variants_and_paginated_private_models()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/inference/go/v1/models" => OpenCodeFixture.TextModels(true),
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"step-tts-2"},{"id":"step-asr-2"}]}"""),
            "/v3/voices?type=public&engine=starfish&limit=100" => FixtureHost.Json("""{"data":{"voices":[{"voice_id":"voice-a"}],"next_token":"a&b"}}"""),
            "/v3/voices?type=public&engine=starfish&limit=100&token=a%26b" => FixtureHost.Json("""{"data":[{"voice_id":"voice-b"}]}"""),
            "/v3/voices?type=private&engine=starfish&limit=100" => FixtureHost.Json("""{"data":[{"voice_id":"private-c"}]}"""),
            Agents + "/styles?limit=100" => FixtureHost.Json("""{"data":[{"style_id":"animations","name":"Animations"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Go, Step, Hey);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(model => (string)model!["id"]!, model => (string?)model!["type"]);
        Assert.Contains("opencodego/qwen-fixture", models.Keys);
        Assert.Equal("speech", models["stepfun/step-tts-2/vibrant-youth"]);
        Assert.Equal("transcription", models["stepfun/step-asr-2"]);
        Assert.Equal("speech", models["heygen/voice-b"]);
        Assert.Equal("speech", models["heygen/private-c"]);
        Assert.Equal("video", models["heygen/video_agent/animations"]);
        Assert.Equal("language", models["heygen/video_agent/chat"]);
        Assert.All(host.Requests.Where(request => request.Host == "api.heygen.com"), request => Assert.Equal(Hey.Item2, request.Headers["x-api-key"]));
    }

    [Fact]
    public async Task StepFun_sends_voice_and_nested_ASR_options_and_streams_native_deltas()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("Bearer fixture-stepfun", request.Headers["Authorization"]);
            if (request.Path == "/v1/audio/speech")
            {
                Assert.Equal("step-tts-2", (string?)request.Body!["model"]);
                Assert.Equal("lively-girl", (string?)request.Body["voice"]);
                Assert.Equal("warm", (string?)request.Body["voice_label"]!["emotion"]);
                Assert.Equal(Raw, request.Body["future"]!.ToJsonString());
                return Binary("audio/mpeg");
            }
            Assert.Equal("/v1/audio/asr/sse", request.Path);
            Assert.Equal("AQID", (string?)request.Body!["audio"]!["data"]);
            Assert.Equal("wav", (string?)request.Body["audio"]!["input"]!["format"]!["type"]);
            Assert.Equal("step-asr-2", (string?)request.Body["audio"]!["input"]!["transcription"]!["model"]);
            Assert.Equal("nl", (string?)request.Body["audio"]!["input"]!["transcription"]!["language"]);
            Assert.Equal(Raw, request.Body["audio"]!["input"]!["future"]!.ToJsonString());
            return FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"hoi"}""",
                """{"type":"transcript.text.done","text":"hoi daar","trace_id":"trace-a","api_key":"fixture-stepfun"}""");
        });
        using var speech = await host.PostAsync("/v1/audio/speech", $$$$"""{"model":"stepfun/step-tts-2/lively-girl","input":"Hello","voice":"ignored","stepfun":{"voice_label":{"emotion":"warm"},"future":{{{{Raw}}}}}}""", Step);
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        var options = $$$$"""{"audio":{"input":{"future":{{{{Raw}}}},"transcription":{"language":"nl"}}} }""";
        using var stream = await host.PostAsync("/api/transcriptions/stream", $$$$"""{"model":"stepfun/step-asr-2","audio":"AQID","inputAudioFormat":{"type":"audio/wav"},"includeRawChunks":true,"providerOptions":{"stepfun":{{{{options}}}}}}""", Step);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("transcript-delta", wire);
        Assert.Contains("trace-a", wire);
        Assert.DoesNotContain(Step.Item2, wire);

        using var form = new MultipartFormDataContent();
        using var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new("audio/wav");
        form.Add(audio, "file", "clip.wav");
        form.Add(new StringContent("stepfun/step-asr-2"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent(options), "stepfun");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Step);
        var sse = await GatewayTests.Success(native);
        Assert.Contains("transcript.text.delta", sse);
        Assert.Contains("transcript.text.done", sse);
        Assert.Contains("hoi daar", sse);
    }

    [Fact]
    public async Task HeyGen_video_polls_and_speech_uses_SSE_without_sending_keys_to_assets()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.example.com")
            {
                Assert.False(request.Headers.ContainsKey("x-api-key"));
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return Binary(request.Path.StartsWith("/result.mp4", StringComparison.Ordinal) ? "video/mp4" : "audio/mpeg");
            }
            Assert.Equal(Hey.Item2, request.Headers["x-api-key"]);
            switch (request.Path)
            {
                case Agents:
                    Assert.Equal("animations", (string?)request.Body!["style_id"]);
                    Assert.Equal(Raw, request.Body["future"]!.ToJsonString());
                    return FixtureHost.Json("""{"data":{"video_id":"video-a","trace":"started"}}""");
                case "/v3/videos/video-a":
                    return ++polls == 1 ? FixtureHost.Json("""{"data":{"status":"processing"}}""")
                        : FixtureHost.Json("""{"data":{"status":"completed","video_url":"https://cdn.example.com/result.mp4?signature=private","trace":"finished"}}""");
                case "/v3/voices/speech":
                    Assert.Equal("voice-a", (string?)request.Body!["voice_id"]);
                    Assert.Equal("ssml", (string?)request.Body["input_type"]);
                    Assert.Equal(Raw, request.Body["future"]!.ToJsonString());
                    return FixtureHost.Json("""{"data":{"audio_url":"https://cdn.example.com/result.mp3?signature=private"}}""");
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var created = await host.PostAsync("/api/videos", $$$$"""{"model":"heygen/video_agent/animations","prompt":"A tornado","providerOptions":{"heygen":{"future":{{{{Raw}}}}}}}""", Hey);
        var operation = (string)JsonNode.Parse(await GatewayTests.Success(created))!["operation"]!;
        using var pending = await host.GetAsync("/api/videos/" + operation, Hey);
        Assert.Equal("pending", (string?)JsonNode.Parse(await GatewayTests.Success(pending))!["status"]);
        using var complete = await host.GetAsync("/api/videos/" + operation, Hey);
        var wire = await GatewayTests.Success(complete);
        Assert.Contains("finished", wire);
        Assert.Contains("AQID", wire);
        Assert.DoesNotContain("signature=private", wire);
        using var speech = await host.PostAsync("/v1/audio/speech", $$$$"""{"model":"heygen/voice-a","input":"<speak>Hello</speak>","stream_format":"sse","heygen":{"future":{{{{Raw}}}}}}""", Hey);
        var audio = await GatewayTests.Success(speech);
        Assert.Contains("speech.audio.delta", audio);
        Assert.Contains("AQID", audio);
        Assert.Contains("speech.audio.done", audio);
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Messages, true)]
    [InlineData(Chat, false)]
    public async Task HeyGen_agent_uses_existing_V1_bridges(string route, bool stream)
    {
        await using var host = await Start(request => request.Method == "POST"
            ? FixtureHost.Json("""{"data":{"session_id":"session-v1"}}""")
            : FixtureHost.Json("""{"data":{"status":"completed","messages":[{"role":"model","content":"Agent answer"}]}}"""));
        var body = GatewayTests.Request(route, "heygen/video_agent/chat", stream);
        body["heygen"] = JsonNode.Parse("""{"orientation":"portrait","future":{"value":7}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Hey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Agent answer", wire);
        Assert.Contains("session-v1", wire);
        var submit = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(Agents, submit.Path);
        Assert.Equal("portrait", (string?)submit.Body!["orientation"]);
        Assert.Equal(7, (int?)submit.Body["future"]!["value"]);
    }

    [Fact]
    public async Task StepFun_distinguishes_terminated_transcripts_from_a_cut_off_upstream()
    {
        var calls = 0;
        const string delta = """{"type":"transcript.text.delta","delta":"partial words"}""";
        await using var host = await Start(_ => ++calls == 1 ? FixtureHost.Sse(delta, "[DONE]") : FixtureHost.Sse(delta));
        const string request = """{"model":"stepfun/step-asr-2","audio":"AQID","mediaType":"audio/wav"}""";
        using var unauthenticated = await host.PostAsync("/api/transcriptions", request);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Empty(host.Requests);
        using var complete = await host.PostAsync("/api/transcriptions", request, Step);
        Assert.Contains("partial words", await GatewayTests.Success(complete));
        using var incomplete = await host.PostAsync("/api/transcriptions", request, Step);
        Assert.Equal(HttpStatusCode.BadGateway, incomplete.StatusCode);
    }

    [Fact]
    public async Task StepFun_speech_SSE_uses_the_native_WebSocket_handshake_and_audio_frames()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var upstream = builder.Build();
        upstream.UseWebSockets();
        upstream.MapGet("/v1/realtime/audio", async context =>
        {
            Assert.Equal("stepaudio-2.5-tts", context.Request.Query["model"].ToString());
            Assert.Equal("Bearer fixture-stepfun", context.Request.Headers.Authorization.ToString());
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var ct = context.RequestAborted;
            Task Send(string json, bool end = true) => socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, end, ct);
            async Task<JsonNode> Receive()
            {
                var buffer = new byte[8192];
                var message = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                Assert.True(message.EndOfMessage);
                return JsonNode.Parse(buffer.AsSpan(0, message.Count))!;
            }
            await Send("""{"type":"tts.connection.done","data":{"session_id":"speech-a"}}""");
            var create = await Receive();
            Assert.Equal("tts.create", (string?)create["type"]);
            Assert.Equal("speech-a", (string?)create["data"]!["session_id"]);
            Assert.Equal("lively-girl", (string?)create["data"]!["voice_id"]);
            Assert.Equal(Raw, create["data"]!["future"]!.ToJsonString());
            await Send("""{"type":"tts.response.created","data":{"session_id":"speech-a"}}""");
            var text = await Receive();
            Assert.Equal("tts.text.delta", (string?)text["type"]);
            Assert.Equal("Hello", (string?)text["data"]!["text"]);
            Assert.Equal("tts.text.done", (string?)(await Receive())["type"]);
            await Send("""{"type":"tts.response.audio.delta","data":{"session_id":"speech-a","audio": """ + "\"", false);
            await Send("""AQID"}}""");
            await Send("""{"type":"tts.response.audio.done","data":{"session_id":"speech-a"}}""");
        });
        await upstream.StartAsync();
        await using var host = await FixtureHost.StartAsync(configure: services =>
        {
            services.AddStepFun();
            services.AddHttpClient("stepfun-speech", client => client.BaseAddress = new Uri(upstream.Urls.Single() + "/v1/"));
        });
        using var response = await host.PostAsync("/v1/audio/speech", $$$$"""
            {"model":"stepfun/stepaudio-2.5-tts/lively-girl","input":"Hello","stream_format":"sse","stepfun":{"future":{{{{Raw}}}}}}
            """, Step);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("speech.audio.done", wire);
    }

    [Fact]
    public async Task HeyGen_Vercel_receipt_resumes_a_session_and_projects_resources_inline()
    {
        var submits = 0;
        await using var host = await Start(request => (request.Method, request.Path) switch
        {
            ("POST", Agents) => Submit(request, false),
            ("POST", Agents + "/session-a") => Submit(request, true),
            ("GET", Agents + "/session-a") when submits == 1 => FixtureHost.Json("""
                {"data":{"status":"waiting_for_input","messages":[{"role":"user","content":"first"},{"role":"model","content":"Initial answer","resource_ids":["clip-a"]}]}}
                """),
            ("GET", Agents + "/session-a") => FixtureHost.Json("""
                {"data":{"status":"completed","run_id":"run-b","messages":[{"role":"user","content":"first"},{"role":"model","content":"Initial answer"},{"role":"user","content":"revise"},{"role":"model","content":"Updated answer"}]}}
                """),
            ("GET", Agents + "/session-a/resources/clip-a") => FixtureHost.Json("""{"data":{"url":"https://cdn.example.com/clip.mp4?sig=private","resource_type":"video","trace":"clip-trace"}}"""),
            ("GET", "/clip.mp4?sig=private") => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        var chat = JsonNode.Parse($$$$"""
            {"id":"chat-fixture","model":"heygen/video_agent/chat","providerMetadata":{"heygen":{"future":{{{{Raw}}}}}},"messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"first"}]}]}
            """)!;
        using var first = await host.PostAsync(Web, chat.ToJsonString(), Hey);
        var wire = await GatewayTests.Success(first);
        Assert.Contains("Initial answer", wire);
        Assert.Contains("data:video/mp4;base64,AQID", wire);
        Assert.Contains("clip-trace", wire);
        Assert.DoesNotContain("sig=private", wire);
        Assert.DoesNotContain(Hey.Item2, wire);
        var receipt = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).Single(item => (string?)item["type"] == "tool-output-available");
        chat["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolName"] = "create_video_agent_session", ["state"] = "output-available", ["providerExecuted"] = true,
            ["toolCallId"] = receipt["toolCallId"]!.DeepClone(), ["input"] = new JsonObject(), ["output"] = receipt["output"]!.DeepClone(),
            ["resultProviderMetadata"] = receipt["providerMetadata"]!.DeepClone()
        }) });
        chat["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"revise"}]}"""));
        using var resumed = await host.PostAsync(Web, chat.ToJsonString(), Hey);
        var latest = await GatewayTests.Success(resumed);
        Assert.Contains("Updated answer", latest);
        Assert.DoesNotContain("\"delta\":\"Initial answer\"", latest);
        Assert.Equal(2, submits);

        HttpResponseMessage Submit(FixtureHost.UpstreamRequest request, bool resume)
        {
            submits++;
            Assert.Equal(Hey.Item2, request.Headers["x-api-key"]);
            Assert.Equal(Raw, request.Body!["future"]!.ToJsonString());
            if (resume) Assert.Equal("revise", (string?)request.Body["message"]);
            else Assert.Equal("chat", (string?)request.Body["mode"]);
            return FixtureHost.Json(resume ? """{"data":{"run_id":"run-b"}}"""
                : """{"data":{"session_id":"session-a","api_key":"fixture-heygen"}}""");
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddOpenCodeGo().AddStepFun().AddHeyGen().AddStreaikReferences(),
            additionalHttpClients: ["opencodego", "stepfun", "heygen", "heygen-assets"]);

    private static HttpResponseMessage Binary(string mime)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new(mime);
        return response;
    }
}
