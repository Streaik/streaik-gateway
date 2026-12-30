using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class TsubasaLunaRouteRucherioTests
{
    private static readonly (string, string) Tsubasa = ("X-Tsubasa-Key", "ts_live_fixture");
    private static readonly (string, string) Luna = ("X-LunaRoute-Key", "lr_fixture");
    private static readonly (string, string) Rucherio = ("X-Rucherio-Key", "sk_test_fixture");
    private static Task<FixtureHost> Host(Func<UpstreamRequest, HttpResponseMessage> reply)
        => StartAsync(reply, tsubasaLunaRouteRucherio: true);
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private sealed class Keys : IProviderCredentials
    {
        public string? GetApiKey(string providerId) => providerId switch
        {
            "lunaroute" => Luna.Item2, "rucherio" => Rucherio.Item2, _ => null
        };
    }

    private sealed class OfflineHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private static ServiceProvider Utilities(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IProviderCredentials, Keys>().AddLunaRoute().AddRucherio();
        foreach (var name in new[] { "lunaroute", "lunaroute-content", "rucherio", "rucherio-storage" })
            services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new OfflineHandler(reply));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Host_utilities_count_tokens_read_native_catalogs_and_isolate_signed_media()
    {
        var paths = new List<string>();
        await using var container = Utilities(async (request, ct) =>
        {
            var uri = request.RequestUri!;
            paths.Add(uri.AbsolutePath);
            if (uri.Host == "media.example.com")
            {
                Assert.Null(request.Headers.Authorization);
                Assert.False(request.Headers.Contains("LUNAROUTE-API-KEY"));
                Assert.False(request.Headers.Contains("Idempotency-Key"));
                Assert.Equal("?signature=abc%2Bdef", uri.Query);
                if (request.Method == HttpMethod.Put)
                {
                    Assert.Equal("audio/mpeg", request.Content!.Headers.ContentType!.MediaType);
                    Assert.Equal(new byte[] { 1, 2, 3 }, await request.Content.ReadAsByteArrayAsync(ct));
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                Assert.Equal(HttpMethod.Get, request.Method);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            }
            if (uri.Host == "api.rucherio.com")
            {
                Assert.Equal("Bearer " + Rucherio.Item2, request.Headers.Authorization?.ToString());
                Assert.Equal("/v1/uploads", uri.AbsolutePath);
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                Assert.Equal("clip.mp3", (string?)body["filename"]);
                Assert.Equal(3, (int)body["size_bytes"]!);
                Assert.Equal("audio/mpeg", (string?)body["content_type"]);
                return new HttpResponseMessage(HttpStatusCode.OK); // No assumptions about the receipt.
            }
            Assert.Equal("gw.lunaroute.com", uri.Host);
            Assert.Equal(Luna.Item2, request.Headers.GetValues("LUNAROUTE-API-KEY").Single());
            if (uri.AbsolutePath == "/v1/messages/count_tokens")
            {
                Assert.Equal("2023-06-01", request.Headers.GetValues("anthropic-version").Single());
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                Assert.Null(body["stream"]);
                Assert.Null(body["max_tokens"]);
                Assert.Equal("hi", (string?)body["messages"]![0]!["content"]);
                return Json("""{"input_tokens":7}""");
            }
            if (uri.AbsolutePath == "/v1/images/img_1/content")
                return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new("https://media.example.com/image?signature=abc%2Bdef") } };
            return Json("{}");
        });
        await using var scope = container.CreateAsyncScope();
        var luna = scope.ServiceProvider.GetRequiredService<ILunaRouteOperations>();
        var message = JsonSerializer.Deserialize<MessagesRequest>("""{"model":"m","max_tokens":10,"messages":[{"role":"user","content":"hi"}]}""", MessagesJson.Default)!;
        var counts = await luna.CountTokensAsync(message, new Dictionary<string, string>(), default);
        Assert.Equal(7, counts.GetProperty("input_tokens").GetInt32());
        foreach (var task in new[] { "embedding", "reranking", "transcription", "image" }) await luna.ListTaskModelsAsync(task, default);
        Assert.Equal(new[] { "/v1/embeddings/models", "/v1/rerank/models", "/v1/audio/transcriptions/models", "/v1/images/models" }, paths.Skip(1));
        Assert.Equal("AQID", (await luna.ReadImageAsync("img_1", "image/png", default)).Data);
        var rucherio = scope.ServiceProvider.GetRequiredService<IRucherioOperations>();
        using var receipt = await rucherio.CreateUploadAsync("clip.mp3", "audio/mpeg", 3, default);
        using var audio = new MemoryStream([1, 2, 3]);
        await rucherio.PutUploadAsync("https://media.example.com/clip?signature=abc%2Bdef", audio, "audio/mpeg", default);
        Assert.Equal("/clip", paths.Last());
        await Assert.ThrowsAsync<IOException>(() => rucherio.PutUploadAsync("http://localhost/clip", audio, "audio/mpeg", default));
    }

    [Fact]
    public async Task Rucherio_cancels_queued_jobs_and_stops_on_unknown_states()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var polls = 0;
        await using var container = Utilities((request, _) =>
        {
            if (request.Method == HttpMethod.Post) return Task.FromResult(Json("""{"id":"job_1","status":"queued"}"""));
            if (++polls == 1) cancel.Cancel();
            return Task.FromResult(Json(polls == 1 ? """{"id":"job_1","status":"queued"}""" : """{"id":"job_1","status":"unknown","cost_usd":"99"}"""));
        });
        await using var scope = container.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredKeyedService<ITranscriptionProvider>("rucherio");
        Task Run(CancellationToken ct) => provider.TranscribeAsync("swift-1", Stream.Null, "audio/mpeg", "a.mp3", null,
            new Dictionary<string, JsonElement> { ["upload_id"] = JsonSerializer.SerializeToElement("existing") }, new Dictionary<string, string>(), ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(cancel.Token));
        Assert.Equal(1, polls);
        await Assert.ThrowsAsync<IOException>(() => Run(default));
        Assert.Equal(2, polls);
    }

    [Fact]
    public async Task Tsubasa_buffered_and_compatibility_chat_send_text_and_request_usage()
    {
        await using var host = await Host(r => r.Stream
            ? Sse("""{"id":"c","object":"chat.completion.chunk","created":1,"model":"tsubasa-pro","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
                """{"id":"c","object":"chat.completion.chunk","created":1,"model":"tsubasa-pro","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":1,"total_tokens":9}}""", "[DONE]")
            : Json("""{"id":"c","object":"chat.completion","created":1,"model":"tsubasa-pro","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}]}"""));
        using var buffered = await host.PostAsync("/v1/chat/completions", """{"model":"tsubasa/tsubasa-pro","messages":[{"role":"user","content":"hi"}]}""", Tsubasa);
        Assert.Contains("hello", await GatewayTests.Success(buffered));
        using var chat = await host.PostAsync("/api/chat", """
            {"model":"tsubasa/tsubasa-pro","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}
            """, Tsubasa);
        Assert.Contains("hello", await GatewayTests.Success(chat));
        Assert.True((bool)host.Requests.Last().Body!["stream_options"]!["include_usage"]!);
        Assert.All(host.Requests, r => Assert.Equal("/v1/chat/completions", r.Path));
    }

    [Fact]
    public async Task Discovery_scopes_keys_and_never_advertises_decision_models_as_chat()
    {
        await using var host = await Host(r => r.Host switch
        {
            "api.tsubasa.sh" => Json("""{"data":[{"id":"new-model"}]}"""),
            "gw.lunaroute.com" => Json("""
                {"data":[{"id":"chat","context_window":12345},{"id":"decide","capabilities":{"systemone":true,"systemone_locate":true}},
                  {"id":"extract","capabilities":{"systemone":true,"systemone_extract":true}}]}
                """),
            _ => throw new InvalidOperationException(r.Host)
        });
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Luna, Tsubasa, Rucherio);
        var rows = (await Read(response))["data"]!.AsArray();
        string? Type(string id) => (string?)rows.Single(x => (string?)x!["id"] == id)!["type"];
        Assert.Equal("language", Type("tsubasa/new-model"));
        Assert.Equal("language", Type("lunaroute/chat"));
        Assert.Equal("decision", Type("lunaroute/decide"));
        Assert.Equal("extraction", Type("lunaroute/extract"));
        Assert.Equal("transcription", Type("rucherio/standard-1"));
        Assert.Equal("transcription", Type("rucherio/swift-1"));
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.Equal("/v1/models", r.Path));
        var luna = host.Requests.Single(r => r.Host == "gw.lunaroute.com");
        Assert.Equal(Luna.Item2, luna.Headers["LUNAROUTE-API-KEY"]);
        Assert.False(luna.Headers.ContainsKey("anthropic-version"));
        Assert.False(luna.Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer " + Tsubasa.Item2, host.Requests.Single(r => r.Host == "api.tsubasa.sh").Headers["Authorization"]);
    }

    [Fact]
    public async Task Tsubasa_stream_keeps_usage_after_finish_and_normalizes_only_text()
    {
        await using var host = await Host(r => Sse(
            """{"id":"c","object":"chat.completion.chunk","created":1,"model":"tsubasa-pro","choices":[{"index":0,"delta":{"content":"yes"},"finish_reason":"stop"}]}""",
            """{"id":"c","object":"chat.completion.chunk","created":1,"model":"tsubasa-pro","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":2,"total_tokens":14}}""", "[DONE]"));
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"tsubasa/tsubasa-pro","stream":true,"stream_options":{"include_usage":true},"reasoning_effort":"high","max_completion_tokens":87,
             "messages":[{"role":"user","content":[{"type":"text","text":"a"},{"type":"text","text":"b"}]}]}
            """, Tsubasa);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("yes", stream);
        Assert.Contains("\"total_tokens\":14", stream);
        Assert.Contains("[DONE]", stream);
        var req = Assert.Single(host.Requests);
        Assert.Equal("/v1/chat/completions", req.Path);
        Assert.Equal("ab", (string?)req.Body!["messages"]![0]!["content"]);
        Assert.Equal("high", (string?)req.Body["reasoning_effort"]);
        Assert.True((bool)req.Body["stream_options"]!["include_usage"]!);
        Assert.Null(req.Body["max_tokens"]);
    }

    [Theory]
    [InlineData("\"reasoning_effort\":\"high\"")]
    [InlineData("\"n\":2")]
    [InlineData("\"max_tokens\":1,\"max_completion_tokens\":2")]
    [InlineData("\"response_format\":{\"type\":\"json_object\"}")]
    public async Task Tsubasa_rejects_unsupported_controls_before_sending(string fields)
    {
        await using var host = await Host(_ => throw new InvalidOperationException());
        using var response = await host.PostAsync("/v1/chat/completions", "{\"model\":\"tsubasa/tsubasa-fast\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]," + fields + "}", Tsubasa);
        Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Luna_preserves_native_dialects_and_full_response_history_without_chaining()
    {
        await using var host = await Host(r => r.Path switch
        {
            "/v1/chat/completions" => Json("""{"id":"c","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"yes"},"finish_reason":"stop"}]}"""),
            "/v1/messages" => Json("""{"id":"m1","model":"m","role":"assistant","type":"message","content":[{"type":"text","text":"yes"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":2}}"""),
            "/v1/responses" => Json("""{"id":"r1","object":"response","created_at":1,"model":"m","status":"completed","output":[],"usage":{"input_tokens":3,"output_tokens":1,"total_tokens":4}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var chat = await host.PostAsync("/v1/chat/completions", """{"model":"lunaroute/m","messages":[{"role":"user","content":"hi"}],"response_format":{"type":"json_object"}}""", Luna);
        Assert.Contains("yes", await GatewayTests.Success(chat));
        using var messages = await host.PostAsync("/v1/messages", """{"model":"lunaroute/m","max_tokens":32,"messages":[{"role":"user","content":"hi"}]}""", Luna);
        Assert.DoesNotContain("\"cost\"", await GatewayTests.Success(messages));
        using var responses = await host.PostAsync("/v1/responses", """
            {"model":"lunaroute/m","input":[{"role":"user","content":"one"},{"role":"assistant","content":"two"},{"role":"user","content":"three"}]}
            """, Luna);
        Assert.DoesNotContain("\"cost\"", await GatewayTests.Success(responses));
        using var chained = await host.PostAsync("/v1/responses", """{"model":"lunaroute/m","input":"next","previous_response_id":"r1"}""", Luna);
        Assert.InRange((int)chained.StatusCode, 400, 499);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.Equal(Luna.Item2, r.Headers["LUNAROUTE-API-KEY"]));
        Assert.Equal("2023-06-01", host.Requests.Single(r => r.Path == "/v1/messages").Headers["anthropic-version"]);
        var body = host.Requests.Single(r => r.Path == "/v1/responses").Body!;
        Assert.False((bool)body["store"]!);
        Assert.Equal(3, body["input"]!.AsArray().Count);
    }

    [Fact]
    public async Task Luna_preserves_multimodal_batch_order_knobs_and_rerank_indices()
    {
        await using var host = await Host(r => r.Path == "/v1/embeddings"
            ? Json("""{"model":"emb","data":[{"index":0,"embedding":[1]},{"index":1,"embedding":[2]}],"usage":{"prompt_tokens":9,"total_tokens":9}}""")
            : Json("""{"id":"rank","results":[{"index":1,"relevance_score":0.9}],"meta":{"billed_units":{"search_units":1}}}"""));
        using var response = await host.PostAsync("/v1/embeddings", """
            {"model":"lunaroute/emb","prompt_name":"Document","input":["hello",{"content":[{"type":"input_text","text":"caption"},
             {"type":"input_image","image_url":"data:image/png;base64,AQID"},{"type":"input_video","video_url":{"url":"data:video/mp4;base64,AQID"},"fps":2},
             {"type":"input_audio","audio_url":"data:audio/wav;base64,AQID"}]}]}
            """, Luna);
        Assert.Equal(2, (await Read(response))["data"]!.AsArray().Count);
        var sent = Assert.Single(host.Requests).Body!;
        Assert.Equal("Document", (string?)sent["prompt_name"]);
        Assert.Equal(2, (int)sent["input"]![1]!["content"]![2]!["fps"]!);
        using var remote = await host.PostAsync("/v1/embeddings", """{"model":"lunaroute/emb","input":{"content":[{"type":"input_image","image_url":"https://example.com/image"}]}}""", Luna);
        Assert.InRange((int)remote.StatusCode, 400, 499);
        Assert.Single(host.Requests);
        using var rank = await host.PostAsync("/api/rerank", """{"model":"lunaroute/r","query":"test","topN":1,"documents":{"type":"text","values":["a","b"]}}""", Luna);
        var ranked = await Read(rank);
        Assert.Equal(1, (int)ranked["ranking"]![0]!["index"]!);
        Assert.Contains("search_units", ranked.ToJsonString());
        Assert.DoesNotContain("\"cost\"", ranked.ToJsonString());
        Assert.Equal(1, (int)host.Requests.Last().Body!["top_n"]!);
    }

    [Fact]
    public async Task Luna_buffers_audio_and_keeps_word_timings_and_silence()
    {
        await using var host = await Host(r => r.RawBody!.Contains("timestamp_granularities[]")
            ? Json("""{"text":"hi","language":"en","duration":1.2,"segments":[{"text":"hi","start":0,"end":1}],"words":[{"word":"hi","start":0.1,"end":0.9}]}""")
            : Json("""{"text":"","duration":0,"segments":[]}"""));
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"lunaroute/asr","audio":"AQID","mediaType":"audio/wav","timestampGranularities":["word","segment"]}
            """, Luna);
        var result = await Read(response);
        Assert.Equal(0.9, (double)result["words"]![0]!["endSecond"]!);
        Assert.Equal("hi", (string?)result["segments"]![0]!["text"]);
        Assert.DoesNotContain("\"cost\"", result.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/audio/transcriptions", sent.Path);
        Assert.Contains("verbose_json", sent.RawBody);
        Assert.DoesNotContain("name=stream", sent.RawBody);
        using var silent = await host.PostAsync("/api/transcriptions", """{"model":"lunaroute/asr","audio":"AQID","mediaType":"audio/wav"}""", Luna);
        Assert.Equal("", (string?)(await Read(silent))["text"]);
    }

    [Fact]
    public async Task Luna_mixes_locate_and_boolean_and_preserves_extraction_evidence()
    {
        await using var host = await Host(r => r.Body!["fields"] != null
            ? Json("""{"model":"extract","answers":{"n":{"type":"number","value":42,"p_null":0.1,"valid":true,"complete":true,"spans":[{"start":0,"end":2}]}},"truncated":true,"usage":{"input_tokens":6,"output_tokens":1,"passes":2}}""")
            : Json("""{"model":"decide","answers":{"flag":{"type":"noul","noul":0.7},"amount":{"type":"locate","spans":[{"text":"42","start":2,"end":4,"score":0.98}]}},"usage":{"input_tokens":3,"output_tokens":0}}"""));
        using var decision = await host.PostAsync("/api/decisions", """
            {"model":"lunaroute/decide","state":[{"type":"text","text":"😀 42"}],"questions":{"flag":{"type":"boolean","instructions":"Present?"}},
             "providerOptions":{"lunaroute":{"questions":{"amount":{"type":"locate"}}}}}
            """, Luna);
        var result = await Read(decision);
        Assert.Equal(0.7, (double)result["answers"]!["flag"]!["probability"]!);
        Assert.Equal(2, (int)result["providerMetadata"]!["lunaroute"]!["answers"]!["amount"]!["spans"]![0]!["start"]!);
        Assert.Equal("noul", (string?)host.Requests.Single().Body!["questions"]!["flag"]!["type"]);
        using var extract = await host.PostAsync("/api/extractions", """
            {"model":"lunaroute/extract","state":[{"type":"text","text":"42"}],"fields":{"n":{"type":"number"},"date":{"type":"date"}},
             "providerOptions":{"lunaroute":{"documents":["data:application/pdf;base64,JVBERi0="],"options":{"include_quantiles":true}}}}
            """, Luna);
        var extraction = await Read(extract);
        Assert.Equal(42, (double)extraction["answers"]!["n"]!["value"]!);
        Assert.True((bool)extraction["providerMetadata"]!["lunaroute"]!["truncated"]!);
        Assert.Contains("spans", extraction.ToJsonString());
        Assert.NotNull(host.Requests.Last().Body!["documents"]);
        Assert.All(host.Requests, r => Assert.Equal("/v1/systemone", r.Path));
    }

    [Theory]
    [InlineData("0.0351")]
    [InlineData("0")]
    [InlineData(null)]
    public async Task Rucherio_only_accounts_for_completed_receipts(string? amount)
    {
        await using var host = await Host(r => r.Path switch
        {
            "/v1/transcriptions" => Json("""{"id":"job_1","status":"queued","estimated_cost_usd":"9.99"}"""),
            "/v1/transcriptions/job_1" => Json($$"""
                {"id":"job_1","status":"completed","text":"Hello","cost_usd":{{System.Text.Json.JsonSerializer.Serialize(amount)}},"duration_s":5.5,
                 "billable_s":4.2,"language":"en","segments":[{"id":0,"text":"Hello","speaker":"SPEAKER_00","start":0.1,"end":4.3,"confidence":0.94}]}
                """),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"rucherio/standard-1","audio":"https://example.com/meeting.mp3","providerOptions":{"rucherio":{"diarize":true,"language":"en"}}}
            """, Rucherio);
        var result = await Read(response);
        var sent = host.Requests.First();
        Assert.True((bool)sent.Body!["diarize"]!);
        Assert.Equal("https://example.com/meeting.mp3", (string?)sent.Body["audio_url"]);
        Assert.True(Guid.TryParse(sent.Headers["Idempotency-Key"], out _));
        Assert.Equal("GET", host.Requests.Last().Method);
        Assert.Equal(4.3, (double)result["segments"]![0]!["endSecond"]!);
        Assert.Equal(4.2, (double)result["usage"]!["billable_s"]!);
        var metadata = result["providerMetadata"]!;
        Assert.Equal("SPEAKER_00", (string?)metadata["rucherio"]!["segments"]![0]!["speaker"]);
        Assert.Equal(amount == null ? null : decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), (decimal?)metadata["gateway"]?["cost"]);
        Assert.DoesNotContain("currency", result.ToJsonString());
        Assert.DoesNotContain("9.99", result.ToJsonString());
    }

    [Fact]
    public async Task Tsubasa_refuses_non_text_input_without_losing_parts()
    {
        await using var host = await Host(_ => throw new InvalidOperationException());
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"tsubasa/tsubasa-pro","messages":[{"role":"user","content":[{"type":"text","text":"hi"},
              {"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}]}
            """, Tsubasa);
        Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Luna_preserves_empty_locate_results_and_rejects_locate_criteria()
    {
        await using var host = await Host(_ => Json("""
            {"model":"find","answers":{"total":{"type":"locate","spans":[]}},"usage":{"input_tokens":2,"output_tokens":0}}
            """));
        const string payload = """
            {"model":"lunaroute/find","state":[{"type":"text","text":"No amount"}],"questions":{},
              "providerOptions":{"lunaroute":{"questions":{"total":{"type":"locate","instructions":null}}}}}
            """;
        using var response = await host.PostAsync("/api/decisions", payload, Luna);
        var result = await Read(response);
        Assert.Empty(result["providerMetadata"]!["lunaroute"]!["answers"]!["total"]!["spans"]!.AsArray());
        Assert.False(host.Requests.Single().Body!.AsObject().ContainsKey("images"));
        using var invalid = await host.PostAsync("/api/decisions", payload.Replace("instructions", "criteria"), Luna);
        Assert.InRange((int)invalid.StatusCode, 400, 499);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Luna_error_diagnostics_never_echo_native_key()
    {
        await using var host = await Host(_ => Json("""{"error":{"code":"INVALID_API_KEY","message":"Bad key lr_fixture"}}""", HttpStatusCode.Unauthorized));
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"lunaroute/m","messages":[{"role":"user","content":"hi"}]}""", Luna);
        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain(Luna.Item2, await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Rucherio_chat_passes_hosted_audio_to_the_provider_not_a_gateway_downloader()
    {
        await using var host = await Host(r => r.Method == "POST"
            ? Json("""{"id":"job_1","status":"queued","estimated_cost_usd":"1"}""")
            : Json("""{"id":"job_1","status":"completed","duration_s":2,"billable_s":1,"text":"Meeting","cost_usd":"0.001","segments":[]}"""));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"rucherio/swift-1","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/mpeg","url":"https://example.com/audio.mp3"}]}]}
            """, Rucherio);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("Meeting", stream);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, r => Assert.Equal("api.rucherio.com", r.Host));
        Assert.Equal("https://example.com/audio.mp3", (string?)host.Requests.First().Body!["audio_url"]);
    }

    [Fact]
    public async Task Unconfirmed_contracts_fail_closed_without_billable_requests()
    {
        await using var host = await Host(_ => throw new InvalidOperationException());
        using var upload = await host.PostAsync("/api/transcriptions", """{"model":"rucherio/swift-1","audio":"AQID","mediaType":"audio/wav"}""", Rucherio);
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"lunaroute/image","prompt":"a tree"}""", Luna);
        Assert.InRange((int)upload.StatusCode, 400, 499);
        Assert.InRange((int)image.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }
}
