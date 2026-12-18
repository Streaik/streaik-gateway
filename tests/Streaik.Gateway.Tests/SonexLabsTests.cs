using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class SonexLabsTests
{
    private static readonly (string, string) Key = ("X-SonexLabs-Key", "vsk_fixture_one");
    private static readonly (string, string) Idempotency = ("Idempotency-Key", "same-recording");

    [Fact]
    public async Task Discovery_keeps_voices_scoped_to_the_supplied_key()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.sonexlabs.com", request.Host);
            Assert.DoesNotContain(request.Headers.Keys, name => name.Equals(Key.Item1, StringComparison.OrdinalIgnoreCase));
            return request.Path switch
            {
                "/v1/models" => FixtureHost.Json("""{"data":[{"id":"vyas","owned_by":"sonexlabs","context_window":16384}]}"""),
                "/v1/voices" when request.Headers["Authorization"] == "Bearer vsk_fixture_one" =>
                    FixtureHost.Json("""[{"id":"tenant-one","name":"Private A","type":"custom"}]"""),
                "/v1/voices" when request.Headers["Authorization"] == "Bearer vsk_fixture_two" =>
                    FixtureHost.Json("""[{"id":"tenant-two","name":"Private B","type":"custom"}]"""),
                _ => throw new InvalidOperationException(request.Path)
            };
        }, configureHost: b => b.Services.AddSonexLabs(), additionalHttpClients: ["sonexlabs"]);
        using var first = await host.GetAsync("/v1/models", Key);
        var catalog = await GatewayTests.Success(first);
        Assert.Contains("sonexlabs/panini/tenant-one", catalog);
        Assert.Contains("sonexlabs/valmiki", catalog);
        var vyas = Assert.Single(JsonNode.Parse(catalog)!["data"]!.AsArray(), row => (string?)row?["id"] == "sonexlabs/vyas");
        Assert.Equal(16384, (int?)vyas!["context_window"]);
        Assert.Equal("language", (string?)vyas["type"]);
        using var second = await host.GetAsync("/v1/models", (Key.Item1, "vsk_fixture_two"));
        var other = await GatewayTests.Success(second);
        Assert.Contains("sonexlabs/panini/tenant-two", other);
        Assert.DoesNotContain("tenant-one", other);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Vyas_receives_text_and_tool_history_without_losing_native_extensions(bool stream)
    {
        var fixture = """{"id":"chat-id","object":"chat.completion","model":"vyas","created":1,"choices":[{"index":0,"message":{"role":"assistant","content":"Yes"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":1,"total_tokens":11},"native":{"keep":true}}""";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("Bearer vsk_fixture_one", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey("Idempotency-Key"));
            Assert.Equal("vyas", (string?)request.Body!["model"]);
            Assert.Equal("Check it", (string?)request.Body["messages"]![0]!["content"]);
            Assert.Equal("lookup-id", (string?)request.Body["messages"]![1]!["tool_calls"]![0]!["id"]);
            Assert.Equal("lookup-id", (string?)request.Body["messages"]![2]!["tool_call_id"]);
            Assert.True((bool?)request.Body["future"]!["native"]);
            return stream ? new(HttpStatusCode.OK) { Content = new StringContent(
                $"data: {fixture.Replace("chat.completion", "chat.completion.chunk").Replace("\"message\"", "\"delta\"")}\n\ndata: [DONE]\n\n", System.Text.Encoding.UTF8, "text/event-stream") }
                : FixtureHost.Json(fixture);
        }, configureHost: b => b.Services.AddSonexLabs(), additionalHttpClients: ["sonexlabs"]);
        var body = JsonNode.Parse("""
            {"model":"sonexlabs/vyas","messages":[{"role":"user","content":[{"type":"text","text":"Check "},{"type":"text","text":"it"}]},
             {"role":"assistant","content":null,"tool_calls":[{"id":"lookup-id","type":"function","function":{"name":"lookup","arguments":"{}"}}]},
             {"role":"tool","tool_call_id":"lookup-id","content":"ok"}],"sonexlabs":{"future":{"native":true}}}
            """)!;
        body["stream"] = stream;
        if (stream) body["stream_options"] = JsonNode.Parse("""{"include_usage":true}""");
        using var response = await host.PostAsync("/v1/chat/completions", body.ToJsonString(), Key, Idempotency);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"native\":{\"keep\":true}", wire);
        Assert.Contains("\"total_tokens\":11", wire);
    }

    [Fact]
    public async Task Panini_preserves_binary_wav_and_distinguishes_stream_authorization_from_billing()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var streamed = request.Path == "/v1/speech/stream";
            Assert.Equal(streamed ? "/v1/speech/stream" : "/v1/speech", request.Path);
            Assert.Equal("Hello", (string?)request.Body!["text"]);
            Assert.Equal("v_chosen", (string?)request.Body["voice_id"]);
            Assert.Null(request.Body["model"]);
            Assert.Equal(streamed, request.Headers.ContainsKey("Idempotency-Key"));
            if (streamed) Assert.Equal(16000, (int?)request.Body["sample_rate"]);
            var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("RIFFtest"u8.ToArray()) };
            result.Content.Headers.ContentType = new("audio/wav");
            result.Headers.Add("X-Chars-Billed", "5");
            result.Headers.Add("X-Request-Id", "synth-id");
            result.Headers.Add("X-Voice-Fallback", "true");
            return result;
        }, configureHost: b => b.Services.AddSonexLabs(), additionalHttpClients: ["sonexlabs"]);
        using var native = await host.PostAsync("/v1/audio/speech", """{"model":"sonexlabs/panini/v_chosen","input":"Hello"}""", Key, Idempotency);
        Assert.Equal("RIFFtest", await GatewayTests.Success(native));
        Assert.Equal("synth-id", Assert.Single(native.Headers.GetValues("X-Request-Id")));
        using var stream = await host.PostAsync("/api/speech/stream", """{"model":"sonexlabs/panini","voice":"v_chosen","text":[{"text":"Hello"}],"outputFormat":{"type":"mp3","rate":16000}}""", Key, Idempotency);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("UklGRnRlc3Q=", wire);
        Assert.Contains("\"audioFormat\":{\"type\":\"wav\"}", wire);
        Assert.Contains("\"chars_billed_is_authorized\":true", wire);
        Assert.Contains("X-Voice-Fallback", wire);
        using var chat = await host.PostAsync("/api/chat", """{"model":"sonexlabs/panini/v_chosen","messages":[{"role":"user","parts":[{"type":"text","text":"Hello"}]}]}""", Key);
        var media = await GatewayTests.Success(chat);
        Assert.Contains("\"providerExecuted\":true", media);
        Assert.Contains("\"streaikHosted\":true", media);
        Assert.Contains("\"mimeType\":\"audio/wav\"", media);
    }

    [Fact]
    public async Task Valmiki_sends_only_audio_and_preserves_no_speech_and_zero_charge()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/transcribe", request.Path);
            Assert.Equal("same-recording", request.Headers["Idempotency-Key"]);
            Assert.Contains("name=file", request.RawBody);
            Assert.Contains("audio/wav", request.RawBody);
            Assert.DoesNotContain("name=language", request.RawBody);
            return FixtureHost.Json("""{"text":"","duration_seconds":2.5,"model":"valmiki","request_id":"original-id","seconds_billed":0,"future":true}""");
        }, configureHost: b => b.Services.AddSonexLabs(), additionalHttpClients: ["sonexlabs"]);
        using var batch = await host.PostAsync("/api/transcriptions", """{"model":"sonexlabs/valmiki","audio":"QUJD","mediaType":"audio/wav","providerOptions":{"sonexlabs":{"language":"hi"}}}""", Key, Idempotency);
        var data = JsonNode.Parse(await GatewayTests.Success(batch))!;
        Assert.Equal("", (string?)data["text"]);
        Assert.Equal(2.5, (double?)data["durationInSeconds"]);
        Assert.Equal(0, (int?)data["providerMetadata"]!["sonexlabs"]!["seconds_billed"]);
        Assert.Null(data["language"]);

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent("ABC"u8.ToArray()) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        form.Add(new StringContent("sonexlabs/valmiki"), "model");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Key, Idempotency);
        Assert.Contains("\"request_id\":\"original-id\"", await GatewayTests.Success(native));
    }

    [Fact]
    public async Task Vercel_history_does_not_send_completed_media_as_an_executable_tool()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Sse("""
            {"id":"vyas-1","object":"chat.completion.chunk","created":1,"model":"vyas","choices":[{"index":0,"delta":{"content":"Done"},"finish_reason":"stop"}]}
            """, "[DONE]"), configureHost: b => b.Services.AddSonexLabs(), additionalHttpClients: ["sonexlabs"]);
        using var chat = await host.PostAsync("/api/chat", """
            {"model":"sonexlabs/vyas","messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"Hello"}]},
            {"id":"a1","role":"assistant","parts":[{"type":"dynamic-tool","toolCallId":"media_1","toolName":"synthesize_speech",
             "providerExecuted":true,"state":"output-available","input":{"text":"Hello"},"toolMetadata":{"streaikHosted":true},
             "output":{"content":[{"type":"audio","mimeType":"audio/wav","data":"UklGRnRlc3Q="}],"_meta":{"sonexlabs":{"headers":{"X-Request-Id":"receipt"}}}}}]},
            {"id":"u2","role":"user","parts":[{"type":"text","text":"Continue"}]}]}
            """, Key);
        Assert.Contains("Done", await GatewayTests.Success(chat));
        var request = Assert.Single(host.Requests);
        Assert.Equal("/v1/chat/completions", request.Path);
        Assert.DoesNotContain("media_1", request.RawBody);
        Assert.DoesNotContain("audio/wav", request.RawBody);
        Assert.Contains(request.Body!["messages"]!.AsArray(), message => (string?)message?["role"] == "user"
            && ((string?)message["content"])?.Contains("Continue", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Rate_limit_preserves_retry_after_without_retrying()
    {
        await using var host = await FixtureHost.StartAsync(_ =>
        {
            var response = FixtureHost.Json("""{"error":"rate_limit_exceeded","message":"Limit exceeded"}""", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(4));
            return response;
        }, configureHost: b => b.Services.AddSonexLabs(), additionalHttpClients: ["sonexlabs"]);
        using var hit = await host.PostAsync("/api/speech", """{"model":"sonexlabs/panini","text":"Hello"}""", Key);
        Assert.Equal(HttpStatusCode.TooManyRequests, hit.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(4), hit.Headers.RetryAfter?.Delta);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("done")]
    [InlineData("error")]
    [InlineData("unauthorized")]
    [InlineData("balance")]
    public async Task Valmiki_websocket_preserves_the_native_lifecycle(string ending)
    {
        Uri? loopback = null;
        var audio = Enumerable.Range(0, 3400).Select(i => (byte)i).ToArray();
        await using var host = await FixtureHost.StartAsync(
            configure: services => services.AddSonexLabs().AddHttpClient("sonexlabs").ConfigurePrimaryHttpMessageHandler(() => new LoopbackSocket(() => loopback!)),
            configureApp: app =>
            {
                app.UseWebSockets();
                app.MapGet("/v1/transcribe/stream", async (HttpContext context) =>
                {
                    if (ending == "balance") { context.Response.StatusCode = 402; return; }
                    using var socket = await context.WebSockets.AcceptWebSocketAsync();
                    var ct = context.RequestAborted;
                    if (ending == "unauthorized")
                    {
                        await socket.CloseOutputAsync((WebSocketCloseStatus)4401, "Invalid key", ct);
                        return;
                    }
                    await Send("""{"type":"ready","model":"valmiki","sample_rate":16000}""");
                    var buffer = new byte[4096];
                    var first = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                    Assert.Equal(WebSocketMessageType.Binary, first.MessageType);
                    Assert.Equal(audio[..3200], buffer[..first.Count]);
                    await Send("""{"type":"partial","text":"Hel"}""");
                    var second = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                    Assert.Equal(WebSocketMessageType.Binary, second.MessageType);
                    Assert.Equal(audio[3200..], buffer[..second.Count]);
                    var end = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                    Assert.Equal(WebSocketMessageType.Text, end.MessageType);
                    Assert.Equal("""{"type":"end"}""", Encoding.UTF8.GetString(buffer, 0, end.Count));
                    if (ending == "error") await Send("""{"type":"error","message":"Transcription busy"}""");
                    else
                    {
                        await Send("""{"type":"final","text":"Hello"}""");
                        await Send("""{"type":"done","request_id":"ws-session","seconds_billed":1}""");
                    }

                    ValueTask Send(string value) => socket.SendAsync(Encoding.UTF8.GetBytes(value).AsMemory(), WebSocketMessageType.Text, true, ct);
                });
            });
        loopback = host.Client.BaseAddress;
        using var response = await host.PostAsync("/api/transcriptions/stream", $$"""
            {"model":"sonexlabs/valmiki","audio":"{{Convert.ToBase64String(audio)}}","inputAudioFormat":{"type":"pcm16","rate":16000},"includeRawChunks":true}
            """, Key);
        if (ending == "unauthorized") { Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode); return; }
        if (ending == "balance") { Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode); return; }
        var parts = (await GatewayTests.Success(response)).Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToArray();
        Assert.Equal("stream-start", (string?)parts[0]["type"]);
        Assert.Contains(parts, part => (string?)part["type"] == "transcript-partial" && (string?)part["text"] == "Hel");
        Assert.Contains(parts, part => (string?)part["type"] == "raw" && (string?)part["rawValue"]?["type"] == "ready");
        if (ending == "error")
        {
            Assert.Equal("error", (string?)parts[^1]["type"]);
            Assert.DoesNotContain(parts, part => (string?)part["type"] == "finish");
        }
        else
        {
            Assert.Equal("finish", (string?)parts[^1]["type"]);
            Assert.Equal("Hello", (string?)parts[^1]["text"]);
            Assert.Equal("ws-session", (string?)parts[^1]["providerMetadata"]?["sonexlabs"]?["request_id"]);
        }
    }

    private sealed class LoopbackSocket(Func<Uri> address) : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.sonexlabs.com", request.RequestUri!.Host);
            Assert.Empty(request.RequestUri.Query);
            Assert.Equal("Bearer vsk_fixture_one", request.Headers.Authorization?.ToString());
            request.RequestUri = new UriBuilder(new Uri(address(), request.RequestUri.AbsolutePath)) { Scheme = "ws" }.Uri;
            return base.SendAsync(request, ct);
        }
    }
}
