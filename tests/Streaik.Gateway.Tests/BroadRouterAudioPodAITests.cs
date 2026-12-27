using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.AudioPodAI;
using Streaik.Providers.BroadRouter;

namespace Streaik.Gateway.Tests;

public sealed class BroadRouterAudioPodAITests
{
    private const string BroadKey = "fixture-broadnet";
    private const string AudioKey = "fixture-audiopod";
    private const string Voices = "/api/v1/voice/voice-profiles?include_public=true&is_public=true&skip=0&limit=50";
    private const string PublicVoice = """{"voices":[{"voice_id":"voice-1","name":"Aura","engines":["audiosonic","gemini_tts"]}],"total":1,"hasMore":false}""";
    private const string Upload = "/api/v1/transcription/transcribe-upload";
    private const string Status = "/api/v1/transcription/jobs/41";
    private const string Transcript = """
        {"job_id":41,"detected_language":"en","total_duration":2.5,"confidence_score":0.9,
         "segments":[{"text":"Hello.","start":0,"end":2.5,"speaker_label":"SPEAKER_00","words":[{"word":"Hello.","probability":0.98,"start":0,"end":1}]}],
         "speakers":[{"label":"SPEAKER_00"}]}
        """;

    [Fact]
    public async Task Discovery_joins_catalog_and_does_not_expose_private_voices_by_default()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"broadnet/glm-5.3"},{"id":"broadnet/cohere-transcribe"},{"id":"broadnet/translate"},{"id":"broadnet/decider-1"}]}"""),
            "/pricing.json" => FixtureHost.Json("""{"models":[{"id":"broadnet/glm-5.3","kind":"chat","modalities":["text"],"context_length":8192,"input_per_m":2,"output_per_m":8,"cached_input_per_m":0.25}]}"""),
            "/api/v1/voice/tts-engines" => FixtureHost.Json("""{"default_engine":"gemini_tts","engines":[{"id":"audiosonic","label":"AudioSonic"},{"id":"gemini_tts","label":"Gemini TTS"}]}"""),
            Voices => FixtureHost.Json("""{"voices":[{"voice_id":"voice-1","name":"Aura","engines":["gemini_tts"]}],"hasMore":true,"total":51}"""),
            "/api/v1/voice/voice-profiles?include_public=true&is_public=true&skip=50&limit=50" => FixtureHost.Json("""
                {"voices":[{"voice_id":"voice-2","name":"Sage","engines":["audiosonic"]},{"voice_id":"private","is_public":false}],"hasMore":false,"total":51}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models");
        var models = (await Read(response))["data"]!.AsArray();
        JsonNode Entry(string id) => Assert.Single(models, model => (string?)model!["id"] == id)!;
        Assert.Equal(0.000002m, (decimal?)Entry("broadrouter/broadnet/glm-5.3")["pricing"]!["input"]);
        Assert.Equal("transcription", (string?)Entry("broadrouter/broadnet/cohere-transcribe")["type"]);
        Assert.Equal("translate", (string?)Entry("broadrouter/broadnet/translate")["tags"]![0]);
        Assert.Equal("decision", (string?)Entry("broadrouter/broadnet/decider-latest")["type"]);
        Assert.Equal("speech", (string?)Entry("audiopodai/gemini_tts/voice-1")["type"]);
        Assert.Equal("speech", (string?)Entry("audiopodai/audiosonic/voice-2")["type"]);
        Assert.Equal("transcription", (string?)Entry("audiopodai/premium-diarized")["type"]);
        Assert.DoesNotContain("private", models.ToJsonString());
        Assert.DoesNotContain(host.Requests, r => r.Path.Contains("is_public=false", StringComparison.Ordinal));
        Assert.All(host.Requests.Where(r => r.Path.Contains("voice-profiles", StringComparison.Ordinal)), r => Assert.Equal(AudioKey, r.Headers["X-API-Key"]));
        Assert.All(host.Requests.Where(r => r.Path is "/api/v1/voice/tts-engines" or "/pricing.json"), r =>
        {
            Assert.False(r.Headers.ContainsKey("X-API-Key"));
            Assert.False(r.Headers.ContainsKey("Authorization"));
        });
    }

    [Fact]
    public async Task BroadNet_native_chat_preserves_stream_tool_reasoning_image_and_usage()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("Bearer " + BroadKey, request.Headers["Authorization"]);
            Assert.Equal("broadnet/qwen3.8-27b", (string?)request.Body!["model"]);
            Assert.Equal("xhigh", (string?)request.Body["reasoning_effort"]);
            Assert.True((bool?)request.Body["stream_options"]!["include_usage"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)request.Body["messages"]![0]!["content"]![1]!["image_url"]!["url"]);
            Assert.Equal("lookup", (string?)request.Body["tools"]![0]!["function"]!["name"]);
            var response = FixtureHost.Sse(
                """{"id":"b1","object":"chat.completion.chunk","created":1,"model":"broadnet/qwen3.8-27b","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"Checking"},"finish_reason":null}]}""",
                """{"id":"b1","object":"chat.completion.chunk","created":1,"model":"broadnet/qwen3.8-27b","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""",
                """{"id":"b1","object":"chat.completion.chunk","created":1,"model":"broadnet/qwen3.8-27b","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":4,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":5},"completion_tokens_details":{"reasoning_tokens":3}}}""",
                "[DONE]");
            response.Headers.Add("X-Request-ID", "broad-request-1");
            return response;
        });
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"broadrouter/broadnet/qwen3.8-27b","stream":true,"stream_options":{"include_usage":true},"reasoning_effort":"xhigh",
             "messages":[{"role":"user","content":[{"type":"text","text":"Check this"},{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}],
             "tool_choice":"auto","tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}
            """, ("x-broadrouter-key", "untrusted"));
        var stream = await GatewayTests.Success(response);
        Assert.Equal("broad-request-1", Assert.Single(response.Headers.GetValues("X-Request-ID")));
        foreach (var token in new[] { "reasoning_content", "tool_calls", "cached_tokens", "reasoning_tokens", "[DONE]" }) Assert.Contains(token, stream);
    }

    [Fact]
    public async Task BroadNet_truncated_sse_is_not_reported_as_successful_completion()
    {
        await using var host = await Start(_ => FixtureHost.Sse("""
            {"id":"b1","object":"chat.completion.chunk","created":1,"model":"broadnet/glm-5.3","choices":[{"index":0,"delta":{"content":"partial"},"finish_reason":"stop"}]}
            """));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = new StringContent("""
            {"model":"broadrouter/broadnet/glm-5.3","stream":true,"messages":[{"role":"user","content":"Read"}]}
            """, System.Text.Encoding.UTF8, "application/json") };
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var stream = await response.Content.ReadAsStringAsync();
        Assert.Contains("partial", stream);
        // The Gateway closes the downstream stream after an error frame, not a successful finish.
        Assert.Contains("The upstream stream ended unexpectedly.", stream);
    }

    [Fact]
    public async Task BroadNet_translate_frames_batch_on_compatibility_chat()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.False((bool?)request.Body!["stream"]);
            Assert.Null(request.Body["stream_options"]);
            Assert.Equal("target: fr", request.Body["messages"]![0]!["content"]!.GetValue<string>());
            return FixtureHost.Json("""
                {"id":"b2","object":"chat.completion","created":1,"model":"broadnet/translate","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"Bonjour"}}],"usage":{"prompt_tokens":5,"completion_tokens":0,"total_tokens":5}}
                """);
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"broadrouter/broadnet/translate","messages":[{"id":"s","role":"system","parts":[{"type":"text","text":"target: fr"}]},{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}
            """);
        Assert.Contains("Bonjour", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task BroadNet_keeps_structured_output_and_retry_diagnostics()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("json_schema", (string?)request.Body!["response_format"]!["type"]);
            Assert.Equal("answer", (string?)request.Body["response_format"]!["json_schema"]!["name"]);
            var failure = FixtureHost.Json("""{"error":{"code":"rate_limited","message":"This key is busy."}}""", HttpStatusCode.TooManyRequests);
            failure.Headers.Add("X-Request-ID", "broad-retry");
            failure.Headers.RetryAfter = new(TimeSpan.FromSeconds(1));
            return failure;
        });
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"broadrouter/broadnet/glm-5.3","messages":[{"role":"user","content":"Read"}],
             "response_format":{"type":"json_schema","json_schema":{"name":"answer","strict":true,"schema":{"type":"object"}}}}
            """);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
        Assert.Equal("broad-retry", Assert.Single(response.Headers.GetValues("X-Request-ID")));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task BroadNet_compatibility_transcription_uses_scoped_language()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.Contains("broadnet/cohere-transcribe", request.RawBody);
            Assert.Contains("\r\n\r\nen\r\n", request.RawBody);
            return FixtureHost.Json("""{"text":"Hello."}""");
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"broadrouter/broadnet/cohere-transcribe","providerMetadata":{"broadrouter":{"language":"en"}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/mpeg","url":"data:audio/mpeg;base64,AQID"}]}]}
            """);
        var result = await GatewayTests.Success(response);
        Assert.Contains("transcribe_audio", result);
        Assert.Contains("Hello.", result);
    }

    [Theory]
    [InlineData("/v1/decisions", """{"model":"broadrouter/broadnet/decider-latest","input":"Evidence","questions":[{"type":"predicate","name":"flag","instructions":"Flag?"}]}""")]
    [InlineData("/api/decisions", """{"model":"broadrouter/broadnet/decider-latest","state":[{"type":"text","text":"Evidence"}],"questions":{"flag":{"type":"boolean","instructions":"Flag?"}}}""")]
    public async Task BroadNet_decider_routes_preserve_concrete_version_and_usage(string path, string body)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/decisions", request.Path);
            Assert.Equal("broadnet/decider-latest", (string?)request.Body!["model"]);
            Assert.Equal("Evidence", (string?)request.Body["input"]);
            Assert.Equal("predicate", (string?)request.Body["questions"]![0]!["type"]);
            return FixtureHost.Json("""
                {"model":"broadnet/decider-1","answers":[{"type":"predicate","name":"flag","probability":0.99}],"usage":{"input_tokens":106,"output_tokens":1,"total_tokens":107}}
                """);
        });
        using var response = await host.PostAsync(path, body);
        var result = await GatewayTests.Success(response);
        Assert.Contains("broadnet/decider-1", result);
        Assert.Contains("106", result);
        Assert.Contains("0.99", result);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task BroadNet_uses_batch_multipart_and_requires_language_for_multilingual()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.Equal("Bearer " + BroadKey, request.Headers["Authorization"]);
            Assert.Contains("name=language", request.RawBody);
            Assert.Contains("broadnet/cohere-transcribe-arabic", request.RawBody);
            Assert.Contains("\r\n\r\nar\r\n", request.RawBody);
            Assert.DoesNotContain("name=response_format", request.RawBody);
            return FixtureHost.Json("""{"text":"مرحباً"}""");
        });
        using var invalid = await host.PostFormAsync("/v1/audio/transcriptions", Form("broadrouter/broadnet/cohere-transcribe"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(host.Requests);
        using var reply = await host.PostFormAsync("/v1/audio/transcriptions", Form("broadrouter/broadnet/cohere-transcribe-arabic"));
        Assert.Equal("مرحباً", (string?)(await Read(reply))["text"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AudioPod_private_clone_access_is_an_explicit_host_scope(bool allowed)
    {
        await using var host = await Start(request => request.Path switch
        {
            Voices => FixtureHost.Json(PublicVoice),
            "/api/v1/voice/voice-profiles?voice_type=CUSTOM&is_public=false&skip=0&limit=50" when allowed => FixtureHost.Json("""
                {"voices":[{"voice_id":"clone-1","is_custom":true,"is_public":false,"name":"Private"}],"hasMore":false}
                """),
            "/api/v1/voice/voices/clone-1/generate" when allowed => Admission(),
            "/api/v1/voice/tts-jobs/41/status" when allowed => FixtureHost.Json("""{"status":"completed","output_url":"https://assets.example.com/clip.wav?signature=secret"}"""),
            "/clip.wav?signature=secret" when allowed => Audio(request),
            _ => throw new InvalidOperationException(request.Path)
        }, allowed);
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"audiopodai/tts/clone-1","input":"Fixture","response_format":"wav"}
            """);
        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.NotFound, response.StatusCode);
        if (allowed)
        {
            Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
            Assert.DoesNotContain("engine=", Assert.Single(host.Requests, r => r.Method == "POST").RawBody);
        }
        else Assert.DoesNotContain(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task AudioPod_speech_downloads_audio_and_timestamp_sidecar_without_credentials()
    {
        await using var host = await Start(request =>
        {
            switch (request.Path)
            {
                case Voices: return FixtureHost.Json(PublicVoice);
                case "/api/v1/voice/voices/voice-1/generate":
                    Assert.Equal(AudioKey, request.Headers["X-API-Key"]);
                    Assert.Equal("application/x-www-form-urlencoded", request.ContentType);
                    var fields = Uri.UnescapeDataString(request.RawBody!);
                    Assert.Contains("engine=audiosonic", fields);
                    Assert.Contains("generation_params={\"delivery_mode\":\"stable\",\"timestamp_type\":\"word\"}", fields);
                    Assert.Contains("language=en", fields);
                    Assert.Contains("input_text=[warm]+Hello", fields);
                    return Admission();
                case "/api/v1/voice/tts-jobs/41/status":
                    return FixtureHost.Json("""{"status":"completed","total_duration":2.5,"output_url":"https://assets.example.com/clip.wav?signature=secret","timestamps_url":"https://assets.example.com/timing.json?signature=secret"}""");
                case "/clip.wav?signature=secret": return Audio(request);
                case "/timing.json?signature=secret":
                    Assert.False(request.Headers.ContainsKey("X-API-Key"));
                    return FixtureHost.Json("""{"type":"word","tokens":[{"text":"Hello","start":0,"end":0.8}]}""");
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"audiopodai/audiosonic/voice-1","text":"[warm] Hello","outputFormat":"wav","language":"en","providerOptions":{
              "audiopodai":{"generation_params":{"delivery_mode":"stable","timestamp_type":"word"},"x-api-key":"spoof"}}}
            """);
        var result = await Read(response);
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        Assert.Equal("Hello", (string?)result["providerMetadata"]!["audiopodai"]!["timestamps"]!["tokens"]![0]!["text"]);
        Assert.DoesNotContain("signature", result.ToJsonString());
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Theory]
    [InlineData("/api/transcriptions")]
    [InlineData("/v1/audio/transcriptions")]
    [InlineData("/api/chat")]
    public async Task AudioPod_batch_upload_returns_final_transcript_and_native_details(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(AudioKey, request.Headers["X-API-Key"]);
            switch (request.Path)
            {
                case Upload:
                    Assert.Contains("name=files", request.RawBody);
                    Assert.Contains("premium-diarized", request.RawBody);
                    Assert.Contains("enable_word_timestamps", request.RawBody);
                    return Admission();
                case Status: return FixtureHost.Json("""{"status":"COMPLETED"}""");
                case Status + "/transcript?format=json": return FixtureHost.Json(Transcript);
                default: throw new InvalidOperationException(request.Path);
            }
        });
        var response = route switch
        {
            "/api/chat" => await host.PostAsync(route, """
                {"model":"audiopodai/premium-diarized","providerMetadata":{"audiopodai":{"enable_word_timestamps":true}},
                 "messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"video/mp4","url":"data:video/mp4;base64,AQID"}]}]}
                """),
            "/api/transcriptions" => await host.PostAsync(route, """
                {"model":"audiopodai/premium-diarized","audio":"data:audio/wav;base64,AQID","providerOptions":{"audiopodai":{"enable_word_timestamps":true}}}
                """),
            _ => await host.PostFormAsync(route, Form("audiopodai/premium-diarized", ("enable_word_timestamps", "true")))
        };
        using (response)
        {
            var result = await GatewayTests.Success(response);
            Assert.Contains("Hello.", result);
            Assert.Contains("SPEAKER_00", result);
            Assert.Contains("0.98", result);
            Assert.DoesNotContain("job_id", result);
        }
        Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.DoesNotContain(host.Requests, r => r.Method == "DELETE");
    }

    [Fact]
    public async Task AudioPod_failed_job_does_not_retry_submission_or_return_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            Upload => Admission(),
            Status => FixtureHost.Json($$"""{"status":"FAILED","error_message":"Failed for {{AudioKey}}"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", Form("audiopodai/standard"));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain(AudioKey, await response.Content.ReadAsStringAsync());
        Assert.Equal(new[] { Upload, Status }, host.Requests.Select(r => r.Path));
        Assert.DoesNotContain("model_type", host.Requests.First().RawBody);
    }

    [Fact]
    public async Task AudioPod_cancellation_stops_waiting_for_a_submitted_job()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request =>
        {
            Assert.Equal(Upload, request.Path);
            var admitted = Admission();
            admitted.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
            started.TrySetResult();
            return admitted;
        });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/audio/transcriptions") { Content = Form("audiopodai/standard") };
        var pending = host.Client.SendAsync(request, cancellation.Token);
        await started.Task.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.Equal(Upload, Assert.Single(host.Requests).Path);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler, bool privateClones = false)
        => FixtureHost.StartAsync(handler, configure: services => services.AddBroadRouter().AddAudioPodAI(privateClones),
            additionalHttpClients: ["broadrouter", "audiopodai", "audiopodai-assets"], headerAuth: false,
            configureHost: builder =>
            {
                builder.Configuration["Providers:broadrouter:ApiKey"] = BroadKey;
                builder.Configuration["Providers:audiopodai:ApiKey"] = AudioKey;
                builder.Configuration["Providers:openai:ApiKey"] = "";
                builder.Configuration["Providers:anthropic:ApiKey"] = "";
            });

    private static HttpResponseMessage Admission()
    {
        var reply = FixtureHost.Json("""{"job_id":41,"status":"PENDING"}""");
        reply.Headers.RetryAfter = new(TimeSpan.Zero);
        return reply;
    }

    private static HttpResponseMessage Audio(FixtureHost.UpstreamRequest request)
    {
        Assert.False(request.Headers.ContainsKey("X-API-Key"));
        Assert.False(request.Headers.ContainsKey("Authorization"));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } } };
    }

    private static MultipartFormDataContent Form(string model, params (string Key, string Value)[] fields)
    {
        var form = new MultipartFormDataContent { { new StringContent(model), "model" } };
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        foreach (var (key, value) in fields) form.Add(new StringContent(value), key);
        return form;
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
