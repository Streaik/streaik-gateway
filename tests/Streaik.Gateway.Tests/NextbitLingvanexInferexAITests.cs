using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.InferexAI;
using Streaik.Providers.Lingvanex;
using Streaik.Providers.Nextbit;

namespace Streaik.Gateway.Tests;

public sealed class NextbitLingvanexInferexAITests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", WebChat = "/api/chat";
    private const string Native = """{"nested":[false,0,null,{"items":[]}]}""";
    private const string InferexModels = """
        {"data":[{"id":"vendor/Model","type":"llm","context_window":32768},
        {"id":"speech","type":"tts","voices":["narrator"]},{"id":"transcribe","type":"stt","streaming":true},
        {"id":"vectors","type":"embedding"},{"id":"intent","type":"intent"}]}
        """;
    private const string Transcript = """
        {"text":"hello audio","duration":1.25,"language":"en","segments":[{"text":"hello audio","start":0,"end":1.25,"speaker":"A"}],
         "words":[{"word":"hello","start":0,"end":0.6}],"future":{"nested":[false,0,null,{"items":[]}]}}
        """;

    [Fact]
    public async Task Models_use_native_ids_auth_and_capability_types()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.nextbit256.com" => FixtureHost.Json("""[{"id":"vendor/Model","context_length":8192,"max_completion_tokens":4096}]"""),
            "api-b2b.backenster.com" => FixtureHost.Json("""
                {"err":null,"result":[{"full_code":"nl_NL","englishName":"Dutch","codeName":"Nederlands","modes":[{"name":"Translation","value":true}]},
                    {"full_code":"xx_XX","modes":[{"name":"Transcription","value":true}]}]}
                """),
            "api.inferexai.in" => FixtureHost.Json(InferexModels),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var authorized = await host.GetAsync("/v1/models", Key("nextbit"), Key("lingvanex"), Key("inferexai"));
        var models = (await Body(authorized))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal(4096, (int?)models["nextbit/vendor/Model"]!["max_tokens"]);
        Assert.Equal(8192, (int?)models["nextbit/vendor/Model"]!["context_window"]);
        Assert.Equal("translate", (string?)models["lingvanex/translate/nl_NL"]!["tags"]![0]);
        Assert.DoesNotContain("lingvanex/translate/xx_XX", models.Keys);
        Assert.Equal("language", (string?)models["inferexai/vendor/Model"]!["type"]);
        Assert.Equal("speech", (string?)models["inferexai/speech"]!["type"]);
        Assert.Equal("transcription", (string?)models["inferexai/transcribe"]!["type"]);
        Assert.Equal("embedding", (string?)models["inferexai/vectors"]!["type"]);
        Assert.DoesNotContain("inferexai/intent", models.Keys);
        var upstream = host.Requests.ToDictionary(request => request.Host);
        Assert.Equal("/b1/api/v3/getLanguages?platform=api&code=en_GB", upstream["api-b2b.backenster.com"].Path);
        Assert.Equal("fixture-lingvanex", upstream["api-b2b.backenster.com"].Headers["Authorization"]);
        Assert.Equal("Bearer fixture-inferexai", upstream["api.inferexai.in"].Headers["Authorization"]);
        Assert.Equal("Bearer fixture-nextbit", upstream["api.nextbit256.com"].Headers["Authorization"]);
    }

    [Theory]
    [InlineData("nextbit", Chat, false)]
    [InlineData("nextbit", Chat, true)]
    [InlineData("nextbit", Responses, false)]
    [InlineData("nextbit", Messages, true)]
    [InlineData("nextbit", WebChat, true)]
    [InlineData("inferexai", Chat, true)]
    [InlineData("inferexai", Responses, true)]
    [InlineData("inferexai", Messages, false)]
    [InlineData("inferexai", WebChat, true)]
    public async Task Chat_bridges_keep_native_options_and_reply_metadata(string provider, string route, bool stream)
    {
        await using var host = await Start(request => request.Path == "/v1/models" ? FixtureHost.Json(InferexModels) : FixtureHost.Reply(request));
        var request = GatewayTests.Request(route, provider + "/vendor/Model", stream);
        var native = JsonNode.Parse($$"""{"future":{{Native}},"model":"forged","stream":false,"authorization":"forged"}""")!;
        if (route == WebChat) request["providerMetadata"] = new JsonObject { [provider] = native };
        else request[provider] = native;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider), Key(provider == "nextbit" ? "inferexai" : "nextbit"), GatewayTests.AnthropicVersion);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var upstream = Assert.Single(host.Requests, sent => sent.Method == "POST");
        Assert.Equal(Chat, upstream.Path);
        Assert.Equal(provider == "nextbit" ? "api.nextbit256.com" : "api.inferexai.in", upstream.Host);
        Assert.Equal("Bearer fixture-" + provider, upstream.Headers["Authorization"]);
        Assert.False(upstream.Headers.ContainsKey("anthropic-version"));
        Assert.Equal("vendor/Model", (string?)upstream.Body!["model"]);
        Assert.Equal(stream, upstream.Stream);
        Assert.Null(upstream.Body["authorization"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), upstream.Body["future"]));
    }

    [Theory]
    [InlineData("nextbit")]
    [InlineData("inferexai")]
    public async Task Vercel_chat_replays_native_reasoning_and_tool_call_ids(string provider)
    {
        await using var host = await Start(request => request.Path == "/v1/models" ? FixtureHost.Json(InferexModels) : FixtureHost.Sse(
            """{"id":"turn","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"Need a lookup."}}]}""",
            """{"id":"turn","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_native","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""",
            "[DONE]"));
        var first = GatewayTests.Request(WebChat, $"{provider}/vendor/Model", true);
        using var response = await host.PostAsync(WebChat, first.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        var reasoning = GatewayTests.Part(wire, "reasoning-end")["providerMetadata"];
        Assert.NotNull(reasoning);
        var tool = GatewayTests.Part(wire, "tool-input-available");
        first["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "reasoning", ["text"] = "Need a lookup.", ["providerMetadata"] = reasoning.DeepClone() },
            new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "lookup", ["toolCallId"] = tool["toolCallId"]!.DeepClone(),
                ["state"] = "output-available", ["input"] = new JsonObject(), ["output"] = "found",
                ["approval"] = new JsonObject { ["id"] = "call_native", ["approved"] = true } }) });
        using var replayed = await host.PostAsync(WebChat, first.ToJsonString(), Key(provider));
        await GatewayTests.Success(replayed);
        var history = host.Requests.Last(request => request.Path == Chat).Body!["messages"]!.AsArray();
        var assistant = Assert.Single(history, message => (string?)message?["role"] == "assistant");
        Assert.Equal("Need a lookup.", (string?)assistant?["reasoning_content"]);
        Assert.Equal("call_native", (string?)assistant?["tool_calls"]?[0]?["id"]);
        Assert.Equal("call_native", (string?)Assert.Single(history, message => (string?)message?["role"] == "tool")?["tool_call_id"]);
    }

    [Fact]
    public async Task Translation_batches_responses_and_translates_only_the_latest_vercel_turn()
    {
        await using var host = await Start(request => request.Body!["data"] is JsonArray
            ? FixtureHost.Json($$"""{"err":null,"result":["een","twee"],"trace":{{Native}}}""")
            : FixtureHost.Json($$"""{"err":null,"result":"een","trace":{{Native}}}"""));
        using var responses = await host.PostAsync(Responses, $$"""
            {"model":"lingvanex/translate/nl_NL","input":[{"role":"user","content":"one"},{"role":"assistant","content":"old"},{"role":"user","content":"two"}],
             "lingvanex":{"from":"en_GB","translateMode":"alternative","enableTransliteration":false,"to":"forged","custom":{{Native}} } }
            """, Key("lingvanex"));
        var result = await GatewayTests.Success(responses);
        Assert.Contains("een\\ntwee", result);
        Assert.Contains("trace", result);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/b1/api/v3/translate", upstream.Path);
        Assert.Equal("nl_NL", (string?)upstream.Body!["to"]);
        Assert.Equal("api", (string?)upstream.Body["platform"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""["one","two"]"""), upstream.Body["data"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), upstream.Body["custom"]));
        Assert.False((bool?)upstream.Body["enableTransliteration"]);
        using var vercel = await host.PostAsync(WebChat, """
            {"model":"lingvanex/translate/nl_NL","messages":[{"id":"old","role":"user","parts":[{"type":"text","text":"ignore"}]},
             {"id":"new","role":"user","parts":[{"type":"text","text":"one"}]}]}
            """, Key("lingvanex"));
        Assert.Contains("trace", await GatewayTests.Success(vercel));
        Assert.Equal("one", (string?)host.Requests.Last().Body!["data"]);
    }

    [Fact]
    public async Task Inferex_embedding_shapes_and_sdk_metadata_are_preserved()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/embeddings", request.Path);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), request.Body!["future"]));
            return (string?)request.Body["encoding_format"] == "base64"
                ? FixtureHost.Json("""{"object":"list","model":"vectors","data":[{"object":"embedding","embedding":"AACAPw==","index":0}],"usage":{"prompt_tokens":1,"total_tokens":1}}""")
                : FixtureHost.Json($$"""{"object":"list","model":"vectors","data":[{"object":"embedding","embedding":[1],"index":0}],"usage":{"prompt_tokens":1,"total_tokens":1},"trace":{{Native}}}""");
        });
        using var sdk = await host.PostAsync("/api/embeddings", $$"""
            {"model":"inferexai/vectors","values":["one"],"providerOptions":{"inferexai":{"future":{{Native}} } } }
            """, Key("inferexai"));
        Assert.Contains("trace", await GatewayTests.Success(sdk));
        using var native = await host.PostAsync("/v1/embeddings", $$"""
            {"model":"inferexai/vectors","input":"one","encoding_format":"base64","inferexai":{"future":{{Native}} } }
            """, Key("inferexai"));
        Assert.Equal("AACAPw==", (string?)(await Body(native))["data"]![0]!["embedding"]);
    }

    [Fact]
    public async Task Inferex_binary_and_sse_speech_keep_requested_options_and_route_from_vercel_chat()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(InferexModels),
            "/v1/audio/speech" when request.Stream => FixtureHost.Sse($$"""{"type":"speech.audio.delta","audio":"AQI=","trace":{{Native}}}""",
                """{"type":"speech.audio.done","usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5},"end":true}"""),
            "/v1/audio/speech" => new() { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var binary = await host.PostAsync("/v1/audio/speech", """{"model":"inferexai/speech","input":"hello","voice":"narrator"}""", Key("inferexai"));
        Assert.True(binary.IsSuccessStatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await binary.Content.ReadAsByteArrayAsync());
        using var sse = await host.PostAsync("/v1/audio/speech", $$"""
            {"model":"inferexai/speech","input":"hello","voice":"narrator","stream_format":"sse","inferexai":{"sample_rate":16000,"future":{{Native}} } }
            """, Key("inferexai"));
        var events = await GatewayTests.Success(sse);
        Assert.Contains("AQI=", events);
        Assert.Contains("trace", events);
        Assert.Contains("speech.audio.done", events);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), host.Requests.Last().Body!["future"]));
        using var vercel = await host.PostAsync(WebChat, """
            {"model":"inferexai/speech","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],
             "providerMetadata":{"inferexai":{"voice":"narrator"}}}
            """, Key("inferexai"));
        var output = await GatewayTests.Success(vercel);
        Assert.Contains("synthesize_speech", output);
        Assert.Contains("AQID", output);
    }

    [Fact]
    public async Task Inferex_transcription_preserves_jobs_speakers_and_raw_options()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/transcriptions" => FixtureHost.Json(Transcript),
            "/v1/audio/transcriptions/jobs" => FixtureHost.Json("""{"id":"job 1","status":"queued","token":"job-reference"}"""),
            "/v1/audio/transcriptions/jobs/job%201" => FixtureHost.Json(Transcript.Insert(1, "\"status\":\"completed\",")),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var sdk = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"inferexai/transcribe","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"inferexai":{"async_job":true,"poll_interval_seconds":0.05,"language":"en","custom":{{Native}} } } }
            """, Key("inferexai"));
        var output = await Body(sdk);
        Assert.Equal("hello audio", (string?)output["text"]);
        Assert.Equal("queued", (string?)output["providerMetadata"]!["inferexai"]!["submitted"]!["status"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), output["providerMetadata"]!["inferexai"]!["result"]!["future"]));
        var sent = host.Requests.First();
        Assert.Contains("language_code", sent.RawBody);
        Assert.Contains(Native, sent.RawBody);
        Assert.DoesNotContain("poll_interval_seconds", sent.RawBody);

        using var form = TranscriptionForm();
        form.Add(new StringContent("diarized_json"), "response_format");
        form.Add(new StringContent("0.05"), "poll_interval_seconds");
        using var result = await host.PostFormAsync("/v1/audio/transcriptions", form, Key("inferexai"));
        var diarized = await Body(result);
        Assert.Equal("A", (string?)diarized["segments"]![0]!["speaker"]);
        Assert.Equal("transcript.text.segment", (string?)diarized["segments"]![0]!["type"]);
        Assert.Contains("diarize", host.Requests.Last(request => request.Method == "POST").RawBody);

        using var streamed = TranscriptionForm();
        streamed.Add(new StringContent("true"), "stream");
        using var stream = await host.PostFormAsync("/v1/audio/transcriptions", streamed, Key("inferexai"));
        var events = await GatewayTests.Success(stream);
        Assert.Contains("transcript.text.delta", events);
        Assert.Contains("transcript.text.done", events);
    }

    [Fact]
    public async Task Inferex_streaming_speech_can_consume_raw_mulaw()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/audio/speech", request.Path);
            Assert.False(request.Stream);
            Assert.False(request.Body!.AsObject().ContainsKey("stream_format"));
            Assert.Equal("hello there", (string?)request.Body["input"]);
            Assert.Equal("mulaw", (string?)request.Body["response_format"]);
            return new() { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/basic") } } };
        });
        using var response = await host.PostAsync("/api/speech/stream", """
            {"model":"inferexai/speech","voice":"narrator","outputFormat":{"type":"mulaw"},"includeRawChunks":true,
             "text":[{"type":"text","text":"hello "},{"type":"text","text":"there"}],
             "providerOptions":{"inferexai":{"stream_format":null}}}
            """, Key("inferexai"));
        var output = await GatewayTests.Success(response);
        Assert.Contains("audio/basic", output);
        Assert.Contains("AQID", output);
        Assert.Contains("finish", output);
    }

    [Fact]
    public async Task Inferex_transcription_job_deadline_stops_polling()
    {
        await using var host = await Start(request => FixtureHost.Json("""{"id":"slow","status":"processing"}"""));
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"inferexai/transcribe","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"inferexai":{"async_job":true,"poll_timeout_seconds":0.1,"poll_interval_seconds":1}}}
            """, Key("inferexai"));
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.DoesNotContain(host.Requests, request => request.Method == "GET");
    }

    [Fact]
    public async Task Inferex_websocket_sends_raw_audio_and_commit_and_preserves_native_events()
    {
        Uri? loopback = null;
        await using var host = await FixtureHost.StartAsync(configure: services => services.AddInferexAI().AddHttpClient("inferexai")
            .ConfigurePrimaryHttpMessageHandler(() => new LoopbackSocket(() => loopback!)), configureApp: app =>
        {
            app.UseWebSockets();
            app.MapGet("/v1/audio/transcriptions/stream", async (HttpContext context) =>
            {
                Assert.Equal("transcribe", context.Request.Query["model"].ToString());
                Assert.Equal("pcm_s16le", context.Request.Query["encoding"].ToString());
                Assert.Equal("8000", context.Request.Query["sample_rate"].ToString());
                Assert.Equal(Native, context.Request.Query["future"].ToString());
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var ct = context.RequestAborted;
                var buffer = new byte[1024];
                var audio = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                Assert.Equal(WebSocketMessageType.Binary, audio.MessageType);
                Assert.Equal(new byte[] { 1, 2 }, buffer[..audio.Count]);
                var commit = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                Assert.Equal(WebSocketMessageType.Text, commit.MessageType);
                Assert.Equal("""{"type":"input_audio_buffer.commit"}""", Encoding.UTF8.GetString(buffer, 0, commit.Count));
                await Send("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item","delta":"hello"}""");
                await Send("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"item","transcript":"hello","start":0,"end":1}""");
                await Send($$"""{"type":"transcription_session.done","usage":{"duration":1},"future":{{Native}}}""");
                ValueTask Send(string json) => socket.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, true, ct);
            });
        });
        loopback = host.Client.BaseAddress;
        using var response = await host.PostAsync("/api/transcriptions/stream", $$"""
            {"model":"inferexai/transcribe","audio":"AQI=","inputAudioFormat":{"type":"pcm","rate":8000},"includeRawChunks":true,
             "providerOptions":{"inferexai":{"future":{{Native}},"encoding":"forged","model":"forged","api_key":"forged"} } }
            """, Key("inferexai"));
        var frames = (await GatewayTests.Success(response)).Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        Assert.Equal("finish", (string?)frames[^1]["type"]);
        Assert.Equal("hello", (string?)frames[^1]["text"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), frames[^1]["providerMetadata"]!["inferexai"]!["events"]![2]!["future"]));
        Assert.Contains(frames, part => (string?)part["type"] == "raw");
    }

    [Fact]
    public async Task Native_error_envelopes_do_not_leak_the_key()
    {
        await using var host = await Start(request => request.Path == "/v1/models" ? FixtureHost.Json(InferexModels)
            : FixtureHost.Json("""{"error":{"message":"token fixture-inferexai is invalid"}}"""));
        using var response = await host.PostAsync(Chat, """
            {"model":"inferexai/vendor/Model","messages":[{"role":"user","content":"hello"}]}
            """, Key("inferexai"));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("fixture-inferexai", await response.Content.ReadAsStringAsync());
    }

    private sealed class LoopbackSocket(Func<Uri> address) : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("api.inferexai.in", uri.Host);
            Assert.Equal("Bearer fixture-inferexai", request.Headers.Authorization?.ToString());
            Assert.DoesNotContain("api_key", uri.Query);
            request.RequestUri = new UriBuilder(new Uri(address(), uri.PathAndQuery)) { Scheme = "ws" }.Uri;
            return base.SendAsync(request, ct);
        }
    }

    private static MultipartFormDataContent TranscriptionForm()
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent("inferexai/transcribe"), "model");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "test.wav");
        return form;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddNextbit().AddLingvanex().AddInferexAI(),
            additionalHttpClients: ["nextbit", "lingvanex", "inferexai"]);

    private static (string, string) Key(string name) => ($"x-{name}-key", $"fixture-{name}");

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
