using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class SimularSoniloWaveTests
{
    private static readonly (string, string) Sai = ("X-Simular-Key", "sai-fixture"), Sonilo = ("X-Sonilo-Key", "sonilo-fixture"),
        Wave = ("X-WaveTranscribe-Key", "wave-fixture");
    private const string Models = """
        {"data":[{"id":"glm","name":"GLM","endpoints":["/v1/chat/completions","/v1/responses","/v1/messages"],
          "context_length":1000000,"max_output_tokens":128000,"pricing":{"currency":"USD","unit":"1M tokens","input":"1.26","cached_input":"0.234","output":"3.96"}}]}
        """;
    private const string Chat = """{"model":"sonilo/glm","messages":[{"role":"user","content":"hello"}],"max_tokens":1024}""";
    private const string Music = """{"model":"sonilo/text-to-music","input":"instrumental","sonilo":{"duration":10}}""";
    private const string Image = """{"model":"sonilo/seedream-5.5","prompt":"snow","size":"2048x2048"}""";
    private const string Pending = """{"id":"job","status":"pending","resultData":null}""";
    private const string Session = """{"type":"data-session","data":{"sessionId":"cs_1"}}""";
    private const string Turn = """{"type":"data-turn","data":{"turnId":"turn_1"}}""";
    private const string Done = """
        {"machineId":"m_1","sessionId":"cs_1","turnId":"turn_1","status":"succeeded","output":{"count":7},
         "usage":{"inputTokens":10,"outputTokens":3,"cacheReadTokens":4,"modelCalls":2,"costUsd":0.01},"evidence":[{"passed":true}]}
        """;
    private sealed class Clock : TimeProvider
    {
        public readonly List<TimeSpan> Delays = [];
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> handler, Clock? clock = null)
        => StartAsync(handler, configure: services =>
        {
            services.AddSimular().AddSonilo().AddWaveTranscribe().AddStreaikReferences();
            services.AddSingleton<TimeProvider>(clock ?? new Clock());
        }, additionalHttpClients: ["simular", "sonilo", "sonilo-assets", "wavetranscribe"]);

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    [Fact]
    public async Task Discovery_requires_credentials_and_lists_machines_not_backing_models()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/agents/machines" when r.Headers["Authorization"] == "Bearer sai-fixture" => Json("""{"machines":[{"machineId":"m_1","name":"Desk"},{"machineId":"free-x","online":false}]}"""),
            "/v1/models" when r.Headers["Authorization"] == "Bearer sonilo-fixture" => Json(Models),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var unkeyed = await host.GetAsync("/v1/models");
        await GatewayTests.Success(unkeyed);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Sai, Sonilo, Wave);
        var rows = (await Read(response))["data"]!.AsArray().ToDictionary(x => (string)x!["id"]!);
        Assert.Equal("Desk", (string?)rows["simular/m_1"]!["name"]);
        Assert.Equal("agent", (string?)rows["simular/free-x"]!["tags"]![0]);
        Assert.DoesNotContain("simular/auto", rows.Keys);
        Assert.Equal(128000, (int?)rows["sonilo/glm"]!["max_tokens"]);
        var price = rows["sonilo/glm"]!["pricing"]!;
        Assert.Equal(0.00000126m, decimal.Parse(price["input"]!.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture));
        Assert.NotNull(price["input_cache_read"]);
        Assert.Null(price["currency"]);
        Assert.Equal("speech", (string?)rows["sonilo/text-to-music"]!["type"]);
        Assert.Equal("transcription", (string?)rows["wavetranscribe/wave-transcribe-1"]!["type"]);
    }

    [Fact]
    public async Task Sai_uses_fresh_explicit_session_and_waits_for_checked_output()
    {
        var clock = new Clock();
        await using var host = await Start(r => r.Path switch
        {
            "/v1/agents/new-session" => Json("""{"sessionId":"cs_1"}"""),
            "/v1/agents/message" => Sse(Session, Turn, """{"type":"data-progress","data":{"text":"Reading"}}""",
                """{"type":"text-delta","id":"a","delta":"draft"}""", """{"type":"data-turn-result","data":{"turnId":"turn_1","status":"finalizing"}}""",
                """{"type":"finish","finishReason":"stop"}""", "[DONE]"),
            "/v1/agents/turns/turn_1" => Json(Done),
            _ => throw new InvalidOperationException(r.Path)
        }, clock);
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"simular/m_1","input":"count","simular":{"model":"vendor/fast","options":{"output_schema":{"type":"object"},"thinkingLevel":"high"}}}
            """, Sai);
        var result = await Read(response);
        var sent = host.Requests.ToArray();
        Assert.Equal("m_1", (string?)sent[0].Body!["machineId"]);
        var message = sent[1].Body!;
        Assert.Equal("cs_1", (string?)message["sessionId"]);
        Assert.Equal("m_1", (string?)message["machineId"]);
        Assert.Equal("vendor/fast", (string?)message["model"]);
        Assert.False((bool?)message["autonomous"]);
        Assert.True((bool?)message["wait"]);
        Assert.Equal("object", (string?)message["options"]!["output_schema"]!["type"]);
        Assert.Equal(TimeSpan.FromSeconds(3), Assert.Single(clock.Delays));
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal(17, (int?)result["usage"]!["total_tokens"]);
        Assert.Contains("evidence", result.ToJsonString());
        Assert.DoesNotContain("draft", result.ToJsonString());
        Assert.Equal("{\"count\":7}", (string?)result["output"]!.AsArray().Last()!["content"]![0]!["text"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sai_decision_requires_matching_caller_machine_and_receipt(bool approve)
    {
        bool decided = false;
        await using var host = await Start(r => r.Path switch
        {
            "/v1/agents/new-session" => Json("""{"sessionId":"cs_1"}"""),
            "/v1/agents/message" => Sse(Session, Turn, """{"type":"data-approval-request","data":{"approvalId":"ap_1","isLinkOnly":false,"approvalType":"exec"}}"""),
            "/v1/agents/turns/turn_1" => Json(decided ? Done : """{"turnId":"turn_1","sessionId":"cs_1","machineId":"m_1","status":"needs_input"}"""),
            "/v1/agents/approve" => Decide(r),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/v1/responses", """{"model":"simular/m_1","input":"start"}""", Sai);
        var initial = await Read(response);
        Assert.Equal("auto", (string?)host.Requests.Last().Body!["model"]);
        var output = initial["output"]!.AsArray();
        var approval = output.Single(x => (string?)x!["type"] == "mcp_approval_request")!;
        var replay = new JsonObject { ["model"] = "simular/m_1", ["input"] = new JsonArray(output[0]!.DeepClone(), approval.DeepClone(),
            new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = approval["id"]!.DeepClone(), ["approve"] = approve }),
            ["streaik_mcp_approvals"] = initial["metadata"]!["streaik_mcp_approvals"]!.DeepClone() };
        using var wrong = await host.PostAsync("/v1/responses", replay.ToJsonString(), (Sai.Item1, "other"));
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        using var swapped = await host.PostAsync("/v1/responses", replay.ToJsonString().Replace("simular/m_1", "simular/m_2"), Sai);
        Assert.False(swapped.IsSuccessStatusCode);
        Assert.False(decided);
        using var resumed = await host.PostAsync("/v1/responses", replay.ToJsonString(), Sai);
        Assert.Equal("completed", (string?)(await Read(resumed))["status"]);
        Assert.Single(host.Requests, r => r.Path == "/v1/agents/message");
        Assert.Single(host.Requests, r => r.Path == "/v1/agents/approve");
        HttpResponseMessage Decide(UpstreamRequest r)
        {
            Assert.Equal(approve ? "yes" : "no", (string?)r.Body!["response"]);
            Assert.Equal("ap_1", (string?)r.Body!["approvalId"]);
            decided = true;
            return Json("""{"ok":true}""");
        }
    }

    [Fact]
    public async Task Browser_only_approval_is_never_an_API_decision()
    {
        await using var host = await Start(r => r.Path == "/v1/agents/new-session" ? Json("""{"sessionId":"cs_1"}""") :
            Sse(Session, Turn, """{"type":"data-approval-request","data":{"approvalId":"ap_2","isLinkOnly":true,"approvalUrl":"https://sai.simular.ai/approval/example"}}"""));
        using var response = await host.PostAsync("/v1/responses", """{"model":"simular/m_1","input":"start"}""", Sai);
        var result = await Read(response);
        Assert.Equal("incomplete", (string?)result["status"]);
        Assert.Contains("approvalUrl", result.ToJsonString());
        Assert.DoesNotContain("mcp_approval_request", result.ToJsonString());
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("/v1/chat/completions", Chat)]
    [InlineData("/v1/messages", Chat)]
    [InlineData("/v1/responses", """{"model":"sonilo/glm","input":"hello"}""")]
    public async Task Sonilo_200_errors_are_not_successes_or_retried(string route, string body)
    {
        await using var host = await Start(r => r.Path == "/v1/models" ? Json(Models) : Json(" \n  {\"error\":{\"code\":\"insufficient_balance\",\"message\":\"no balance\"}}"));
        using var response = await host.PostAsync(route, body, Sonilo);
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Equal("glm", (string?)Assert.Single(host.Requests, r => r.Path == route).Body!["model"]);
    }

    [Fact]
    public async Task Image_job_is_created_once_and_asset_download_is_anonymous()
    {
        var clock = new Clock();
        await using var host = await Start(r => r.Path switch
        {
            "/v1/media/generate" => Json(Pending),
            "/v1/media/result?jobId=job" => Json("""{"id":"job","status":"completed","resultData":{"data":[{"url":"https://cdn.example/p.png"}]}}"""),
            "/p.png" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } } },
            _ => throw new InvalidOperationException(r.Path)
        }, clock);
        using var response = await host.PostAsync("/v1/images/generations", Image, Sonilo);
        Assert.Equal("AQID", (string?)(await Read(response))["data"]![0]!["b64_json"]);
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(clock.Delays));
        Assert.Equal("snow", (string?)Assert.Single(host.Requests, r => r.Method == "POST").Body!["params"]!["prompt"]);
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Pending_image_is_bounded_and_video_status_does_not_resubmit()
    {
        await using var host = await Start(_ => Json(Pending));
        using var expired = await host.PostAsync("/v1/images/generations", Image, Sonilo);
        Assert.False(expired.IsSuccessStatusCode);
        Assert.InRange(host.Requests.Count, 2, 31);
        using var start = await host.PostAsync("/api/videos", """{"model":"sonilo/seedance-2.5-flash","prompt":"snow","duration":5}""", Sonilo);
        var operation = (string?)(await Read(start))["operation"];
        Assert.Equal("snow", (string?)host.Requests.Last().Body!["params"]!["content"]![0]!["text"]);
        using var poll = await host.GetAsync("/api/videos/" + operation, Sonilo);
        Assert.Equal("pending", (string?)(await Read(poll))["status"]);
        Assert.Equal(2, host.Requests.Count(r => r.Method == "POST"));
    }

    [Theory]
    [InlineData("{\"type\":\"complete\"}", true)]
    [InlineData("{\"type\":\"error\",\"code\":\"failed\",\"message\":\"broken\"}", false)]
    [InlineData("", false)]
    public async Task Music_requires_complete_before_returning_ordered_bytes(string end, bool success)
    {
        const string chunks = """
            {"type":"title","title":"Track"}
            {"type":"audio_chunk","stream_index":0,"num_streams":2,"data":"AQ=="}
            {"type":"audio_chunk","stream_index":1,"num_streams":2,"data":"CQ=="}
            {"type":"audio_chunk","stream_index":0,"num_streams":2,"data":"AgM="}
            """;
        await using var host = await Start(_ => new(HttpStatusCode.OK) { Content = new StringContent(chunks + "\n" + end, Encoding.UTF8, "application/x-ndjson") });
        using var response = await host.PostAsync("/v1/audio/speech", Music, Sonilo);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/text-to-music", sent.Path);
        Assert.Contains("instrumental", sent.RawBody);
        Assert.Contains("duration", sent.RawBody);
        Assert.Equal(success, response.IsSuccessStatusCode);
        if (success) Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Wave_preserves_native_diarization_and_charges_the_request_once()
    {
        await using var host = await Start(_ => Json("""
            {"text":"hello","audio_duration_seconds":1.75,"billed_duration_seconds":15,"cost_usd":0.00029,"cost_micro_usd":290,
             "utterances":[{"text":"hello","speaker":"A","start":100,"end":1500}],"words":[{"word":"hello","speaker":"A","start":125,"end":1450}]}
            """));
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"wavetranscribe/wave-transcribe-1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"wavetranscribe":{"language":"en","zero_retention":false}}}
            """, Wave);
        var result = await Read(response);
        Assert.Equal(0.125, (double?)result["words"]![0]!["startSecond"]);
        Assert.Equal(1.5, (double?)result["segments"]![0]!["endSecond"]);
        Assert.Equal(15, (int?)result["usage"]!["billed_duration_seconds"]);
        var meta = result["providerMetadata"]!;
        Assert.Equal(0.00029m, (decimal?)meta["gateway"]!["cost"]);
        Assert.Equal("A", (string?)meta["wavetranscribe"]!["words"]![0]!["speaker"]);
        Assert.Equal(100, (int?)meta["wavetranscribe"]!["utterances"]![0]!["start"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/transcribe", sent.Path);
        Assert.Equal("Bearer wave-fixture", sent.Headers["Authorization"]);
        Assert.StartsWith("multipart/form-data", sent.ContentType);
        Assert.Contains("zero_retention", sent.RawBody);
        Assert.DoesNotContain("false", sent.RawBody);
        Assert.DoesNotContain("audio_url", sent.RawBody);
    }

    private sealed class Keys : IProviderCredentials { public string GetApiKey(string providerId) => "fixture-key"; }
    private sealed class PendingHandler : HttpMessageHandler
    {
        internal int Calls;
        internal readonly TaskCompletionSource Submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Submitted.TrySetResult();
            return Task.FromResult(Json(Pending));
        }
    }

    [Fact]
    public async Task Cancelling_an_image_stops_polling_and_does_not_repeat_the_purchase()
    {
        var handler = new PendingHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IProviderCredentials, Keys>().AddSonilo();
        services.AddHttpClient("sonilo").ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var container = services.BuildServiceProvider();
        await using var scope = container.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<IImageProvider>("sonilo");
        using var cts = new CancellationTokenSource();
        var job = provider.GenerateImageAsync(new() { Model = "seedream-5.0-flash", Prompt = "snow" }, new Dictionary<string, string>(), cts.Token);
        await handler.Submitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Sonilo_does_not_retry_transient_http_errors_or_return_empty_audio()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => Json(Models),
            "/v1/chat/completions" => Json("""{"error":{"code":"service_unavailable","message":"unavailable"}}""", HttpStatusCode.ServiceUnavailable),
            "/v1/text-to-music" => new(HttpStatusCode.OK) { Content = new StringContent("""{"type":"complete"}""", Encoding.UTF8, "application/x-ndjson") },
            _ => throw new InvalidOperationException(r.Path)
        });
        using var chat = await host.PostAsync("/v1/chat/completions", Chat, Sonilo);
        Assert.False(chat.IsSuccessStatusCode);
        using var music = await host.PostAsync("/v1/audio/speech", Music, Sonilo);
        Assert.False(music.IsSuccessStatusCode);
        Assert.Single(host.Requests, r => r.Path == "/v1/chat/completions");
        Assert.Single(host.Requests, r => r.Path == "/v1/text-to-music");
    }

    [Fact]
    public async Task Wave_rejects_urls_and_oversized_files_before_transport()
    {
        var services = new ServiceCollection();
        var handler = new PendingHandler();
        services.AddSingleton<IProviderCredentials, Keys>().AddWaveTranscribe();
        services.AddHttpClient("wavetranscribe").ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<ITranscriptionProvider>("wavetranscribe");
        using var file = new MemoryStream();
        file.WriteByte(1);
        file.Position = 0;
        var url = new Dictionary<string, JsonElement> { ["audio_url"] = JsonSerializer.SerializeToElement("https://example.test/clip") };
        var headers = new Dictionary<string, string>();
        await Assert.ThrowsAsync<ProviderRequestException>(() => provider.TranscribeAsync("wave-transcribe-1", file, "audio/wav", "clip.wav", null, url, headers, default));
        file.SetLength(25 * 1024 * 1024 + 1);
        var limit = await Assert.ThrowsAsync<ProviderRequestException>(() => provider.TranscribeAsync("wave-transcribe-1", file, "audio/wav", "clip.wav", null, null, headers, default));
        Assert.Equal(413, limit.Status);
        Assert.Equal(0, handler.Calls);
    }

    private sealed class UtilityHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer fixture-key", request.Headers.Authorization?.ToString());
            return Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                "/v1/messages/count_tokens" => Json("""{"input_tokens":12}"""),
                "/v1/agents/models" => Json("""{"default":"auto","models":[{"id":"auto","allowed":true},{"id":"paid","allowed":false}]}"""),
                _ => throw new InvalidOperationException()
            });
        }
    }

    [Fact]
    public async Task Sai_chat_keeps_progress_while_a_failed_turn_is_not_a_successful_answer()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/agents/new-session" => Json("""{"sessionId":"cs_1"}"""),
            "/v1/agents/message" => Sse(Session, Turn, """{"type":"data-progress","data":{"text":"Checking"}}""",
                """{"type":"tool-output-error","toolCallId":"tc_1","errorText":"Retry later"}""",
                """{"type":"data-turn-result","data":{"turnId":"turn_1","status":"failed","reason_code":"output_invalid","output_errors":["missing title"],"usage":{"inputTokens":4,"outputTokens":3}}}""",
                """{"type":"finish","finishReason":"stop"}""", "[DONE]"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/chat", """
            {"id":"c","model":"simular/m_1","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"check"}]}]}
            """, Sai);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Checking", wire);
        Assert.Contains("output_invalid", wire);
        Assert.Contains("missing title", wire);
        Assert.DoesNotContain("sai-fixture", wire);
    }

    [Fact]
    public async Task Sai_refuses_mismatched_session_and_untrusted_routing_fields()
    {
        await using var host = await Start(r => r.Path == "/v1/agents/new-session" ? Json("""{"sessionId":"cs_1"}""") :
            Sse("""{"type":"data-session","data":{"sessionId":"cs_unrelated"}}""", Turn));
        using var overrideAttempt = await host.PostAsync("/v1/responses", """{"model":"simular/m_1","input":"task","simular":{"sessionId":"cs_other"}}""", Sai);
        Assert.False(overrideAttempt.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        using var response = await host.PostAsync("/v1/responses", """{"model":"simular/m_1","input":"task"}""", Sai);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("cs_unrelated", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Sonilo_stream_requests_usage_and_keeps_reasoning_and_token_details()
    {
        await using var host = await Start(r => r.Path == "/v1/models" ? Json(Models) : Sse(
            """{"id":"c","model":"glm","object":"chat.completion.chunk","created":1,"choices":[{"index":0,"delta":{"reasoning_content":"thinking","content":"answer"},"finish_reason":"stop"}]}""",
            """{"id":"c","model":"glm","object":"chat.completion.chunk","created":1,"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":10,"total_tokens":22,"completion_tokens_details":{"reasoning_tokens":6}}}""", "[DONE]"));
        using var response = await host.PostAsync("/v1/chat/completions", Chat.Replace("\"max_tokens\"", "\"stream\":true,\"max_tokens\""), Sonilo);
        var data = await GatewayTests.Success(response);
        Assert.Contains("reasoning_content", data);
        Assert.Contains("reasoning_tokens", data);
        Assert.Contains("[DONE]", data);
        var request = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.True((bool?)request.Body!["stream_options"]!["include_usage"]);
    }

    [Fact]
    public async Task Completed_video_uses_the_protected_operation_and_public_download_client()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/media/generate" => Json(Pending),
            "/v1/media/result?jobId=job" => Json("""{"id":"job","status":"completed","resultData":{"content":{"video_url":"https://cdn.example/v.mp4?sig=private"}}}"""),
            "/v.mp4?sig=private" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("video/mp4") } } },
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync("/api/videos", """{"model":"sonilo/seedance-2.5-flash","prompt":"snow"}""", Sonilo);
        using var finished = await host.GetAsync("/api/videos/" + (string?)(await Read(start))["operation"], Sonilo);
        var result = await Read(finished);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.DoesNotContain("sig=private", result.ToJsonString());
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Wave_multipart_returns_seconds_with_speakers_and_retains_native_milliseconds()
    {
        await using var host = await Start(_ => Json("""
            {"text":"hello","audio_duration_seconds":2,"billed_duration_seconds":15,"cost_micro_usd":290,
             "utterances":[{"text":"hello","speaker":"A","start":100,"end":1500}],"words":[{"word":"hello","speaker":"A","start":125,"end":1450}]}
            """));
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        form.Add(new StringContent("wavetranscribe/wave-transcribe-1"), "model");
        form.Add(new StringContent("diarized_json"), "response_format");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Wave);
        var body = await Read(response);
        Assert.Equal("A", (string?)body["segments"]![0]!["speaker"]);
        Assert.Equal(0.125, (double?)body["words"]![0]!["start"]);
        Assert.Equal(125, (int?)body["providerMetadata"]!["wavetranscribe"]!["words"]![0]!["start"]);
        Assert.Equal(0.00029m, (decimal?)body["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Chat_transcription_and_music_use_the_media_providers_without_language_discovery()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/transcribe" => Json("""{"text":"spoken","audio_duration_seconds":1,"utterances":[{"text":"spoken","speaker":"A","start":0,"end":800}]}"""),
            "/v1/text-to-music" => new(HttpStatusCode.OK) { Content = new StringContent("""
                {"type":"audio_chunk","stream_index":0,"num_streams":1,"data":"AQID"}
                {"type":"complete"}
                """, Encoding.UTF8, "application/x-ndjson") },
            _ => throw new InvalidOperationException(r.Path)
        });
        using var transcript = await host.PostAsync("/api/chat", """
            {"model":"wavetranscribe/wave-transcribe-1","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, Wave);
        Assert.Contains("spoken", await GatewayTests.Success(transcript));
        using var audio = await host.PostAsync("/api/chat", """
            {"model":"sonilo/text-to-music","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"instrumental"}]}]}
            """, Sonilo);
        Assert.Contains("AQID", await GatewayTests.Success(audio));
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Host_utilities_do_not_need_new_routes()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IProviderCredentials, Keys>().AddSonilo().AddSimular();
        foreach (var id in new[] { "sonilo", "simular" }) services.AddHttpClient(id).ConfigurePrimaryHttpMessageHandler(() => new UtilityHandler());
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var choices = await scope.ServiceProvider.GetRequiredService<ISimularOperations>().ListSaiModelsAsync(default);
        Assert.False(choices.GetProperty("models")[1].GetProperty("allowed").GetBoolean());
        var request = JsonSerializer.Deserialize<MessagesRequest>(Chat, MessagesJson.Default)!;
        var count = await scope.ServiceProvider.GetRequiredService<ISoniloOperations>().CountTokensAsync(request, new Dictionary<string, string>(), default);
        Assert.Equal(12, count.GetProperty("input_tokens").GetInt32());
    }
}
