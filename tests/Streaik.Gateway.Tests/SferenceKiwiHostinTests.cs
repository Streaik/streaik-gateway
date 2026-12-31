using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class SferenceKiwiHostinTests
{
    private static readonly (string, string) Sference = ("X-Sference-Key", "sk_sference"),
        Kiwi = ("X-LLMKiwi-Key", "sk_kiwi_fixture"), Hostin = ("X-HostinUz-Key", "hv_fixture");

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond) => StartAsync(respond,
        services => services.AddSference().AddLLMKiwi().AddHostinUz(),
        additionalHttpClients: ["sference", "llmkiwi", "hostinuz", "hostinuz-assets"]);

    [Fact]
    public async Task Keyless_listing_is_opt_in_and_does_not_authorize_inference()
    {
        await using var host = await StartAsync(_ => Json("""{"object":"list","data":[{"id":"org/Public","modality":"text_generation"}]}"""),
            services => services.AddSference().AddLLMKiwi(), configureHost: builder =>
            {
                builder.Configuration["Providers:sference:AllowKeylessModelListing"] = "true";
                builder.Configuration["Providers:llmkiwi:AllowKeylessModelListing"] = "true";
            }, additionalHttpClients: ["sference", "llmkiwi"]);
        using var list = await host.GetAsync("/v1/models");
        Assert.Contains("sference/org/Public", await Success(list));
        using var unauthorized = await host.PostAsync("/v1/responses", """{"model":"sference/org/Public","input":"test"}""");
        Assert.False(unauthorized.IsSuccessStatusCode);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.sference.com", sent.Host);
        Assert.False(sent.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Discovery_uses_the_correct_key_modality_rates_and_voice_ids()
    {
        await using var host = await Start(r => (r.Host, r.Path, r.Headers.GetValueOrDefault("Authorization")) switch
        {
            ("api.sference.com", "/v1/models", "Bearer sk_sference") => Json("""
                {"object":"list","data":[{"id":"org/Custom","display_name":"Custom","modality":"text_generation","context_tokens":12345,
                  "capabilities":{"image_input":{"supported":true},"tools":{"supported":true},"pdf_input":{"supported":false}},
                  "pricing":{"input_per_million_usd":0.20,"output_per_million_usd":0.60,"cached_input_per_million_usd":0.07}},
                 {"id":"org/Rank","modality":"decisions","pricing":{"input_per_million_usd":0.24}},
                 {"id":"other","modality":"unsupported"}]}
                """),
            ("api.llm.kiwi", "/v1/models", "Bearer sk_kiwi_fixture") => Json("""{"object":"list","data":[{"id":"new-model","owned_by":"llm-kiwi"}]}"""),
            ("api.hostin.uz", "/v1/voices", null) => Json("""{"voices":[{"id":"g-Charon","name":"Charon","character":"Informative"},{"id":"g-Charon"},{"id":"../bad"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.GetAsync("/v1/models", Sference, Kiwi, Hostin);
        var models = JsonNode.Parse(await Success(response))!["data"]!.AsArray();
        JsonNode Model(string id) => Assert.Single(models, m => (string?)m!["id"] == id)!;
        var custom = Model("sference/org/Custom");
        Assert.Equal(12345, (int?)custom["context_window"]);
        Assert.Contains("Tools", (string?)custom["description"]);
        Assert.DoesNotContain("PDF", (string?)custom["description"]);
        Assert.Equal(0.0000002m, (decimal?)custom["pricing"]!["input"]);
        Assert.Equal(0.0000006m, (decimal?)custom["pricing"]!["output"]);
        Assert.Equal(0.00000007m, (decimal?)custom["pricing"]!["input_cache_read"]);
        Assert.Equal("decision", (string?)Model("sference/org/Rank")["type"]);
        Assert.Equal(0m, (decimal?)Model("sference/org/Rank")["pricing"]!["output"]);
        Assert.DoesNotContain("sference/other", models.ToJsonString());
        Assert.Equal("language", (string?)Model("llmkiwi/new-model")["type"]);
        Assert.Equal("transcription", (string?)Model("hostinuz/stt")["type"]);
        Assert.Equal("speech", (string?)Model("hostinuz/tts")["type"]);
        Assert.Equal("voice", (string?)Model("hostinuz/tts/g-Charon")["tags"]![0]);
        Assert.DoesNotContain("../bad", models.ToJsonString());
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    public async Task Sference_sends_native_requests_to_the_matching_endpoint(string path, bool stream)
    {
        await using var host = await Start(Reply);
        var request = Request(path, "sference/org/Model", stream);
        request["max_queue_wait_s"] = 45;
        using var response = await host.PostAsync(path, request.ToJsonString(), Sference, ("Idempotency-Key", "my-request"));
        var wire = await Success(response);
        Assert.Contains("hello", wire);
        if (stream) Assert.Contains("response.completed", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(path, sent.Path);
        Assert.Equal("Bearer sk_sference", sent.Headers["Authorization"]);
        Assert.Equal("my-request", sent.Headers["Idempotency-Key"]);
        Assert.Equal("org/Model", (string?)sent.Body!["model"]);
        Assert.Equal(45, (int?)sent.Body["max_queue_wait_s"]);
    }

    [Theory]
    [InlineData("sference", "/v1/chat/completions")]
    [InlineData("llmkiwi", "/v1/chat/completions")]
    [InlineData("llmkiwi", "/api/chat")]
    public async Task Chat_streams_keep_the_usage_tail_without_inventing_kiwi_options(string provider, string route)
    {
        await using var host = await Start(_ => Sse(
            """{"id":"cc","model":"auto","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}""",
            """{"id":"cc","model":"auto","choices":[],"usage":{"prompt_tokens":12,"completion_tokens":5,"total_tokens":17}}""", "[DONE]"));
        var request = Request(route, $"{provider}/auto", true);
        using var response = await host.PostAsync(route, request.ToJsonString(), provider == "sference" ? Sference : Kiwi);
        var wire = await Success(response);
        Assert.Contains("hello", wire);
        if (route == "/api/chat") Assert.Contains("\"totalTokens\":17", wire);
        else Assert.Contains(StreamParts(wire), part => (int?)part["usage"]?["total_tokens"] == 17);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/chat/completions", sent.Path);
        Assert.True((bool?)sent.Body!["stream"]);
        if (provider == "sference") Assert.True((bool?)sent.Body["stream_options"]!["include_usage"]);
        else
        {
            Assert.Equal("Bearer sk_kiwi_fixture", sent.Headers["Authorization"]);
            Assert.Null(sent.Body["stream_options"]);
            Assert.Equal("hello", (string?)sent.Body["messages"]![0]!["content"]);
        }
    }

    [Fact]
    public async Task Kiwi_nonstreaming_maps_the_output_limit_and_preserves_native_errors()
    {
        await using var host = await Start(r => (string?)r.Body!["model"] == "auto" ? Reply(r)
            : Json("""{"error":{"code":"invalid_request_error","message":"Bad model"}}""", HttpStatusCode.BadRequest));
        var request = Request("/v1/chat/completions", "llmkiwi/auto", false);
        request["max_completion_tokens"] = 11;
        using var response = await host.PostAsync("/v1/chat/completions", request.ToJsonString(), Kiwi);
        Assert.Contains("hello", await Success(response));
        Assert.Equal(11, (int?)Assert.Single(host.Requests).Body!["max_tokens"]);
        request["model"] = "llmkiwi/unavailable";
        using var error = await host.PostAsync("/v1/chat/completions", request.ToJsonString(), Kiwi);
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Contains("invalid_request_error", await error.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Sference_maps_both_decision_contracts_with_ordered_scores_and_zero_output()
    {
        await using var host = await Start(r => r.Body!["questions"]!["level"] is null
            ? Json("""{"model":"org/Rank","answers":{"yes":{"type":"noul","noul":0.9}},"usage":{"input_tokens":8,"output_tokens":0}}""")
            : Json("""
                {"model":"org/Rank","answers":{"level":{"type":"score","score":0.8,"legend":{"0":"low","1":"high"},"probabilities":{"0":0.2,"1":0.8}},
                "route":{"type":"choice","choice":"a","confidence":1,"probabilities":{"a":1}}},"usage":{"input_tokens":12,"output_tokens":0}}
                """));
        using var openai = await host.PostAsync("/v1/decisions", """
            {"model":"sference/org/Rank","input":"ticket","questions":[{"name":"yes","type":"predicate","instructions":"Refund?"}]}
            """, Sference);
        var result = JsonNode.Parse(await Success(openai))!;
        Assert.Equal(8, (int?)result["usage"]!["total_tokens"]);
        Assert.Equal(0.9, (double?)result["answers"]![0]!["probability"]);
        Assert.Equal("noul", (string?)Assert.Single(host.Requests).Body!["questions"]!["yes"]!["type"]);
        using var sdk = await host.PostAsync("/api/decisions", """
            {"model":"sference/org/Rank","state":[{"type":"text","text":"ticket"}],"questions":{"level":{"type":"score","criteria":["low","high"]},
             "route":{"type":"choice","criteria":{"a":"billing"}}},"providerOptions":{"sference":{"images":["data:image/png;base64,YQ=="]}}}
            """, Sference);
        var answer = JsonNode.Parse(await Success(sdk))!;
        Assert.Equal("high", (string?)answer["providerMetadata"]!["sference"]!["answers"]!["level"]!["legend"]!["1"]);
        var body = host.Requests.Last().Body!;
        Assert.Equal("high", (string?)body["questions"]!["level"]!["criteria"]![1]);
        Assert.Single(body["images"]!.AsArray());
        Assert.All(host.Requests, r => Assert.Equal("/v1/decisions", r.Path));
    }

    [Fact]
    public async Task Sference_accepts_64_named_questions_and_inline_assets_but_rejects_65()
    {
        var questions = new JsonObject();
        var answers = new JsonObject();
        for (var i = 0; i < 64; i++)
        {
            questions[$"check{i}"] = new JsonObject { ["type"] = "boolean", ["instructions"] = "Valid?" };
            answers[$"check{i}"] = new JsonObject { ["type"] = "noul", ["noul"] = 0.6 };
        }
        await using var host = await Start(_ => Json(new JsonObject { ["model"] = "org/Rank", ["answers"] = answers }.ToJsonString()));
        var request = JsonNode.Parse("""
            {"model":"sference/org/Rank","state":[{"type":"text","text":"see receipt"}],
             "providerOptions":{"sference":{"assets":{"receipt":{"type":"image","format":"png","data_base64":"YQ=="}}}}}
            """)!;
        request["questions"] = questions;
        using var ok = await host.PostAsync("/api/decisions", request.ToJsonString(), Sference);
        Assert.Equal(64, JsonNode.Parse(await Success(ok))!["answers"]!.AsObject().Count);
        questions["extra"] = questions["check0"]!.DeepClone();
        using var rejected = await host.PostAsync("/api/decisions", request.ToJsonString(), Sference);
        Assert.False(rejected.IsSuccessStatusCode);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("YQ==", (string?)sent.Body!["assets"]!["receipt"]!["data_base64"]);
        Assert.Null(sent.Body["images"]);
    }

    [Fact]
    public async Task Invalid_modes_and_conflicting_decision_media_are_rejected_before_submission()
    {
        await using var host = await Start(Reply);
        foreach (var extra in new[] { "\"background\":true", "\"service_tier\":\"batch\"", "\"metadata\":{\"completion_window\":\"24h\"}" })
        {
            using var response = await host.PostAsync("/v1/responses", $$"""{"model":"sference/test","input":"x",{{extra}} }""", Sference);
            Assert.False(response.IsSuccessStatusCode);
        }
        using var conflict = await host.PostAsync("/v1/decisions", """
            {"model":"sference/org/Rank","input":"x","questions":[{"name":"yes","type":"predicate","instructions":"OK?"}],
             "images":["data:image/png;base64,YQ=="],"assets":{"x":{"type":"image","format":"png","data_base64":"YQ=="}}}
            """, Sference);
        Assert.False(conflict.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("cloud", 17)]
    [InlineData("cache", 0)]
    public async Task Speech_long_polls_and_downloads_without_credentials(string engine, int expected)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/tts" => Json("""{"id":"a","status":"queued","cost":100}"""),
            "/v1/jobs/a?wait=60" => Json($$"""{"id":"a","type":"tts","status":"done","engine":"{{engine}}","chars":17,"cost":17,"audio_url":"https://api.hostin.uz/v1/audio/a.mp3"}"""),
            "/v1/audio/a.mp3" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"hostinuz/tts/g-Charon","text":"hello","instructions":"cheerful","language":"en","providerOptions":{"hostinuz":{"fallback":false}}}
            """, Hostin, ("Idempotency-Key", "speech-123"));
        var body = JsonNode.Parse(await Success(response))!;
        Assert.Equal("AQID", (string?)body["audio"]!["base64"]);
        Assert.Equal(expected, (int?)body["usage"]!["cost"]);
        Assert.Null(body["providerMetadata"]?["gateway"]?["cost"]);
        Assert.Equal(engine, (string?)body["providerMetadata"]!["hostinuz"]!["engine"]);
        var requests = host.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.Equal("speech-123", requests[0].Headers["Idempotency-Key"]);
        Assert.Equal("g-Charon", (string?)requests[0].Body!["voice"]);
        Assert.Equal("cheerful", (string?)requests[0].Body!["style"]);
        Assert.Equal("en", (string?)requests[0].Body!["lang"]);
        Assert.False((bool?)requests[0].Body!["fallback"]);
        Assert.All(requests.Take(2), r => Assert.Equal("Bearer hv_fixture", r.Headers["Authorization"]));
        Assert.All(requests.Skip(1), r => Assert.False(r.Headers.ContainsKey("Idempotency-Key")));
        Assert.False(requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Transcription_preserves_native_result_and_maps_segments_but_not_words()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/stt" => Json("""{"id":"b","status":"running"}"""),
            "/v1/jobs/b?wait=60" => Json("""{"id":"b","status":"done","duration":1.25,"cost":23,"result_url":"https://api.hostin.uz/v1/stt/b.json"}"""),
            "/v1/stt/b.json" => Json("""{"text":"hello","segments":[{"start":0.25,"end":1.25,"text":"hello"}],"words":[{"unknown":5}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"hostinuz/stt","audio":"YWJj","mediaType":"audio/wav","timestampGranularities":["segment","word"]}
            """, Hostin);
        var body = JsonNode.Parse(await Success(response))!;
        Assert.Equal("hello", (string?)body["text"]);
        Assert.Equal(1.25, (double?)body["durationInSeconds"]);
        Assert.Equal(0.25, (double?)body["segments"]![0]!["startSecond"]);
        Assert.Null(body["words"]);
        Assert.Equal(5, (int?)body["response"]!["body"]!["words"]![0]!["unknown"]);
        Assert.Equal(23, (int?)body["usage"]!["cost"]);
        Assert.Null(body["providerMetadata"]?["gateway"]?["cost"]);
        Assert.Contains("audio.wav", host.Requests.First().RawBody);
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Transcription_link_is_passed_to_Hostin_and_srt_is_returned_verbatim()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/stt" => Json("""{"id":"b","status":"done","srt_url":"https://api.hostin.uz/v1/stt/b.srt"}"""),
            "/v1/stt/b.srt" => new(HttpStatusCode.OK) { Content = new StringContent("1\n00:00:00,000 --> 00:00:01,000\nhello") },
            _ => throw new InvalidOperationException(r.Path)
        });
        using var form = new MultipartFormDataContent { { new StringContent("hostinuz/stt"), "model" },
            { new StringContent("https://youtu.be/example"), "url" }, { new StringContent("srt"), "response_format" } };
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, Hostin);
        Assert.Equal("1\n00:00:00,000 --> 00:00:01,000\nhello", await Success(response));
        Assert.Contains("https://youtu.be/example", host.Requests.First().RawBody);
        Assert.DoesNotContain("filename", host.Requests.First().RawBody);
    }

    [Theory]
    [InlineData("error", "https://api.hostin.uz/v1/audio/a.mp3")]
    [InlineData("done", "https://other.example/v1/audio/a.mp3")]
    public async Task Failed_jobs_and_foreign_urls_never_trigger_downloads_or_account_calls(string status, string url)
    {
        await using var host = await Start(_ => Json($$$"""{"id":"a","status":"{{{status}}}","cost":7,"audio_url":"{{{url}}}","error":{"code":"failed","message":"hv_fixture"}}"""));
        using var response = await host.PostAsync("/v1/audio/speech", """{"model":"hostinuz/tts","input":"hello","voice":"ayol"}""", Hostin);
        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain("hv_fixture", await response.Content.ReadAsStringAsync());
        Assert.Equal("/v1/tts", Assert.Single(host.Requests).Path);
    }

    [Fact]
    public async Task Speech_chat_uses_the_selected_voice_and_inline_audio_without_inferring_cost()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/tts" => Json("""{"id":"clip","type":"tts","status":"done","chars":5,"audio_url":"https://api.hostin.uz/v1/audio/clip.mp3"}"""),
            "/v1/audio/clip.mp3" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/chat", Request("/api/chat", "hostinuz/tts/ayol", true).ToJsonString(), Hostin);
        var wire = await Success(response);
        Assert.Contains("synthesize_speech", wire);
        Assert.Contains("AQID", wire);
        Assert.DoesNotContain("\"cost\"", wire);
        Assert.Equal("ayol", (string?)host.Requests.First().Body!["voice"]);
    }

    [Fact]
    public async Task Chat_uses_the_existing_transcription_tool_without_estimating_a_charge()
    {
        await using var host = await Start(_ => Json("""{"id":"j","status":"done","text":"Transcribed clip","duration":1.5}"""));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"hostinuz/stt","messages":[{"id":"u","role":"user","parts":[{"type":"file","filename":"clip.wav","mediaType":"audio/wav","url":"data:audio/wav;base64,YWJjZGVmZ2g="}]}]}
            """, Hostin);
        var wire = await Success(response);
        Assert.Contains("transcribe_audio", wire);
        Assert.Contains("Transcribed clip", wire);
        Assert.DoesNotContain("\"cost\"", wire);
        Assert.Equal("/v1/stt", Assert.Single(host.Requests).Path);
    }
}
