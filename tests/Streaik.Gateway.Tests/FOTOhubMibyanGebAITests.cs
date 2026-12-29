using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.FOTOhub;
using Streaik.Providers.GebAI;
using Streaik.Providers.Mibyan;

namespace Streaik.Gateway.Tests;

public sealed class FOTOhubMibyanGebAITests
{
    private static readonly (string Name, string Value) Foto = ("x-fotohub-key", "fh_live_fixture");
    private static readonly (string Name, string Value) Geb = ("x-gebai-key", "geb_live_fixture");
    private static readonly (string Name, string Value) Mibyan = ("x-mibyan-key", "mbn_test_fixture");
    private const string Catalog = """
        {"data":[{"id":"mibyan-4.1","owned_by":"mibyan","pricing":{"prompt":"0.00000075","completion":"0.00000375"}},
         {"id":"author/text","owned_by":"author","context_length":200000,"pricing":{"prompt":"0.000001","completion":"0.000005","input_cache_read":"0.0000001"}}]}
        """;
    private const string FotoCatalog = """
        {"models":[{"id":"gpt-6-luna","category":"chat","input_price_per_1k_tokens":0.0001,"output_price_per_1k_tokens":0.0005},
         {"id":"seedream-5-0-260128","category":"image","price_unit":"image","request_price":0.05},
         {"id":"seedance-2-0-mini","category":"video","pricing_type":"request","price_unit":"second","request_price":0.2},
         {"id":"ocr","category":"image"},{"id":"retired","category":"chat","is_active":false}]}
        """;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddFOTOhub().AddMibyan().AddGebAI(),
            additionalHttpClients: ["fotohub", "fotohub-assets", "mibyan", "gebai"]);

    private static HttpResponseMessage Asset(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discovery_separates_public_prices_from_key_scoped_availability(bool enabled)
    {
        await using var host = await Start(r => (r.Host, r.Path) switch
        {
            ("apis.fotohub.app", "/v1/models") => FixtureHost.Json(FotoCatalog),
            ("api.gebai.ca", "/v2/models") => FixtureHost.Json("""{"data":[{"id":"geb-v8-awq","context_window":32768,"capabilities":{"vision":true}}]}"""),
            ("api.mibyanai.com", "/api/public/v1/models") => FixtureHost.Json(Catalog),
            ("api.mibyanai.com", "/v1/models") => FixtureHost.Json(enabled ? """{"data":[{"id":"mibyan-4.1"}]}""" : """{"data":[]}"""),
            _ => FixtureHost.Reply(r)
        });
        using var response = await host.GetAsync("/v1/models", Foto, Geb, Mibyan);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        JsonNode One(string id) => Assert.Single(models, m => (string?)m!["id"] == id)!;
        Assert.Equal(enabled ? 1 : 0, models.Count(m => (string?)m!["id"] == "mibyan/mibyan-4.1"));
        Assert.Equal(200000, (int?)One("mibyan/author/text")["context_window"]);
        Assert.Equal(32768, (int?)One("gebai/geb-v8-awq")["context_window"]);
        Assert.Equal("video", (string?)One("fotohub/seedance-2-0-mini")["type"]);
        Assert.Equal(0.0000001m, (decimal?)One("fotohub/gpt-6-luna")["pricing"]!["input"]);
        Assert.Equal(0.0000005m, (decimal?)One("fotohub/gpt-6-luna")["pricing"]!["output"]);
        Assert.Equal(0.0000001m, (decimal?)One("mibyan/author/text")["pricing"]!["input_cache_read"]);
        Assert.DoesNotContain(models, m => (string?)m!["id"] is "fotohub/ocr" or "fotohub/retired");
        Assert.Equal(new[] { "speech", "transcription" }, models.Where(m => (string?)m!["id"] == "fotohub/grok").Select(m => (string?)m!["type"]).Order());
        Assert.All(host.Requests.Where(r => r.Host == "apis.fotohub.app" || r.Path == "/api/public/v1/models"), r => Assert.False(r.Headers.ContainsKey("Authorization")));
        Assert.Contains(host.Requests, r => r.Host == "api.gebai.ca" && r.Headers["Authorization"] == "Bearer " + Geb.Value);
        Assert.Contains(host.Requests, r => r.Host == "api.mibyanai.com" && r.Path == "/v1/models" && r.Headers["Authorization"] == "Bearer " + Mibyan.Value);
    }

    [Fact]
    public async Task Foto_image_chat_routes_by_catalog_preserving_native_options()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json(FotoCatalog),
            "/v1/ai/generate/image" => FixtureHost.Json("""{"images":[{"url":"https://assets.example.com/image"}],"cost_usd":0.03}"""),
            "/image" => Asset("image/png"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"fotohub/seedream-5-0-260128","messages":[{"role":"user","parts":[{"type":"text","text":"boat"}]}],
             "providerMetadata":{"fotohub":{"aspect_ratio":"4:3","image_size":"2K"}}}
            """, Foto);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("AQID", stream);
        Assert.Contains("\"cost\":0.03", stream);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("4:3", (string?)sent.Body!["aspect_ratio"]);
        Assert.Equal("2K", (string?)sent.Body["image_size"]);
    }

    [Theory]
    [InlineData("fotohub/gpt-6-luna", "/v1/responses")]
    [InlineData("fotohub/gpt-6-luna", "/v1/messages")]
    [InlineData("gebai/geb-v8-awq", "/v1/responses")]
    [InlineData("gebai/geb-v8-awq", "/v1/messages")]
    public async Task Compatible_routes_use_only_the_verified_chat_endpoint(string model, string path)
    {
        var foto = model.StartsWith("fotohub/", StringComparison.Ordinal);
        await using var host = await Start(_ => FixtureHost.Json(foto
            ? """{"id":"c","model":"gpt-6-luna","choices":[{"index":0,"message":{"role":"assistant","content":"Hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":5,"total_tokens":13},"cost_usd":0.02}"""
            : """{"id":"c","model":"geb-v8-awq","choices":[{"index":0,"message":{"role":"assistant","content":"Hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":5,"total_tokens":13}}"""));
        using var response = await host.PostAsync(path, path == "/v1/responses"
            ? $$"""{"model":"{{model}}","input":"Hi","max_output_tokens":64}"""
            : $$"""{"model":"{{model}}","messages":[{"role":"user","content":"Hi"}],"max_tokens":64}""", foto ? Foto : Geb);
        var result = await GatewayTests.Success(response);
        Assert.Contains("Hello", result);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(foto ? "/v1/ai/chat/completions" : "/v2/chat/completions", sent.Path);
        if (foto)
        {
            Assert.Equal(64, (int?)sent.Body!["max_tokens"]);
            Assert.Contains("\"cost\":0.02", result);
        }
        else Assert.DoesNotContain("\"cost\"", result);
    }

    [Fact]
    public async Task Geb_chat_retains_opt_in_options_partial_and_usage_metadata_without_a_price()
    {
        await using var host = await Start(r => FixtureHost.Sse(
            """{"model":"geb-v8-awq","choices":[{"index":0,"delta":{"content":"Hello"}}]}""",
            """{"choices":[],"x_geb_partial":{"complete":false,"reason":"stalled"}}""",
            """{"choices":[{"index":0,"delta":{},"finish_reason":"length"}],"conversation_id":"thread1"}""",
            """{"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":5,"total_tokens":13,"completion_tokens_details":{"reasoning_tokens":3}}}""", "[DONE]"));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"gebai/geb-v8-awq","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"gebai":{"geb_tools":["web_search"],"conversation_id":"new","locale":"ar"}}}
            """, Geb);
        var stream = await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v2/chat/completions", sent.Path);
        Assert.Equal("web_search", (string?)sent.Body!["geb_tools"]![0]);
        Assert.True((bool?)sent.Body["stream_options"]!["include_usage"]);
        Assert.Contains("thread1", stream);
        Assert.Contains("x_geb_partial", stream);
        Assert.Contains("reasoning_tokens", stream);
        Assert.DoesNotContain("\"cost\"", stream);
    }

    [Fact]
    public async Task Geb_buffered_error_after_keepalive_is_not_a_completion()
    {
        await using var host = await Start(_ => FixtureHost.Json("""  {"error":{"code":"empty_answer","message":"Empty answer"}}"""));
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"gebai/geb","messages":[{"role":"user","content":"Hi"}]}""", Geb);
        Assert.False(response.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"model":"mibyan/author/text","messages":[{"role":"user","content":"Hi"}],"provider":{"zdr":true}}""")]
    [InlineData("/v1/responses", """{"model":"mibyan/author/text","input":"Hi","provider":{"zdr":true}}""")]
    [InlineData("/v1/messages", """{"model":"mibyan/author/text","messages":[{"role":"user","content":"Hi"}],"max_tokens":30}""")]
    public async Task Mibyan_routes_native_requests_and_estimates_from_live_per_token_prices(string path, string body)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/public/v1/models" => FixtureHost.Json(Catalog),
            "/v1/chat/completions" => FixtureHost.Json("""{"id":"chat1","model":"author/text","choices":[{"index":0,"message":{"role":"assistant","content":"OK"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}}"""),
            "/v1/responses" => FixtureHost.Json("""{"id":"resp1","object":"response","model":"author/text","status":"completed","output":[],"usage":{"input_tokens":10,"output_tokens":2,"total_tokens":12}}"""),
            "/v1/messages" => FixtureHost.Json("""{"id":"msg1","type":"message","model":"author/text","role":"assistant","content":[{"type":"text","text":"OK"}],"stop_reason":"end_turn","usage":{"input_tokens":10,"output_tokens":2,"cache_read_input_tokens":0}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(path, body, Mibyan);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(path, sent.Path);
        Assert.Equal("Bearer " + Mibyan.Value, sent.Headers["Authorization"]);
        Assert.Equal("author/text", (string?)sent.Body!["model"]);
        if (path != "/v1/messages") Assert.True((bool?)sent.Body["provider"]!["zdr"]);
        Assert.Equal(0.00002m, (decimal?)result["metadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task Geb_replays_function_results_and_never_enables_hosted_tools_implicitly()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"id":"c","model":"geb-v8-awq","choices":[{"index":0,"message":{"role":"assistant","content":"Done"},"finish_reason":"stop"}]}"""));
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"gebai/geb-v8-awq","messages":[{"role":"user","content":"Check"},
             {"role":"assistant","content":null,"tool_calls":[{"id":"tc1","type":"function","function":{"name":"check","arguments":"{}"}}]},
             {"role":"tool","tool_call_id":"tc1","content":"ok"}],"gebai":{"conversation_id":"thread1","geb_acceptance":{"version":1,"rules":[]}}}
            """, Geb);
        _ = await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests).Body!;
        Assert.Equal("tc1", (string?)sent["messages"]![1]!["tool_calls"]![0]!["id"]);
        Assert.Equal("tc1", (string?)sent["messages"]![2]!["tool_call_id"]);
        Assert.Equal("thread1", (string?)sent["conversation_id"]);
        Assert.Null(sent["geb_tools"]);
    }

    [Fact]
    public async Task Mibyan_api_chat_reads_the_short_native_responses_stream()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/api/public/v1/models" => FixtureHost.Json(Catalog),
            "/v1/responses" => FixtureHost.Sse(
                """{"type":"response.output_text.delta","response_id":"resp1","delta":"Hello","sequence_number":0}""",
                """{"type":"response.completed","response":{"id":"resp1","status":"completed","model":"mibyan-4.1","usage":{"input_tokens":100,"output_tokens":20,"total_tokens":120}}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"mibyan/mibyan-4.1","messages":[{"role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"mibyan":{"provider":{"allow_fallbacks":false}}}}
            """, Mibyan);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("text-delta", stream);
        Assert.Contains("\"cost\":0.00015", stream);
        Assert.DoesNotContain("\"type\":\"error\"", stream);
        var body = Assert.Single(host.Requests, r => r.Method == "POST").Body!;
        Assert.False((bool?)body["provider"]!["allow_fallbacks"]);
        Assert.Null(body["previous_response_id"]);
        Assert.Null(body["background"]);
    }

    [Fact]
    public async Task Mibyan_price_lookup_failure_does_not_fail_a_completion()
    {
        await using var host = await Start(r => r.Path == "/api/public/v1/models"
            ? FixtureHost.Json("""{"error":{"message":"Unavailable"}}""", HttpStatusCode.ServiceUnavailable)
            : FixtureHost.Json("""{"id":"c","model":"mibyan-4.1","choices":[{"index":0,"message":{"role":"assistant","content":"Hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":5,"total_tokens":13}}"""));
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"mibyan/mibyan-4.1","messages":[{"role":"user","content":"Hi"}]}""", Mibyan);
        var result = await GatewayTests.Success(response);
        Assert.Contains("prompt_tokens", result);
        Assert.DoesNotContain("\"cost\"", result);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Mibyan_no_usage_does_not_trigger_a_catalog_request_or_invent_a_charge()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync("/v1/chat/completions", """{"model":"mibyan/mibyan-4.1","messages":[{"role":"user","content":"Hi"}]}""", Mibyan);
        Assert.DoesNotContain("\"cost\"", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Foto_chat_keeps_usage_only_frames_and_only_numeric_cost(bool stream)
    {
        await using var host = await Start(r => r.Stream ? FixtureHost.Sse(
            """{"model":"gpt-6-luna","choices":[{"index":0,"delta":{"content":"Hi"},"finish_reason":"stop"}]}""",
            """{"model":"gpt-6-luna","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":5,"total_tokens":13},"billing":{"cost_usd":0.123,"balance_usd":50}}""", "[DONE]")
            : FixtureHost.Json("""{"id":"c","model":"gpt-6-luna","served_model":"gpt-6-luna","choices":[{"index":0,"message":{"role":"assistant","content":"Hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":5,"total_tokens":13},"cost_usd":0,"billing":{"cost_usd":0.123,"balance_usd":50},"currency":"USD"}"""));
        using var response = await host.PostAsync(stream ? "/api/chat" : "/v1/chat/completions", stream
            ? """{"model":"fotohub/gpt-6-luna","messages":[{"role":"user","parts":[{"type":"text","text":"Hi"}]}]}"""
            : """{"model":"fotohub/gpt-6-luna","messages":[{"role":"user","content":"Hi"}]}""", Foto);
        var result = await GatewayTests.Success(response);
        Assert.Equal("/v1/ai/chat/completions", Assert.Single(host.Requests).Path);
        Assert.Contains(stream ? "\"cost\":0.123" : "\"cost\":0", result);
        Assert.DoesNotContain("_usd", result);
        Assert.DoesNotContain("currency", result);
        Assert.Contains("13", result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Foto_inline_images_preserve_final_usage_and_never_forward_credentials_to_assets(bool queued)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/ai/generate/image" when queued => FixtureHost.Json("""{"job_id":"j1","status":"processing","poll_url":"https://invalid.example/j1","cost_usd":0.1}""", HttpStatusCode.Accepted),
            "/v1/ai/generate/image/j1" => FixtureHost.Json("""{"status":"completed","cost_usd":0.05,"images":["https://assets.example.com/image"]}"""),
            "/v1/ai/generate/image" => FixtureHost.Json("""{"cost_usd":0.05,"usage":{"generated_images":1},"images":[{"url":"https://assets.example.com/image"}]}"""),
            "/image" => Asset("image/png"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/images", """{"model":"fotohub/seedream-5-0-260128","prompt":"draw","n":2}""", Foto);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Contains("AQID", (string)result["images"]![0]!);
        Assert.Equal(0.05m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(2, (int?)host.Requests.First().Body!["num_images"]);
        Assert.All(host.Requests.Where(r => r.Path.StartsWith("/v1/")), r => Assert.Equal("apis.fotohub.app", r.Host));
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("grok", "/v1/ai/generate/speech", "synthesize_speech")]
    [InlineData("fotohub-music", "/v1/ai/generate/music", "audio_generation")]
    [InlineData("elevenlabs-sfx-v3", "/v1/ai/generate/sfx", "audio_generation")]
    public async Task Foto_chat_media_uses_the_existing_audio_tool(string model, string path, string tool)
    {
        await using var host = await Start(r => r.Path == "/clip" ? Asset("audio/mpeg") : FixtureHost.Json("""{"audio_url":"https://assets.example.com/clip","cost_usd":0.03}"""));
        using var response = await host.PostAsync("/api/chat", $$"""{"model":"fotohub/{{model}}","messages":[{"role":"user","parts":[{"type":"text","text":"Hello"}]}]}""", Foto);
        var stream = await GatewayTests.Success(response);
        Assert.Equal(path, host.Requests.First().Path);
        Assert.Contains(tool, stream);
        Assert.Contains("AQID", stream);
        Assert.Contains("\"cost\":0.03", stream);
    }

    [Fact]
    public async Task Foto_binary_speech_maps_headers_to_usage_and_cost_only()
    {
        await using var host = await Start(_ =>
        {
            var result = Asset("audio/mpeg");
            result.Headers.Add("X-Cost-USD", "0.016");
            result.Headers.Add("X-Characters", "5");
            return result;
        });
        using var response = await host.PostAsync("/api/speech", """{"model":"fotohub/tts/polly","text":"Hello","voice":"Ola"}""", Foto);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(0.016m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(5, (int?)result["usage"]!["characters_processed"]);
        Assert.DoesNotContain("X-Cost", result.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/ai/tts/polly/synthesize", sent.Path);
        Assert.Equal("Ola", (string?)sent.Body!["voice_id"]);
        Assert.Equal("Hello", (string?)sent.Body["text"]);
        Assert.Null(sent.Body["model"]);
    }

    [Theory]
    [InlineData("/api/transcriptions", """{"model":"fotohub/grok","audio":"https://media.example.com/test.mp3","mediaType":"audio/mpeg"}""")]
    [InlineData("/v1/audio/transcriptions", """{"model":"fotohub/grok","audio_url":"https://media.example.com/test.mp3"}""")]
    public async Task Foto_transcription_surfaces_preserve_measured_minutes_and_word_times(string path, string body)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"text":"Hi","language":"en","duration":1.2,"minutes_billed":1,"cost_usd":0.006,"words":[{"text":"Hi","start":0.1,"end":1.1}]}"""));
        using var response = await host.PostAsync(path, body, Foto);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(1, (int?)result["providerMetadata"]!["fotohub"]!["minutes_billed"]);
        Assert.Equal(0.006m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(0.1, (double?)result["words"]![0]![path == "/api/transcriptions" ? "startSecond" : "start"]);
    }

    [Fact]
    public async Task Foto_grok_audio_file_selects_url_transcription_and_preserves_word_times()
    {
        await using var host = await Start(r => FixtureHost.Json("""{"text":"Hello","language":"en","duration":1.2,"minutes_billed":1,"cost_usd":0.006,"words":[{"text":"Hello","start":0.1,"end":1.1}]}"""));
        using var response = await host.PostAsync("/api/chat", """{"model":"fotohub/grok","messages":[{"role":"user","parts":[{"type":"file","mediaType":"audio/mpeg","url":"https://media.example.com/test.mp3"}]}]}""", Foto);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("transcribe_audio", stream);
        Assert.Contains("minutes_billed", stream);
        Assert.Contains("words", stream);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/ai/transcribe", sent.Path);
        Assert.Equal("https://media.example.com/test.mp3", (string?)sent.Body!["audio_url"]);
        using var invalid = await host.PostAsync("/api/transcriptions", """{"model":"fotohub/default","audio":"AQID","mediaType":"audio/mpeg"}""", Foto);
        Assert.False(invalid.IsSuccessStatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Foto_video_refund_does_not_reuse_the_initial_charge()
    {
        await using var host = await Start(r => r.Method == "POST"
            ? FixtureHost.Json("""{"status":"queued","job_id":"job-2","cost_usd":0.25}""", HttpStatusCode.Accepted)
            : FixtureHost.Json("""{"status":"failed","error":"Render failed","refunded":true}"""));
        using var start = await host.PostAsync("/api/videos", """{"model":"fotohub/seedance-2-0-mini","prompt":"boat"}""", Foto);
        var operation = (string)JsonNode.Parse(await GatewayTests.Success(start))!["operation"]!;
        using var status = await host.GetAsync("/api/videos/" + operation, Foto);
        var result = JsonNode.Parse(await GatewayTests.Success(status))!;
        Assert.Equal("error", (string?)result["status"]);
        Assert.True((bool?)result["providerMetadata"]!["fotohub"]!["refunded"]);
        Assert.Equal(0m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task Foto_video_uses_the_second_unit_not_the_request_pricing_type()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json(FotoCatalog),
            "/v1/ai/generate/video" => FixtureHost.Json("""{"status":"queued","job_id":"job-3"}""", HttpStatusCode.Accepted),
            "/v1/ai/generate/video/job-3" => FixtureHost.Json("""{"status":"completed","duration":5,"video_url":"https://assets.example.com/movie"}"""),
            "/movie" => Asset("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/chat", """{"model":"fotohub/seedance-2-0-mini","messages":[{"role":"user","parts":[{"type":"text","text":"boat"}]}]}""", Foto);
        var result = await GatewayTests.Success(response);
        Assert.Contains("\"cost\":1", result);
        Assert.Contains("AQID", result);
    }

    [Fact]
    public async Task Foto_video_preserves_submission_charge_through_the_existing_operation()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/ai/generate/video" => FixtureHost.Json("""{"status":"queued","job_id":"job-1","cost_usd":0.25}""", HttpStatusCode.Accepted),
            "/v1/ai/generate/video/job-1" => FixtureHost.Json("""{"status":"completed","video_url":"https://assets.example.com/movie"}"""),
            "/movie" => Asset("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync("/api/videos", """{"model":"fotohub/seedance-2-0-mini","prompt":"boat","duration":5}""", Foto);
        var operation = (string)JsonNode.Parse(await GatewayTests.Success(start))!["operation"]!;
        using var status = await host.GetAsync("/api/videos/" + operation, Foto);
        var result = JsonNode.Parse(await GatewayTests.Success(status))!;
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal(0.25m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
    }
}
