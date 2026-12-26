using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Telemetry;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class ZetaLynxTtsTests
{
    private static readonly (string, string) ZetaKey = ("X-zeta-Key", "zeta-fixture");
    private static readonly (string, string) LynxKey = ("X-lynxtts-Key", "lynx-fixture");
    private const string Projects = """
        [{"id":"story","name":"Story","archived":false,"settings":{"voiceId":"default","speed":1.25,"outputFormat":"wav","customInstruction":"Read gently"},"paragraphs":[{"text":"private draft"}]},
         {"id":"old","name":"Old","archived":true}]
        """;
    private const string Usage = """{"prompt_tokens":8,"completion_tokens":2,"total_tokens":10,"cost":0.004213,"cost_details":{"currency":"EUR","vat_included":false,"estimate":true}}""";

    [Fact]
    public async Task Discovery_uses_key_scoped_zeta_models_and_all_public_lynx_voices()
    {
        await using var host = await Start(request => request switch
        {
            { Path: "/models.json" } => FixtureHost.Json("""
                {"data":[{"name":"Vision Model","pinned_id":"vision-ready","latest_id":"vision-latest","legacy_ids":["old-vision"],"context_length":65536,"status":"active","endpoints":["/v1/chat/completions"]},
                 {"name":"Public Only","pinned_id":"not-entitled","endpoints":["/v1/chat/completions"]},
                 {"name":"Reranker","endpoints":["/rerank"]},{"name":"Whisper","endpoints":["/v1/audio/transcriptions"]}]}
                """),
            { Path: "/v1/models" } => FixtureHost.Json("""
                {"data":[{"id":"vision-ready","max_output_tokens":4096},{"id":"old-vision","capabilities":["vision"]},
                 {"id":"partner/multimodal","display_name":"Partner","capabilities":["vision","embeddings"]},
                 {"id":"retired","capabilities":["tools"],"status":"deprecated"}]}
                """),
            { Path: "/api/v1/projects" } => FixtureHost.Json(Projects),
            { Path: "/api/v1/voices?schemaVersion=2" } => FixtureHost.Json("""
                [{"id":"voice-1","name":"Voice One","gender":"Unspecified","description":"Clear"},{"id":"default","name":"Default","gender":"Female"}]
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", ZetaKey, LynxKey);
        var wire = await GatewayTests.Success(response);
        var models = JsonNode.Parse(wire)!["data"]!.AsArray();
        var entries = models.Select(model => ((string?)model!["id"], (string?)model["type"])).ToArray();
        Assert.Contains(("zeta/vision-ready", "language"), entries);
        Assert.Contains(("zeta/partner/multimodal", "language"), entries);
        Assert.Contains(("zeta/partner/multimodal", "embedding"), entries);
        Assert.Contains(("zeta/qwen3-reranker-0.6b", "reranking"), entries);
        Assert.Contains(("zeta/whisper-large-v3", "transcription"), entries);
        Assert.Contains(("lynxtts/story", "speech"), entries);
        Assert.Contains(("lynxtts/story/voice-1", "speech"), entries);
        Assert.Contains(("lynxtts/story/default", "speech"), entries);
        Assert.DoesNotContain("private draft", wire);
        Assert.DoesNotContain(entries, row => row.Item1 is "zeta/old-vision" or "zeta/not-entitled" or "zeta/retired" or "lynxtts/old");
        Assert.All(host.Requests.Where(r => r.Path == "/models.json" || r.Path.Contains("schemaVersion")),
            request => Assert.False(request.Headers.ContainsKey("Authorization")));
        Assert.Equal("Bearer zeta-fixture", Assert.Single(host.Requests, r => r.Path == "/v1/models").Headers["Authorization"]);
        Assert.Equal("Bearer lynx-fixture", Assert.Single(host.Requests, r => r.Path.EndsWith("/projects")).Headers["Authorization"]);
    }

    [Fact]
    public async Task Zeta_chat_preserves_native_extensions_eur_header_fallback_and_stream_usage()
    {
        var rows = new Writer();
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("Bearer zeta-fixture", request.Headers["Authorization"]);
            if (request.Stream) return FixtureHost.Sse("""
                {"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"partner","choices":[{"index":0,"delta":{"content":"Hello"},"finish_reason":"stop"}]}
                """, $$"""{"id":"chat-1","object":"chat.completion.chunk","created":1,"model":"partner","choices":[],"usage":{{Usage}} }""", "[DONE]");
            var reply = FixtureHost.Json("""
                {"id":"chat-2","object":"chat.completion","created":1,"model":"partner","choices":[{"index":0,"message":{"role":"assistant","content":"Hello","reasoning_content":"Native reasoning"},"finish_reason":"stop"}]}
                """);
            reply.Headers.Add("X-Zeta-Kosten", "0.0000");
            reply.Headers.Add("X-Zeta-Watermark", "external");
            return reply;
        }, rows);
        using var native = await host.PostAsync("/v1/chat/completions", """
            {"model":"zeta/partner","messages":[{"role":"user","content":"Hi"}],"reasoning_effort":"low"}
            """, ZetaKey);
        var body = await Body(native);
        Assert.Equal("Native reasoning", (string?)body["choices"]![0]!["message"]!["reasoning_content"]);
        Assert.Null(body["metadata"]?["gateway"]?["cost"]);
        Assert.Equal(0m, (decimal?)body["metadata"]?["zeta"]?["cost"]);
        Assert.Equal("EUR", (string?)body["metadata"]?["zeta"]?["cost_details"]?["currency"]);
        Assert.Equal(0m, (await rows.Next()).Usage.GetProperty("cost_eur").GetDecimal());

        using var stream = await host.PostAsync("/v1/chat/completions", """
            {"model":"zeta/partner","messages":[{"role":"user","content":"Hi"}],"stream":true,"stream_options":{"include_usage":true}}
            """, ZetaKey);
        Assert.Contains("\"cost\":0.004213", await GatewayTests.Success(stream));
        var use = await rows.Next();
        Assert.Equal(0.004213m, use.Usage.GetProperty("cost_eur").GetDecimal());
        Assert.Equal(8, use.InputTokens);
        Assert.Null(use.Cost);

        using var compat = await host.PostAsync("/api/chat", """
            {"model":"zeta/partner","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}
            """, ZetaKey);
        Assert.Contains("\"currency\":\"EUR\"", await GatewayTests.Success(compat));
        Assert.Equal(0.004213m, (await rows.Next()).Usage.GetProperty("cost_eur").GetDecimal());

        using var messages = await host.PostAsync("/v1/messages", """
            {"model":"zeta/partner","max_tokens":40,"messages":[{"role":"user","content":"Hi"}],"stream":true}
            """, ZetaKey);
        Assert.Contains("\"currency\":\"EUR\"", await GatewayTests.Success(messages));
        Assert.Equal(0.004213m, (await rows.Next()).Usage.GetProperty("cost_eur").GetDecimal());

        using var responses = await host.PostAsync("/v1/responses", """
            {"model":"zeta/partner","input":"Hi","stream":true}
            """, ZetaKey);
        Assert.Contains("\"currency\":\"EUR\"", await GatewayTests.Success(responses));
        Assert.Equal(0.004213m, (await rows.Next()).Usage.GetProperty("cost_eur").GetDecimal());

        Assert.All(host.Requests.Where(request => request.Stream), request =>
            Assert.True((bool?)request.Body?["stream_options"]?["include_usage"]));
    }

    [Fact]
    public async Task Zeta_media_uses_native_routes_and_only_maps_consistent_reranking_scores()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/embeddings" => FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.25,0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2}}"""),
            "/rerank" when (string?)request.Body!["vraag"] == "bad" => FixtureHost.Json("""{"scores":[0.4,0.8,0.2],"volgorde":[2,0,1]}"""),
            "/rerank" => FixtureHost.Json("""{"scores":[0.1,0.9],"volgorde":[1,0]}"""),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"Hallo"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var embedding = await host.PostAsync("/api/embeddings", """{"model":"zeta/qwen3-embedding-0.6b","values":["Hi"]}""", ZetaKey);
        Assert.Equal(0.25, (double?)((await Body(embedding))["embeddings"]?[0]?[0]));
        using var ranking = await host.PostAsync("/api/rerank", """
            {"model":"zeta/qwen3-reranker-0.6b","query":"good","topN":2,"documents":{"type":"text","values":["a","b"]}}
            """, ZetaKey);
        var ranked = (await Body(ranking))["ranking"]!.AsArray();
        Assert.Equal(1, (int?)ranked[0]!["index"]);
        Assert.Equal(0.9f, (float?)ranked[0]!["relevanceScore"]);
        var native = Assert.Single(host.Requests, request => request.Path == "/rerank").Body!;
        Assert.Equal(2, (int?)native["top"]);
        Assert.Equal("b", (string?)native["documenten"]?[1]);
        Assert.Null(native["model"]);
        using var malformed = await host.PostAsync("/api/rerank", """
            {"model":"zeta/qwen3-reranker-0.6b","query":"bad","documents":{"type":"text","values":["a","b","c"]}}
            """, ZetaKey);
        Assert.False(malformed.IsSuccessStatusCode);

        using var form = new MultipartFormDataContent { { new StringContent("zeta/whisper-large-v3"), "model" }, { new StringContent("nl"), "language" } };
        form.Add(Audio("audio/wav"), "file", "clip.wav");
        using var transcription = await host.PostFormAsync("/v1/audio/transcriptions", form, ZetaKey);
        Assert.Equal("Hallo", (string?)(await Body(transcription))["text"]);
        Assert.Contains("clip.wav", Assert.Single(host.Requests, request => request.Path == "/v1/audio/transcriptions").RawBody);

        using var chat = await host.PostAsync("/api/chat", """
            {"model":"zeta/whisper-large-v3","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, ZetaKey);
        var wire = await GatewayTests.Success(chat);
        Assert.Contains("Hallo", wire);
        Assert.Contains("transcribe_audio", wire);
        Assert.DoesNotContain(host.Requests, request => request.Path == "/v1/usage");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lynx_retries_same_submission_and_downloads_only_authenticated_final_audio(bool replayed)
    {
        var rows = new Writer();
        var submissions = 0;
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/projects" => FixtureHost.Json(Projects),
            "/api/v1/projects/story/generate" when Interlocked.Increment(ref submissions) == 1 => RetryOnce(),
            "/api/v1/projects/story/generate" => FixtureHost.Json($$"""
                {"jobId":"job","status":"queued","requiredCredits":5,"remainingCredits":99,"replayed":{{(replayed ? "true" : "false")}} }
                """, HttpStatusCode.Accepted),
            "/api/v1/jobs/job" when Interlocked.Increment(ref polls) == 1 => FixtureHost.Json("""{"id":"output","status":"processing"}"""),
            "/api/v1/jobs/job" => FixtureHost.Json("""
                {"id":"output","status":"completed","audioUrl":"https://untrusted.invalid/private?token=hidden","requiredCredits":5,"duration":2.75}
                """),
            "/api/v1/outputs/output/download" => new(HttpStatusCode.OK) { Content = Audio("audio/wav") },
            _ => throw new InvalidOperationException(request.Path)
        }, rows);
        using var response = await host.PostAsync("/api/speech", """
            {"model":"lynxtts/story/voice-1","text":"Welcome","providerOptions":{"lynxtts":{"pauseAfterMs":200}}}
            """, LynxKey, ("Idempotency-Key", "fixture_key_0123456789"));
        var wire = await GatewayTests.Success(response);
        var body = JsonNode.Parse(wire)!;
        Assert.Contains("AQID", wire);
        Assert.DoesNotContain("remainingCredits", wire);
        Assert.DoesNotContain("replayed", wire);
        Assert.DoesNotContain("untrusted", wire);
        Assert.DoesNotContain("private draft", wire);
        Assert.Equal(5, (int?)body["providerMetadata"]?["lynxtts"]?["usage"]?["required_credits"]);
        Assert.Null(body["providerMetadata"]?["gateway"]?["cost"]);
        var requests = host.Requests.Where(request => request.Method == "POST").ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Equal(requests[0].RawBody, requests[1].RawBody);
        var sent = requests[0].Body!;
        Assert.Equal("fixture_key_0123456789", (string?)sent["idempotencyKey"]);
        Assert.Equal("voice-1", (string?)sent["paragraphs"]?[0]?["voiceId"]);
        Assert.Equal(1.25, (double?)sent["paragraphs"]?[0]?["speed"]);
        Assert.Equal(200, (int?)sent["paragraphs"]?[0]?["pauseAfterMs"]);
        Assert.Equal("wav", (string?)sent["outputFormat"]);
        Assert.All(host.Requests, request => Assert.Equal("Bearer lynx-fixture", request.Headers["Authorization"]));
        Assert.Equal(2, polls);
        var usage = await rows.Next();
        Assert.Null(usage.Cost);
        Assert.Equal(2.75, usage.Usage.GetProperty("audio_seconds").GetDouble());
        if (replayed) Assert.True(!usage.Usage.TryGetProperty("credits_consumed", out var credits) || credits.ValueKind == System.Text.Json.JsonValueKind.Null);
        else Assert.Equal(5, usage.Usage.GetProperty("credits_consumed").GetInt32());
    }

    [Fact]
    public async Task Lynx_terminal_failure_never_downloads_and_streaming_never_submits()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/projects" => FixtureHost.Json(Projects),
            "/api/v1/projects/story/generate" => FixtureHost.Json("""{"jobId":"job","status":"queued"}""", HttpStatusCode.Accepted),
            "/api/v1/jobs/job" => FixtureHost.Json("""{"id":"out","status":"unavailable","terminalReason":"queue_timeout","creditsRestored":true}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var rejected = await host.PostAsync("/v1/audio/speech", """{"model":"lynxtts/story","input":"text","stream_format":"sse"}""", LynxKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Empty(host.Requests);
        using var failed = await host.PostAsync("/v1/audio/speech", """{"model":"lynxtts/story","input":"text"}""", LynxKey);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.DoesNotContain(host.Requests, r => r.Path.Contains("/outputs/") || r.Path.Contains("/cancel"));
    }

    [Fact]
    public async Task Lynx_chat_returns_final_audio_without_job_state()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/projects" => FixtureHost.Json(Projects),
            "/api/v1/projects/story/generate" => FixtureHost.Json("""{"jobId":"private-job","status":"completed"}""", HttpStatusCode.Accepted),
            "/api/v1/jobs/private-job" => FixtureHost.Json("""{"id":"private-output","status":"completed","audioUrl":"https://untrusted.invalid/private"}"""),
            "/api/v1/outputs/private-output/download" => new(HttpStatusCode.OK) { Content = Audio("audio/wav") },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var chat = await host.PostAsync("/api/chat", """
            {"model":"lynxtts/story","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Welcome"}]}]}
            """, LynxKey);
        var wire = await GatewayTests.Success(chat);
        Assert.Contains("synthesize_speech", wire);
        Assert.Contains("AQID", wire);
        Assert.DoesNotContain("private-job", wire);
        Assert.DoesNotContain("private-output", wire);
        Assert.DoesNotContain("untrusted", wire);
    }

    private static ByteArrayContent Audio(string type)
    {
        var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new(type);
        return content;
    }

    private static HttpResponseMessage RetryOnce()
    {
        var response = FixtureHost.Json("""{"error":{"code":"service_busy","message":"Try later"}}""", HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter = new(TimeSpan.Zero);
        return response;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, Writer? writer = null)
        => FixtureHost.StartAsync(reply, configure: services =>
        {
            services.AddZeta().AddLynxTts();
            if (writer is null) return;
            services.AddSingleton<IUsageWriter>(writer);
            services.AddSingleton<IUsageUserIdResolver, Subject>();
            services.AddSingleton<UsageRecorder>();
        }, additionalHttpClients: ["zeta", "lynxtts"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private sealed class Subject : IUsageUserIdResolver
    {
        public string Resolve(ClaimsPrincipal? principal) => "fixture-subject";
    }

    private sealed class Writer : IUsageWriter
    {
        private readonly Channel<UsageRecord> rows = Channel.CreateUnbounded<UsageRecord>();
        public Task WriteAsync(UsageRecord record, CancellationToken cancellationToken)
        {
            rows.Writer.TryWrite(record);
            return Task.CompletedTask;
        }
        public Task<UsageRecord> Next() => rows.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }
}
