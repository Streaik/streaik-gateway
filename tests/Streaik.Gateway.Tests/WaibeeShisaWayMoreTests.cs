using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class WaibeeShisaWayMoreTests
{
    private static readonly (string, string) Bee = ("X-Waibee-Key", "bee-private"), Shisa = ("X-ShisaAI-Key", "shisa-private"),
        Way = ("X-WayMore-Key", "way-private");
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Models = "/v1/models?output_modalities=all";
    private const string Voice = "e3362c0a-7677-4cd8-b122-91fb093305c9";
    private const string Catalog = """
        {"data":[{"id":"vendor/model","model_class":"chat","max_completion_tokens":123,"context_length":456,"created":1720000000,
          "pricing":{"prompt":"0.001","completion":"0.003","input_cache_read":"0.0001","input_cache_write":"0.002","input_cache_write_1h":"0.004","internal_reasoning":"0.005","request":"0.01"}},
        {"id":"upstream-revision","model_class":"chat","pricing":{"prompt":"0.001","completion":"0.003","input_cache_read":"0.0001","input_cache_write":"0.002","input_cache_write_1h":"0.004"}},
        {"id":"openai/emb","model_class":"embedding","pricing":{"prompt":"0.001"}},
        {"id":"typesafe/jev-1.14","model_class":"decision","pricing":{"prompt":"0.001","completion":"0.003"}},
        {"id":"future","model_class":"other"}]}
        """;

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond) => StartAsync(r =>
    {
        var key = r.Host switch { "api.waibee.com" => Bee, "api.shisa.ai" => Shisa, "chat.waymore.ai" => Way, _ => throw new InvalidOperationException(r.Host) };
        if (r.Path == Messages)
        {
            Assert.Equal(key.Item2, r.Headers["x-api-key"]);
            Assert.False(r.Headers.ContainsKey("Authorization"));
        }
        else if (r.Path == "/v1/pricing") Assert.False(r.Headers.ContainsKey("Authorization"));
        else Assert.Equal("Bearer " + key.Item2, r.Headers["Authorization"]);
        Assert.DoesNotContain("-private", r.RawBody ?? "");
        return r.Path == Models ? Json(Catalog) : respond(r);
    }, configure: services => services.AddWaibee().AddShisaAI().AddWayMore(),
        additionalHttpClients: ["waibee", "shisaai", "waymore"], fixtureProviderSettings: false);

    private static async Task<string> Success(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.DoesNotContain("-private", body);
        return body;
    }
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await Success(response))!;

    [Fact]
    public async Task Key_scoped_discovery_preserves_ids_classes_limits_and_voices()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/openai/v1/models" => Json("""{"data":[{"id":"shisa-ai/demo","max_model_len":8192}]}"""),
            "/tts/voices" => Json($$$"""{"voices":[{"id":"{{{Voice}}}","language":"JA","description":"Test","formats":["wav"],"sample_rates":[24000],"streaming":true}]}"""),
            "/v1/models" => Json("""{"data":[{"id":"Hyperion 6","max_output":64000,"capabilities":["video","audio"],"reasoning_effort":"max"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Bee, Shisa, Way);
        var rows = (await Read(response))["data"]!.AsArray();
        JsonNode One(string id) => Assert.Single(rows, row => (string?)row?["id"] == id)!;
        Assert.Equal(123, (int?)One("waibee/vendor/model")["max_tokens"]);
        Assert.Equal(1720000000, (int?)One("waibee/vendor/model")["created"]);
        Assert.Equal("embedding", (string?)One("waibee/openai/emb")["type"]);
        Assert.Equal("decision", (string?)One("waibee/typesafe/jev-1.14")["type"]);
        Assert.Equal(8192, (int?)One("shisaai/shisa-ai/demo")["context_window"]);
        Assert.Contains("24000", (string?)One("shisaai/tts/" + Voice)["description"]);
        Assert.Contains("translate", One("shisaai/shisa-ai/chotto").ToJsonString());
        Assert.Equal(64000, (int?)One("waymore/Hyperion 6")["max_tokens"]);
        Assert.Equal("language", (string?)One("waymore/ocr")["type"]);
        Assert.DoesNotContain("waibee/future", rows.ToJsonString());
        Assert.DoesNotContain("realtime", rows.ToJsonString());
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task Waibee_prices_resolved_model_once_and_handles_input_only_vectors()
    {
        await using var host = await Start(r => r.Path switch
        {
            Chat when (string?)r.Body?["model"] == "waibee/auto" => Json("""
                {"id":"c","model":"vendor/model","created":1710000000,"choices":[{"index":0,"message":{"role":"assistant","content":"yes","reasoning_content":"plan"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,"prompt_tokens_details":{"cached_tokens":2},"completion_tokens_details":{"reasoning_tokens":1}}}
                """),
            "/v1/embeddings" => Json("""{"model":"openai/emb","data":[{"embedding":[1.5],"index":0}],"usage":{"prompt_tokens":7,"total_tokens":7}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var answer = await host.PostAsync(Chat, """{"model":"waibee/waibee/auto","messages":[{"role":"user","content":"go"}]}""", Bee);
        var result = await Read(answer);
        Assert.Equal(0.0322m, (decimal?)result["metadata"]?["gateway"]?["cost"]);
        Assert.Equal("waibee/vendor/model", (string?)result["model"]);
        Assert.Contains("plan", result.ToJsonString());
        Assert.Equal(1710000000, (int?)result["created"]);
        using var vectors = await host.PostAsync("/api/embeddings", """{"model":"waibee/openai/emb","values":["test"]}""", Bee);
        Assert.Equal(0.007m, (decimal?)(await Read(vectors))["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData("/v1/responses", true, "0.017")]
    [InlineData("/v1/responses", false, "0.017")]
    [InlineData(Messages, true, "0.0152")]
    [InlineData(Messages, false, "0.0152")]
    public async Task Waibee_native_text_contracts_merge_stream_usage(string path, bool stream, string cost)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(path, r.Path);
            Assert.Equal("vendor/model", (string?)r.Body?["model"]);
            return Reply(r);
        });
        var input = path == Messages ? """{"model":"waibee/vendor/model","max_tokens":32,"messages":[{"role":"user","content":"test"}]}"""
            : """{"model":"waibee/vendor/model","input":"test"}""";
        using var response = await host.PostAsync(path, stream ? input.Insert(1, "\"stream\":true,") : input, Bee);
        var wire = await Success(response);
        Assert.Contains(cost, wire);
        Assert.Contains("hello", wire);
        Assert.DoesNotContain("currency", wire);
    }

    [Fact]
    public async Task Waibee_decisions_keep_assets_structured_questions_boxes_refusals_and_partial_usage()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/systemone", r.Path);
            if ((string?)r.Body?["model"] == "jev-latest")
                return Json("""{"model":"typesafe/jev-1.14","answers":{"x":{"type":"refusal"}},"usage":{"input_tokens":9}}""");
            Assert.Equal("noul", (string?)r.Body?["questions"]?["test"]?["type"]);
            Assert.Equal("png", (string?)r.Body?["assets"]?["img"]?["format"]);
            return Json("""
                {"model":"typesafe/jev-1.14","usage":{"input_tokens":5,"output_tokens":2},"answers":{
                 "test":{"type":"noul","noul":0.7},"place":{"type":"box","box":{"left":0,"top":0.1,"right":1,"bottom":0.9},"confidence":0.93},
                 "which":{"type":"choice","choice":"a","probabilities":{"a":1,"b":0}},"level":{"type":"score","score":0.7,"probabilities":{"0":0.3,"1":0.7}},"skip":{"type":"refusal"}}}
                """);
        });
        using var response = await host.PostAsync("/api/decisions", """
            {"model":"waibee/typesafe/jev-1.14","state":[{"type":"text","text":"img"}],"providerOptions":{"waibee":{"assets":{"img":{"format":"png","data_base64":"AQID"}}}},
             "questions":{"test":{"type":"boolean","instructions":"True?"},"place":{"type":"box","instructions":"Locate"},"skip":{"type":"boolean","instructions":"Skip"},
             "which":{"type":"choice","criteria":{"a":"first","b":"second"},"instructions":{"task":"choose"}},"level":{"type":"score","criteria":["low","high"],"instructions":"Rate"}}}
            """, Bee);
        var body = await Read(response);
        Assert.Equal(0.011m, (decimal?)body["providerMetadata"]?["gateway"]?["cost"]);
        Assert.Equal(0.9, (double?)body["answers"]?["place"]?["box"]?["bottom"]);
        Assert.Equal("refusal", (string?)body["answers"]?["skip"]?["type"]);
        using var open = await host.PostAsync("/v1/decisions", """{"model":"waibee/jev-latest","input":"test","questions":[{"type":"predicate","name":"x","instructions":"Test?"}]}""", Bee);
        var partial = await Read(open);
        Assert.Equal("refusal", (string?)partial["answers"]?[0]?["type"]);
        Assert.Equal(9, (int?)partial["providerMetadata"]?["waibee"]?["usage"]?["input_tokens"]);
        Assert.Null(partial["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shisa_translation_uses_repeated_multipart_fields_and_finishes_without_native_stop(bool stream)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/translate/", r.Path);
            Assert.StartsWith("multipart/form-data", r.ContentType);
            Assert.Equal(3, r.RawBody!.Split("keywords").Length);
            Assert.Contains("source_lang", r.RawBody);
            return stream ? Sse("""{"id":"tr","object":"translation.completion.chunk","source_lang":"ja","choices":[{"index":0,"delta":{"content":"hello"}}]}""",
                """{"id":"tr","choices":[],"usage":{"prompt_tokens":4,"completion_tokens":1,"total_tokens":5}}""", "[DONE]")
                : Json("""{"id":"tr","object":"translation.completion","created":123,"model":"resolved","choices":[{"index":0,"message":{"role":"assistant","content":"hello"}}],"source_lang":"ja","usage":{"prompt_tokens":4,"completion_tokens":1,"total_tokens":5}}""");
        });
        const string input = """{"model":"shisaai/shisa-ai/chotto","messages":[{"role":"user","content":"こんにちは"}],"providerOptions":{"shisaai":{"source_lang":"ja","target_lang":"en","keywords":["foo","bar"]}}}""";
        using var response = await host.PostAsync(Chat, stream ? input.Insert(1, "\"stream\":true,\"stream_options\":{\"include_usage\":true},") : input, Shisa);
        var body = await Success(response);
        Assert.Contains("hello", body);
        Assert.Contains("source_lang", body);
        Assert.Contains("\"total_tokens\":5", body);
        if (stream) Assert.Contains("\"finish_reason\":\"stop\"", body);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Shisa_batch_and_http_speech_preserve_timing_and_binary_audio()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/asr/srt/audio_llm" => Json("""{"language":"ja","confidence":0.98,"segments":[{"text":"one","start":0.25,"end":1.75},{"text":"two","start":2.0,"end":4.78}]}"""),
            "/tts" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } },
            _ => throw new InvalidOperationException(r.Path)
        });
        using var transcript = await host.PostAsync("/api/transcriptions", """
            {"model":"shisaai/asr","audio":"AQID","mediaType":"audio/wav","providerOptions":{"shisaai":{"vad":"segments","hotwords":["test"],"segment_padding":0,"vad_filter":true}}}
            """, Shisa);
        var body = await Read(transcript);
        Assert.Equal(4.78, (double?)body["segments"]?[1]?["endSecond"]);
        Assert.Equal(0.98, (double?)body["providerMetadata"]?["shisaai"]?["confidence"]);
        var sent = Assert.Single(host.Requests).Body!;
        Assert.Equal("AQID", (string?)sent["audio"]);
        Assert.Equal("segments", (string?)sent["vad"]);
        Assert.Null(sent["model"]);
        Assert.Null(sent["vad_filter"]);
        using var speech = await host.PostAsync("/v1/audio/speech", $$$"""{"model":"shisaai/tts/{{{Voice}}}","input":"hello","response_format":"mp3","stream_format":"audio","sample_rate":24000}""", Shisa);
        Assert.True(speech.IsSuccessStatusCode, await speech.Content.ReadAsStringAsync());
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        var spoken = host.Requests.Last().Body!;
        Assert.Equal(Voice, (string?)spoken["voice_id"]);
        Assert.True((bool?)spoken["stream"]);
        Assert.Equal(24000, (int?)spoken["sample_rate"]);
    }

    [Fact]
    public async Task WayMore_preserves_chat_media_tools_effort_and_exact_zero_without_upload_or_usage_query()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(Chat, r.Path);
            Assert.Equal("low", (string?)r.Body?["reasoning_effort"]);
            Assert.Contains("video_url", r.RawBody);
            Assert.Contains("file_1", r.RawBody);
            Assert.DoesNotContain("enable_tools", r.RawBody!);
            return Json("""
                {"model":"Hyperion 6","id":"c","choices":[{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","reasoning_content":"why","tool_calls":[{"type":"function","id":"a","function":{"name":"read","arguments":"{}"}}]}}],
                 "usage":{"prompt_tokens":20,"completion_tokens":2,"total_tokens":22,"prompt_tokens_details":{"cached_tokens":8},"cost_usd":0}}
                """);
        });
        using var response = await host.PostAsync(Chat, """
            {"model":"waymore/Hyperion 6","reasoning_effort":"low","tools":[{"type":"function","function":{"name":"read","parameters":{"type":"object"}}}],
             "messages":[{"role":"user","content":[{"type":"text","text":"Inspect"},{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}},
             {"type":"file","file":{"file_id":"file_1"}},{"type":"video_url","video_url":{"url":"https://example.org/x.mp4"}},{"type":"input_audio","input_audio":{"format":"wav","data":"AQID"}}]}]}
            """, Way);
        var result = await Read(response);
        Assert.Equal(0m, (decimal?)result["metadata"]?["gateway"]?["cost"]);
        Assert.Equal("a", (string?)result["choices"]?[0]?["message"]?["tool_calls"]?[0]?["id"]);
        Assert.Contains("why", result.ToJsonString());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task WayMore_messages_use_native_video_and_live_per_million_card()
    {
        await using var host = await Start(r => r.Path switch
        {
            Messages => Reply(r),
            "/v1/pricing" => Json("""{"unit":"per_1m_tokens","currency":"USD","data":[{"model":"upstream-revision","input_per_1m":4,"cached_input_per_1m":0.2,"output_per_1m":20}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(Messages, """
            {"model":"waymore/Valkyrie 5","max_tokens":128,"messages":[{"role":"user","content":[{"type":"video","source":{"type":"url","url":"https://example.org/a.mp4"}},{"type":"text","text":"Describe"}]}]}
            """, Way);
        var result = await Read(response);
        Assert.Equal(0.0000844m, (decimal?)result["metadata"]?["gateway"]?["cost"]);
        Assert.Contains("a.mp4", host.Requests.First().RawBody);
        Assert.DoesNotContain("currency", result.ToJsonString());
    }

    [Fact]
    public async Task Shisa_chat_keeps_usage_only_tail_and_audio_turns_use_media_adapters()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/openai/v1/chat/completions" when (string?)r.Body?["model"] == "shisa-ai/demo" => Sse(
                """{"id":"c","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
                """{"id":"c","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15}}""", "[DONE]"),
            "/asr/srt/audio_llm" => Json("""{"text":"heard","language":"ja","confidence":0.9}"""),
            "/tts" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } },
            _ => throw new InvalidOperationException(r.Path)
        });
        const string input = """{"model":"shisaai/shisa-ai/demo","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""";
        using var chat = await host.PostAsync("/api/chat", input, Shisa);
        var wire = await Success(chat);
        Assert.Contains("hello", wire);
        Assert.Contains("\"total_tokens\":15", wire);
        Assert.DoesNotContain("\"cost\"", wire);
        using var speech = await host.PostAsync("/api/chat", input.Replace("shisa-ai/demo", "tts/" + Voice), Shisa);
        Assert.Contains("AQID", await Success(speech));
        using var asr = await host.PostAsync("/api/chat", """
            {"model":"shisaai/asr","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, Shisa);
        Assert.Contains("heard", await Success(asr));
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData("/api/chat")]
    [InlineData(Chat)]
    public async Task WayMore_stream_keeps_effort_reasoning_media_and_billed_usage(string path)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal(Chat, r.Path);
            Assert.True((bool?)r.Body?["stream_options"]?["include_usage"]);
            Assert.Contains("video_url", r.RawBody);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                event: reasoning_effort
                data: {"applied":"low"}

                data: {"id":"c","model":"Hyperion 6","choices":[{"index":0,"delta":{"reasoning_content":"plan"}}]}

                data: {"id":"c","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}

                data: {"id":"c","choices":[],"usage":{"prompt_tokens":9,"completion_tokens":2,"total_tokens":11,"cost_usd":0.002091}}

                data: [DONE]


                """, Encoding.UTF8, "text/event-stream") };
            response.Headers.Add("X-Reasoning-Effort-Applied", "low");
            return response;
        });
        using var result = await host.PostAsync(path, path == Chat ? """
            {"model":"waymore/Hyperion 6","stream":true,"stream_options":{"include_usage":true},"messages":[{"role":"user","content":[{"type":"video_url","video_url":{"url":"https://example.org/a.mp4"}}]}]}
            """ : """
            {"model":"waymore/Hyperion 6","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Inspect"},{"type":"file","mediaType":"video/mp4","url":"https://example.org/a.mp4"}]}]}
            """, Way);
        var body = await Success(result);
        Assert.Contains("plan", body);
        Assert.Contains("applied", body);
        if (path == Chat)
        {
            Assert.Contains("event: reasoning_effort", body);
            Assert.Equal("low", Assert.Single(result.Headers.GetValues("X-Reasoning-Effort-Applied")));
        }
        Assert.Contains("\"cost\":0.002091", body);
        Assert.Contains("cost_usd", body);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("{\"prompt_tokens\":4,\"completion_tokens\":1,\"total_tokens\":5,\"server_tool_use\":{\"web_search_requests\":1}}")]
    [InlineData("{\"prompt_tokens\":4,\"completion_tokens\":1,\"total_tokens\":5,\"prompt_tokens_details\":{\"cache_write_tokens\":1}}")]
    [InlineData("{\"prompt_tokens\":4,\"completion_tokens\":1,\"total_tokens\":7}")]
    [InlineData("null")]
    public async Task Waibee_does_not_invent_prices_for_uncertain_usage(string usage)
    {
        await using var host = await Start(_ => Json($$$"""
            {"id":"c","model":"upstream-revision","choices":[{"index":0,"message":{"role":"assistant","content":"ok"}}],"usage":{{{usage}}}}
            """));
        using var response = await host.PostAsync(Chat, """{"model":"waibee/vendor/model","messages":[{"role":"user","content":"test"}]}""", Bee);
        Assert.Null((await Read(response))["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Waibee_messages_do_not_subtract_separately_reported_cache_writes()
    {
        await using var host = await Start(_ => Json("""
            {"type":"message","id":"m","model":"upstream-revision","role":"assistant","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn",
             "usage":{"input_tokens":6,"output_tokens":2,"cache_read_input_tokens":2,"cache_creation_input_tokens":4,
              "cache_creation":{"ephemeral_5m_input_tokens":1,"ephemeral_1h_input_tokens":3}}}
            """));
        using var response = await host.PostAsync(Messages, """{"model":"waibee/vendor/model","max_tokens":32,"messages":[{"role":"user","content":"test"}]}""", Bee);
        var result = await Read(response);
        Assert.Equal(0.0262m, (decimal?)result["metadata"]?["gateway"]?["cost"]);
        Assert.Equal(3, (int?)result["usage"]?["cache_creation"]?["ephemeral_1h_input_tokens"]);
    }

    [Fact]
    public async Task WayMore_messages_survive_unavailable_pricing_without_an_estimate()
    {
        await using var host = await Start(r => r.Path == "/v1/pricing" ? Json("{}", HttpStatusCode.ServiceUnavailable) : Reply(r));
        using var response = await host.PostAsync(Messages, """{"model":"waymore/Hyperion 6","max_tokens":32,"stream":true,"messages":[{"role":"user","content":"test"}]}""", Way);
        var body = await Success(response);
        Assert.Contains("message_stop", body);
        Assert.DoesNotContain("\"cost\"", body);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Shisa_preserves_upstream_retry_and_code_without_retrying()
    {
        await using var host = await Start(r =>
        {
            var error = Json("""{"error":{"code":"rate_limit_exceeded","message":"Wait"}}""", HttpStatusCode.TooManyRequests);
            error.Headers.Add("Retry-After", "7");
            return error;
        });
        using var response = await host.PostAsync(Chat, """{"model":"shisaai/shisa-ai/demo","messages":[{"role":"user","content":"hello"}]}""", Shisa);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("7", response.Headers.RetryAfter?.ToString());
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Contains("rate_limit_exceeded", wire);
        Assert.DoesNotContain(Shisa.Item2, wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Invalid_translation_or_OCR_input_never_starts_an_upstream_task()
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        foreach (var (model, key) in new[] { ("waymore/ocr", Way), ("shisaai/shisa-ai/chotto", Shisa) })
        {
            using var response = await host.PostAsync(Chat, $$"""{"model":"{{model}}","messages":[{"role":"user","content":"hello"}]}""", key);
            Assert.InRange((int)response.StatusCode, 400, 499);
        }
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task WayMore_research_and_ocr_are_explicit_and_keep_session_references()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/research" when (string?)r.Body?["question"] == "brief" && (string?)r.Body?["mode"] == "heavy" => Json("""{"answer":"report","summary":"detail","id":"r","created":123,"session_id":"s","metadata":{"duration_ms":1234}}"""),
            "/v1/files" when r.RawBody!.Contains("use_ocr") && r.RawBody.Contains("%PDF") => Json("""{"id":"file_1","status":"completed","session_id":"abc"}""", HttpStatusCode.Created),
            "/v1/files/file_1/content?format=text" when r.Headers["X-Session-Id"] == "abc" => Json("""{"file_id":"file_1","content":"# OCR","truncated":false}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var research = await host.PostAsync(Chat, """{"model":"waymore/research","mode":"heavy","messages":[{"role":"user","content":"brief"}]}""", Way);
        var report = await Read(research);
        Assert.Equal(123, (int?)report["created"]);
        Assert.Contains("detail", report.ToJsonString());
        using var ocr = await host.PostAsync(Chat, """
            {"model":"waymore/ocr","session_id":"abc","messages":[{"role":"user","content":[{"type":"file","file":{"filename":"a.pdf","file_data":"data:application/pdf;base64,JVBERi0x"}}]}]}
            """, Way);
        var text = await Success(ocr);
        Assert.Contains("# OCR", text);
        Assert.Contains("file_1", text);
        Assert.Equal(3, host.Requests.Count);
    }
}
