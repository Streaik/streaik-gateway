using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Streaik.Gateway.Tests;

public class BlackboxElectronHubHostYourAITests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Speech = "/v1/audio/speech", Transcription = "/v1/audio/transcriptions";
    private const string Images = "/v1/images/generations", Edits = "/v1/images/edits";
    private const string Cloud = "cloud.blackbox.ai", Electron = "api.electronhub.ai", Host = "hostyourai.com", Blackbox = "api.blackbox.ai";
    private const string Agent = "blackbox/agent/codex/gpt-5.2-codex";
    private static readonly (string, string) BlackboxKey = ("X-Blackbox-Key", "test-blackbox-key");
    private static readonly (string, string) ElectronKey = ("X-ElectronHub-Key", "test-electron-key");
    private static readonly (string, string) HostKey = ("X-HostYourAI-Key", "test-hostyourai-key");

    [Fact]
    public async Task Discovery_maps_legacy_models_and_prices_and_isolates_credentials()
    {
        await using var host = await Start(request => request.Host switch
        {
            Blackbox => FixtureHost.Json("""{"data":[{"id":"blackboxai/Model","owned_by":"vendor"},{"id":"vendor/embedding-x","type":"embedding"}]}"""),
            Electron => FixtureHost.Json("""
                {"data":[{"id":"vendor/Model","name":"Model X","tokens":64000,"pricing":{"input":2,"output":4,"type":"per_million_tokens"}},
                {"id":"whisper-1","description":"Audio input"}]}
                """),
            Host => FixtureHost.Json("""{"data":[{"id":"vendor/Model","display_name":"Displayed","owned_by":"hosted"},{"id":""}]}"""),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", BlackboxKey, ElectronKey, HostKey);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("Model", (string?)models["blackbox/blackboxai/Model"]!["name"]);
        Assert.Contains(Agent, models.Keys);
        Assert.Contains("blackbox/blackbox-search", models.Keys);
        Assert.DoesNotContain("blackbox/vendor/embedding-x", models.Keys);
        Assert.Equal(64000, (int?)models["electronhub/vendor/Model"]!["context_window"]);
        Assert.Equal(0.000002m, (decimal?)models["electronhub/vendor/Model"]!["pricing"]!["input"]);
        Assert.Equal("transcription", (string?)models["electronhub/whisper-1"]!["type"]);
        Assert.Equal("Displayed", (string?)models["hostyourai/vendor/Model"]!["name"]);
        Assert.Equal(3, host.Requests.Count);
        foreach (var request in host.Requests)
        {
            Assert.Equal(request.Host == Host ? "/api/v1/models" : "/v1/models", request.Path);
            Auth(request, request.Host == Host ? HostKey : request.Host == Electron ? ElectronKey : BlackboxKey);
        }
    }

    [Theory]
    [InlineData("blackbox", Chat, false, "/chat/completions")]
    [InlineData("blackbox", Chat, true, "/chat/completions")]
    [InlineData("blackbox", Messages, false, Messages)]
    [InlineData("blackbox", Responses, true, Responses)]
    [InlineData("blackbox", Vercel, true, "/chat/completions")]
    [InlineData("electronhub", Chat, false, Chat)]
    [InlineData("electronhub", Messages, true, Messages)]
    [InlineData("electronhub", Responses, false, Responses)]
    [InlineData("electronhub", Responses, true, Responses)]
    [InlineData("electronhub", Vercel, true, Chat)]
    [InlineData("hostyourai", Chat, false, "/api/v1/chat/completions")]
    [InlineData("hostyourai", Messages, true, "/api/v1/messages")]
    [InlineData("hostyourai", Responses, false, "/api/v1/chat/completions")]
    [InlineData("hostyourai", Responses, true, "/api/v1/chat/completions")]
    [InlineData("hostyourai", Vercel, true, "/api/v1/chat/completions")]
    public async Task Text_routes_keep_the_native_protocol_or_use_the_expected_bridge(string provider, string route, bool stream, string upstream)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with
        { Path = request.Path switch { "/chat/completions" => Chat, var path when path.StartsWith("/api/", StringComparison.Ordinal) => path[4..], var path => path } }));
        var key = provider switch { "blackbox" => BlackboxKey, "electronhub" => ElectronKey, _ => HostKey };
        using var response = await host.PostAsync(route, TextBody(route, provider + "/vendor/Model", provider, stream), BlackboxKey, ElectronKey, HostKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal((provider switch { "blackbox" => Blackbox, "electronhub" => Electron, _ => Host }, upstream, stream), (sent.Host, sent.Path, sent.Stream));
        Auth(sent, key);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(9007199254740993L, (long?)sent.Body["future"]!["items"]![2]);
        if (upstream.EndsWith(Messages, StringComparison.Ordinal)) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        Assert.Null(sent.Body["authorization"]);
        if (route is not Vercel) Assert.Contains(route == Messages && stream ? "future_content" : "future_response", wire);
    }

    [Theory]
    [InlineData(Chat, false, "batch answer")]
    [InlineData(Chat, true, "stream answer")]
    [InlineData(Responses, false, "batch answer")]
    [InlineData(Responses, true, "stream answer")]
    [InlineData(Vercel, true, "stream answer")]
    public async Task Cloud_tasks_use_batch_or_sse_and_preserve_raw_events_and_terminal_metadata(string route, bool stream, string answer)
    {
        await using var host = await Start(TaskReply);
        using var response = await host.PostAsync(route, TextBody(route, Agent, "blackbox", stream), BlackboxKey, ElectronKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(answer, wire);
        Assert.Contains("futureFinal", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.DoesNotContain(BlackboxKey.Item2, wire);
        Assert.DoesNotContain("private-secret", wire);
        if (stream) Assert.Contains("futureProgress", wire);
        if (route == Vercel)
        {
            var progress = GatewayTests.ProviderProgress(wire, "blackbox");
            Assert.Contains(progress, part => (string?)part["type"] == "status"
                && (long?)part["data"]?["futureProgress"]?["number"] == 9007199254740993L);
            Assert.Contains(progress, part => (string?)part["type"] == "log"
                && (string?)part["data"]?["log"]?["message"] == answer);
            Assert.NotNull(GatewayTests.Part(wire, "finish")["messageMetadata"]?["providerMetadata"]?["blackbox"]);
        }
        if (route == Responses && stream) Assert.Contains("response.completed", wire);
        var create = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal("codex", (string?)create.Body!["selectedAgent"]);
        Assert.Equal("gpt-5.2-codex", (string?)create.Body["selectedModel"]);
        Assert.Equal("user: hi", (string?)create.Body["prompt"]);
        Assert.Equal(9007199254740993L, (long?)create.Body["future"]!["items"]![2]);
        Assert.Equal(stream, host.Requests.Any(request => request.Path.Contains("/stream?fromIndex=0&includeStatus=true", StringComparison.Ordinal)));
        Assert.All(host.Requests, request => { Assert.Equal(Cloud, request.Host); Auth(request, BlackboxKey); });
    }

    [Fact]
    public async Task Cloud_task_failure_and_cancellation_keep_the_native_terminal_behavior()
    {
        await using (var host = await Start(request => request.Path.EndsWith("/status", StringComparison.Ordinal)
            ? FixtureHost.Json("""{"status":"stopped","error":"Task was stopped"}""") : TaskReply(request)))
        {
            using var response = await host.PostAsync(Responses, TextBody(Responses, Agent, "blackbox", true), BlackboxKey);
            var wire = await GatewayTests.Success(response);
            Assert.Contains("response.failed", wire);
            Assert.Contains("blackbox_task_stopped", wire);
            Assert.DoesNotContain(host.Requests, request => request.Method == "PATCH");
        }

        var polling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cancellable = await Start(request =>
        {
            if (request.Method == "PATCH")
            {
                if ((string?)request.Body!["action"] == "stop" && request.Headers.GetValueOrDefault("Authorization") == "Bearer " + BlackboxKey.Item2)
                    stopped.TrySetResult();
                return FixtureHost.Json("{}");
            }
            if (!request.Path.EndsWith("/status", StringComparison.Ordinal)) return TaskReply(request);
            polling.TrySetResult();
            return FixtureHost.Json("""{"status":"running"}""");
        });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var call = new HttpRequestMessage(HttpMethod.Post, Chat) { Content = new StringContent(TextBody(Chat, Agent, "blackbox", false), Encoding.UTF8, "application/json") };
        call.Headers.TryAddWithoutValidation(BlackboxKey.Item1, BlackboxKey.Item2);
        var pending = cancellable.Client.SendAsync(call, cancellation.Token);
        await polling.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var response = await pending; });
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task HostYourAI_embeddings_preserve_raw_diagnostics_on_the_sdk_route()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal((Host, "/api/v1/embeddings"), (request.Host, request.Path));
            Auth(request, HostKey);
            var response = FixtureHost.Json("""{"data":[{"index":0,"embedding":[0.25,0.5]}],"model":"vec","usage":{"prompt_tokens":2,"total_tokens":2},"future":{"total":9007199254740993,"api_key":"test-hostyourai-key"}}""");
            response.Headers.TryAddWithoutValidation("x-request-id", "embedding-id");
            return response;
        });
        using var native = await host.PostAsync("/v1/embeddings", """{"model":"hostyourai/vec","input":"hi","hostyourai":{"authorization":"wrong","scale":{"v":null}}}""", HostKey);
        Assert.Equal("hostyourai/vec", (string?)(await Body(native))["model"]);
        using var sdk = await host.PostAsync("/api/embeddings", """{"model":"hostyourai/vec","values":["hi"],"providerOptions":{"hostyourai":{"scale":{"v":null}}}}""", HostKey);
        var body = await Body(sdk);
        Assert.Equal(0.25, (double?)body["embeddings"]![0]![0]);
        Assert.Equal(9007199254740993L, (long?)body["response"]!["body"]!["future"]!["total"]);
        Assert.Null(body["response"]!["body"]!["future"]!["api_key"]);
        var headers = body["response"]!["headers"]!.AsObject();
        Assert.Contains(headers, pair => pair.Key.Equals("x-request-id", StringComparison.OrdinalIgnoreCase) && (string?)pair.Value == "embedding-id");
        Assert.All(host.Requests, request => { Assert.NotNull(request.Body!["scale"]); Assert.Null(request.Body["authorization"]); });
    }

    [Theory]
    [InlineData("hostyourai", false)]
    [InlineData("hostyourai", true)]
    [InlineData("electronhub", false)]
    [InlineData("electronhub", true)]
    public async Task Speech_preserves_native_sse_or_wraps_batch_audio(string provider, bool sse)
    {
        const string audio = "AQIDBA==";
        await using var host = await Start(request => request.Stream
            ? FixtureHost.Sse($$"""{"type":"speech.audio.delta","audio":"{{audio}}"}""", """{"type":"speech.audio.done","usage":{"input_tokens":2,"output_tokens":3}}""")
            : new HttpResponseMessage { Content = new ByteArrayContent(Convert.FromBase64String(audio)) { Headers = { ContentType = new("audio/wav") } } });
        var key = provider == "hostyourai" ? HostKey : ElectronKey;
        using var response = await host.PostAsync(Speech, $$"""{"model":"{{provider}}/tts","input":"hi","voice":"v","response_format":"wav","stream_format":"{{(sse ? "sse" : "audio")}}","{{provider}}":{"stream_format":"bad","input":"bad","future":{"value":false} } }""", key);
        if (sse)
        {
            var wire = await GatewayTests.Success(response);
            Assert.Contains(audio, wire);
            Assert.Contains("speech.audio.done", wire);
            if (provider == "hostyourai") Assert.Contains("input_tokens", wire);
        }
        else Assert.Equal(Convert.FromBase64String(audio), await response.Content.ReadAsByteArrayAsync());
        var sent = Assert.Single(host.Requests);
        Auth(sent, key);
        Assert.Equal(provider == "hostyourai" ? "/api/v1/audio/speech" : Speech, sent.Path);
        Assert.Equal(sse && provider == "hostyourai" ? "sse" : "audio", (string?)sent.Body!["stream_format"]);
        Assert.Equal("hi", (string?)sent.Body["input"]);
        Assert.False((bool?)sent.Body["future"]!["value"]);
    }

    [Fact]
    public async Task ElectronHub_image_edit_and_streamed_generation_preserve_metadata_and_never_authenticate_asset_downloads()
    {
        await using var host = await Start(request => request.Host == Electron
            ? FixtureHost.Json("""
                {"data":[{"b64_json":"AQID","diagnostic":{"counter":9007199254740993}},{"url":"https://assets.example.com/image.png?token=asset-private"}],
                 "created":12,"future":{"api_key":"test-electron-key","enabled":false}}
                """)
            : new HttpResponseMessage { Content = new ByteArrayContent([4, 5, 6]) { Headers = { ContentType = new("image/png") } } });
        using var edit = new MultipartFormDataContent();
        edit.Add(new StringContent("electronhub/img"), "model");
        edit.Add(new StringContent("edit"), "prompt");
        edit.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image[]", "fixture.png");
        edit.Add(new StringContent("""{"future":{"n":9007199254740993},"model":"bad","image[]":"bad","stream":true}"""), "electronhub");
        using var edited = await host.PostFormAsync(Edits, edit, ElectronKey);
        var metadata = (await Body(edited))["providerMetadata"]!["electronhub"]!;
        Assert.Equal(9007199254740993L, (long?)metadata["data"]![0]!["diagnostic"]!["counter"]);
        Assert.Null(metadata["future"]!["api_key"]);
        var sentEdit = Assert.Single(host.Requests);
        Auth(sentEdit, ElectronKey);
        Assert.Contains("fixture.png", sentEdit.RawBody);
        Assert.Contains("9007199254740993", sentEdit.RawBody);
        Assert.DoesNotContain("bad", sentEdit.RawBody);

        using var generated = await host.PostAsync(Images, """{"model":"electronhub/img","prompt":"draw","stream":true,"n":2,"electronhub":{"future":{"null":null}}}""", ElectronKey);
        var wire = await GatewayTests.Success(generated);
        Assert.Equal(2, wire.Split("event: image_generation.completed", StringSplitOptions.None).Length - 1);
        Assert.Contains("BAUG", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.DoesNotContain("asset-private", wire);
        var asset = Assert.Single(host.Requests, request => request.Host == "assets.example.com");
        Assert.False(asset.Headers.ContainsKey("Authorization"));
        var generation = Assert.Single(host.Requests, request => request.Path == Images);
        Assert.False((bool?)generation.Body!["stream"]);
        Assert.NotNull(generation.Body["future"]);
    }

    [Fact]
    public async Task ElectronHub_transcription_preserves_batch_metadata_and_supports_the_two_chat_and_native_stream_wrappers()
    {
        await using var host = await Start(request => request.Path == Transcription
            ? FixtureHost.Json("""{"text":"transcript fixture","duration":1.25,"nested":{"number":9007199254740993,"authorization":"test-electron-key"}}""")
            : throw new InvalidOperationException(request.Path));
        using var nativeForm = new MultipartFormDataContent();
        nativeForm.Add(new StringContent("electronhub/whisper-1"), "model");
        nativeForm.Add(new StringContent("true"), "stream");
        nativeForm.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var native = await host.PostFormAsync(Transcription, nativeForm, ElectronKey);
        var events = await GatewayTests.Success(native);
        Assert.Contains("transcript.text.delta", events);
        Assert.Contains("transcript.text.done", events);

        using var sdk = await host.PostAsync("/api/transcriptions", """{"model":"electronhub/whisper-1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"electronhub":{"file":"bad","future":{"v":9007199254740993}}}}""", ElectronKey);
        var transcript = await Body(sdk);
        Assert.Equal("transcript fixture", (string?)transcript["text"]);
        Assert.Equal(9007199254740993L, (long?)transcript["providerMetadata"]!["electronhub"]!["nested"]!["number"]);
        Assert.Null(transcript["providerMetadata"]!["electronhub"]!["nested"]!["authorization"]);

        using var web = await host.PostAsync(Vercel, """
            {"id":"fixture","model":"electronhub/whisper-1","messages":[{"id":"user","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, ElectronKey);
        var wire = await GatewayTests.Success(web);
        Assert.Contains("transcript fixture", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, request =>
        {
            Auth(request, ElectronKey);
            Assert.DoesNotContain("name=stream", request.RawBody);
            Assert.DoesNotContain("bad", request.RawBody);
        });
    }

    [Fact]
    public async Task Unsupported_capabilities_and_invalid_agent_ids_do_not_contact_upstream()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request"));
        using var video = await host.PostAsync("/api/videos", """{"model":"electronhub/video","prompt":"hi"}""", ElectronKey);
        Assert.Equal(HttpStatusCode.BadRequest, video.StatusCode);
        using var agent = await host.PostAsync(Chat, TextBody(Chat, "blackbox/agent/codex", "blackbox", false), BlackboxKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, agent.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static string TextBody(string route, string model, string provider, bool stream)
    {
        const string native = """{"future":{"items":[null,false,9007199254740993]},"model":"bad","stream":false,"authorization":"bad","selectedAgent":"bad"}""";
        return route switch
        {
            Responses => $$"""{"model":"{{model}}","input":"hi","stream":{{stream.ToString().ToLowerInvariant()}},"{{provider}}":{{native}}}""",
            Vercel => $$"""{"id":"fixture","model":"{{model}}","messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"hi"}]}],"providerMetadata":{"{{provider}}":{{native}}} }""",
            _ => $$"""{"model":"{{model}}","messages":[{"role":"user","content":"hi"}],"max_tokens":40,"stream":{{stream.ToString().ToLowerInvariant()}},"{{provider}}":{{native}}}"""
        };
    }

    private static HttpResponseMessage TaskReply(FixtureHost.UpstreamRequest request) => (request.Method, request.Path) switch
    {
        ("POST", "/api/tasks") => FixtureHost.Json("""{"task":{"id":"task-1"},"taskUrl":"https://cloud.blackbox.ai/task-1?token=private-secret","api_key":"test-blackbox-key"}"""),
        ("GET", "/api/tasks/task-1/status") => FixtureHost.Json("""{"status":"completed","futureFinal":{"counter":9007199254740993}}"""),
        ("GET", "/api/tasks/task-1") => FixtureHost.Json("""{"task":{"id":"task-1","followupMessages":[{"text":"batch answer"}]}}"""),
        ("GET", "/api/tasks/task-1/stream?fromIndex=0&includeStatus=true") => new HttpResponseMessage
        {
            Content = new StringContent("""
                event: status
                data: {"status":"running","futureProgress":{"number":9007199254740993}}

                event: log
                data: {"index":0,"log":{"message":"stream answer","contentType":"agentResponse"}}

                event: complete
                data: {"status":"completed"}

                """, Encoding.UTF8, "text/event-stream")
        },
        _ => throw new InvalidOperationException(request.Method + " " + request.Path)
    };

    private static void Auth(FixtureHost.UpstreamRequest request, (string, string) key)
    {
        Assert.Equal("Bearer " + key.Item2, request.Headers["Authorization"]);
        foreach (var header in new[] { BlackboxKey, ElectronKey, HostKey }) Assert.False(request.Headers.ContainsKey(header.Item1));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, blackboxElectronHubHostYourAI: true);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
