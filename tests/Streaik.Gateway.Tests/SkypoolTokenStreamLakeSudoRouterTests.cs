using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class SkypoolTokenStreamLakeSudoRouterTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Sudo = "sudorouter";
    private const string Future = """{"list":[1,null,{"on":true}]}""";

    [Fact]
    public async Task Discovery_keeps_public_static_and_credentialed_catalogs_distinct()
    {
        await using var host = await Start(request => request.Host switch
        {
            "a.skypool.xyz" when request.Path == "/v1/models" => FixtureHost.Json("""
                {"data":[{"id":"vendor/sky","name":"Sky","context_length":32000,"max_output_tokens":8000,"owned_by":"vendor"}]}
                """),
            "api.sudorouter.ai" when request.Path == "/v1/models" => FixtureHost.Json("""
                {"data":[{"id":"vendor/chat"},{"id":"vendor/whisper-v3"},{"id":"vendor/flux-2"},{"id":"vendor/veo-3"},
                         {"id":"vendor/voice","type":"tts"},{"id":"vendor/embedding"}]}
                """),
            _ => throw new InvalidOperationException(request.Host + request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var publiclyListed = (await Body(anonymous))["data"]!.AsArray();
        Assert.DoesNotContain(publiclyListed, model => Id(model).StartsWith("streamlake/") || Id(model).StartsWith("sudorouter/"));
        using var configured = await host.GetAsync("/v1/models", Key("skypooltoken"), Key("streamlake"), Key(Sudo));
        var listed = (await Body(configured))["data"]!.AsArray();
        var sky = Assert.Single(listed, m => Id(m) == "skypooltoken/vendor/sky")!;
        Assert.Equal("Sky", (string?)sky["name"]);
        Assert.Equal(32000, (int?)sky["context_window"]);
        Assert.Equal(8000, (int?)sky["max_tokens"]);
        Assert.Contains(listed, m => Id(m) == "streamlake/minimax-m2.1");
        foreach (var (model, type) in new[] { ("chat", "language"), ("whisper-v3", "transcription"), ("flux-2", "image"), ("veo-3", "video"), ("voice", "speech") })
            Assert.Contains(listed, m => Id(m) == $"sudorouter/vendor/{model}" && (string?)m!["type"] == type);
        Assert.DoesNotContain(listed, m => Id(m) == "sudorouter/vendor/embedding");
        Assert.All(host.Requests.Where(request => request.Host == "a.skypool.xyz"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
        Assert.Equal("Bearer fixture-sudorouter", Assert.Single(host.Requests, request => request.Host == "api.sudorouter.ai").Headers["Authorization"]);
    }

    public static IEnumerable<object[]> TextCases()
    {
        foreach (var provider in new[] { "skypooltoken", "streamlake", Sudo })
            foreach (var route in new[] { Chat, Responses, Messages, Vercel })
                foreach (var stream in route == Vercel ? new[] { true } : new[] { false, true })
                    yield return [provider, route, stream];
    }

    [Theory]
    [MemberData(nameof(TextCases))]
    public async Task Text_routes_keep_native_options_and_response_metadata(string provider, string route, bool stream)
    {
        var upstreamRoute = provider == Sudo && route is Responses or Messages ? route : Chat;
        await using var host = await Start(request => request.Path == "/v1/models" ? FixtureHost.Reply(request)
            : FixtureHost.Reply(request with { Path = upstreamRoute }));
        var payload = GatewayTests.Request(route, provider + "/vendor/Model", stream);
        var options = JsonNode.Parse($$"""{"future_request":{{Future}},"model":"forged","stream":{{(!stream).ToString().ToLowerInvariant()}},"authorization":"forged"}""");
        if (route == Vercel) payload["providerMetadata"] = new JsonObject { [provider] = options };
        else payload[provider] = options;

        using var response = await host.PostAsync(route, payload.ToJsonString(), route == Messages
            ? [Key(provider), ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta")]
            : [Key(provider)]);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains(upstreamRoute == Messages && stream ? "future_content" : "future_response", output);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(provider switch { "skypooltoken" => "a.skypool.xyz", "streamlake" => "vanchin.streamlake.ai", _ => "api.sudorouter.ai" }, sent.Host);
        Assert.Equal(provider == "streamlake" ? "/api/gateway/v1/endpoints/chat/completions" : upstreamRoute, sent.Path);
        Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"] ?? false);
        Assert.Equal(Future, sent.Body["future_request"]!.ToJsonString());
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
        if (upstreamRoute == Messages) Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        else Assert.False(sent.Headers.ContainsKey("anthropic-beta"));
    }

    [Theory]
    [InlineData("skypooltoken")]
    [InlineData("streamlake")]
    [InlineData(Sudo)]
    public async Task Vercel_chat_replays_native_tool_call_metadata(string provider)
    {
        await using var host = await Start(request => request.Path == "/v1/models" ? FixtureHost.Reply(request) :
            request.Body!["messages"]!.AsArray().Any(message => (string?)message?["role"] == "tool") ? FixtureHost.Reply(request with { Path = Chat }) : FixtureHost.Sse("""
                {"id":"turn","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_lookup","type":"function","function":{"name":"lookup","arguments":"{"}}]}}]}
                """, """
                {"id":"turn","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"}","vendor_function":true},"native_tool":{"stamp":[null,7]}}]},"finish_reason":"tool_calls"}]}
                """, "[DONE]"));
        var payload = GatewayTests.Request(Vercel, provider + "/vendor/Model", true);
        payload["tools"] = JsonNode.Parse("""[{"name":"lookup","inputSchema":{"type":"object"}}]""");
        using var first = await host.PostAsync(Vercel, payload.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(first);
        var call = GatewayTests.Part(wire, "tool-input-available");
        var approval = GatewayTests.Part(wire, "tool-approval-request");
        Assert.Contains("native_tool", call["providerMetadata"]!.ToJsonString());
        payload["messages"]!.AsArray().Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
        {
            ["type"] = "dynamic-tool", ["state"] = "output-available", ["toolCallId"] = "call_lookup", ["toolName"] = "lookup",
            ["input"] = call["input"]?.DeepClone(), ["output"] = "found", ["callProviderMetadata"] = call["providerMetadata"]?.DeepClone(),
            ["approval"] = new JsonObject { ["id"] = approval["approvalId"]?.DeepClone(), ["approved"] = true, ["signature"] = approval["signature"]?.DeepClone() }
        }) });
        using var replay = await host.PostAsync(Vercel, payload.ToJsonString(), Key(provider));
        Assert.Contains("hello", await GatewayTests.Success(replay));
        var sent = host.Requests.Last(request => request.Method == "POST").Body!["messages"]!.AsArray();
        Assert.Contains(sent, message => (string?)message?["role"] == "tool" && (string?)message?["tool_call_id"] == "call_lookup");
        var upstreamTool = Assert.Single(sent, message => message?["tool_calls"] is not null)!["tool_calls"]![0]!;
        Assert.Equal("[null,7]", upstreamTool["native_tool"]?["stamp"]?.ToJsonString());
        Assert.True((bool?)upstreamTool["function"]?["vendor_function"]);
    }

    [Theory]
    [InlineData("image", "/v1/images/generations", """{"type":"text","text":"draw"}""", "AQID")]
    [InlineData("speech", "/v1/audio/speech", """{"type":"text","text":"say it"}""", "AQID")]
    [InlineData("transcription", "/v1/audio/transcriptions", """{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}""", "heard")]
    public async Task Vercel_chat_routes_SudoRouter_media_using_the_catalog(string type, string endpoint, string part, string output)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json($$"""{"data":[{"id":"vendor/opaque","type":"{{type}}"}]}"""),
            "/v1/images/generations" => FixtureHost.Json("""{"data":[{"b64_json":"AQID"}]}"""),
            "/v1/audio/speech" => Binary("audio/wav"),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"heard"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Vercel, $$"""
            {"model":"sudorouter/vendor/opaque","messages":[{"id":"u","role":"user","parts":[{{part}}]}]}
            """, Key(Sudo));
        var wire = await GatewayTests.Success(response);
        Assert.Contains(output, wire);
        Assert.Contains("tool-output-available", wire);
        Assert.Equal(endpoint, Assert.Single(host.Requests, request => request.Method == "POST").Path);
    }

    [Fact]
    public async Task SudoRouter_images_keep_native_options_and_normalize_inline_and_hosted_results()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/images/generations" => FixtureHost.Json($$"""{"data":[{"url":"https://assets.example.com/image.png","image_trace":{{Future}}}],"image_vendor":true}"""),
            "/v1/images/edits" => FixtureHost.Json($$"""{"data":[{"b64_json":"data:image/png;base64,AQID"}],"image_trace":{{Future}}}"""),
            "/image.png" => Binary("image/png"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var create = await host.PostAsync("/v1/images/generations", $$"""
            {"model":"sudorouter/flux-2","prompt":"draw","stream":true,"sudorouter":{"native":{{Future}},"prompt":"forged","stream":true} }
            """, Key(Sudo));
        var images = await GatewayTests.Success(create);
        Assert.Contains("image_generation.completed", images);
        Assert.Contains("AQID", images);
        Assert.Contains("image_trace", images);
        var generate = Assert.Single(host.Requests, request => request.Path == "/v1/images/generations");
        Assert.Equal("b64_json", (string?)generate.Body!["response_format"]);
        Assert.Equal("draw", (string?)generate.Body["prompt"]);
        Assert.Null(generate.Body["stream"]);
        Assert.Equal(Future, generate.Body["native"]!.ToJsonString());
        Assert.Empty(Assert.Single(host.Requests, request => request.Host == "assets.example.com").Headers);

        using var editForm = new MultipartFormDataContent();
        editForm.Add(new StringContent("sudorouter/flux-2"), "model");
        editForm.Add(new StringContent("adjust"), "prompt");
        editForm.Add(new StringContent($$"""{"native":{{Future}},"authorization":"forged"}"""), Sudo);
        AddFile(editForm, "image[]", "image/png", "sample.png");
        using var edit = await host.PostFormAsync("/v1/images/edits", editForm, Key(Sudo));
        var result = await Body(edit);
        Assert.Equal("AQID", (string?)result["data"]![0]!["b64_json"]);
        Assert.Equal(Future, result["providerMetadata"]![Sudo]!["image_trace"]!.ToJsonString());
        var sent = Assert.Single(host.Requests, request => request.Path == "/v1/images/edits");
        Assert.StartsWith("multipart/form-data", sent.ContentType);
        Assert.Contains("sample.png", sent.RawBody);
        Assert.Contains(Future, sent.RawBody);
        Assert.DoesNotContain("forged", sent.RawBody);
    }

    [Fact]
    public async Task SudoRouter_speech_and_transcription_preserve_batch_and_OpenAI_streaming_surfaces()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/speech" => Binary("audio/wav"),
            "/v1/audio/transcriptions" => FixtureHost.Json($$"""
                {"text":"hello","duration":1.25,"language":"en","segments":[{"text":"hello","start":0,"end":1.25}],"voice_trace":{{Future}}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var speech = await host.PostAsync("/api/speech", $$"""
            {"model":"sudorouter/tts-1","text":"hello","voice":"alloy","providerOptions":{"sudorouter":{"native":{{Future}} } } }
            """, Key(Sudo));
        var spoken = await Body(speech);
        Assert.Equal("AQID", (string?)spoken["audio"]!["base64"]);
        Assert.NotNull(spoken["providerMetadata"]![Sudo]);
        Assert.Equal(Future, host.Requests.Last().Body!["native"]!.ToJsonString());

        using var speechStream = await host.PostAsync("/v1/audio/speech", """
            {"model":"sudorouter/tts-1","input":"hello","voice":"alloy","stream_format":"sse"}
            """, Key(Sudo));
        var sse = await GatewayTests.Success(speechStream);
        Assert.Contains("AQID", sse);
        Assert.Contains("speech.audio.done", sse);
        Assert.Null(host.Requests.Last().Body!["stream_format"]);

        using var transcript = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"sudorouter/whisper-1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"sudorouter":{"native":{{Future}} } } }
            """, Key(Sudo));
        var text = await Body(transcript);
        Assert.Equal("hello", (string?)text["text"]);
        Assert.Equal(Future, text["providerMetadata"]![Sudo]!["voice_trace"]!.ToJsonString());
        Assert.Contains(Future, host.Requests.Last().RawBody);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("sudorouter/whisper-1"), "model");
        form.Add(new StringContent("true"), "stream");
        AddFile(form, "file", "audio/wav", "sample.wav");
        using var streamed = await host.PostFormAsync("/v1/audio/transcriptions", form, Key(Sudo));
        var streamedText = await GatewayTests.Success(streamed);
        Assert.Contains("transcript.text.done", streamedText);
        Assert.Contains("hello", streamedText);
        Assert.DoesNotContain("name=stream", host.Requests.Last().RawBody);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SudoRouter_video_polls_statelessly_and_only_downloads_on_success(bool success)
    {
        var poll = 0;
        await using var host = await Start(request => (request.Method, request.Path) switch
        {
            ("POST", "/v1/video/generations") => FixtureHost.Json("""{"task_id":"task-1","created_vendor":true}"""),
            ("GET", "/v1/video/generations/task-1") when Interlocked.Increment(ref poll) == 1 => FixtureHost.Json("""{"data":{"status":"RUNNING","progress":42}}"""),
            ("GET", "/v1/video/generations/task-1") when success => FixtureHost.Json($$"""
                {"data":{"status":"SUCCESS","output":{"url":"https://assets.example.com/result.mp4?token=private"},"trace":{{Future}} } }
                """),
            ("GET", "/v1/video/generations/task-1") => FixtureHost.Json("""{"data":{"status":"FAILURE","error":"provider rejected the job"}}"""),
            ("GET", "/result.mp4?token=private") => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var start = await host.PostAsync("/api/videos", $$"""
            {"model":"sudorouter/veo-3","prompt":"move","duration":5,"image":{"type":"file","mediaType":"image/png","data":"AQID"},
             "providerOptions":{"sudorouter":{"task_id":"forged","native":{{Future}} } } }
            """, Key(Sudo));
        var job = await Body(start);
        Assert.True((bool?)job["providerMetadata"]![Sudo]!["created_vendor"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("5", (string?)sent.Body!["duration"]);
        Assert.Equal("AQID", (string?)sent.Body["image"]);
        Assert.Null(sent.Body["task_id"]);
        Assert.Equal(Future, sent.Body["native"]!.ToJsonString());
        var path = "/api/videos/" + (string?)job["operation"];
        using var pending = await host.GetAsync(path, Key(Sudo));
        Assert.Equal(42, (int?)(await Body(pending))["providerMetadata"]![Sudo]!["data"]!["progress"]);
        using var complete = await host.GetAsync(path, Key(Sudo));
        var result = await GatewayTests.Success(complete);
        if (success)
        {
            Assert.Contains("AQID", result);
            Assert.Contains("trace", result);
            Assert.DoesNotContain("token=private", result);
            Assert.Empty(Assert.Single(host.Requests, request => request.Host == "assets.example.com").Headers);
        }
        else
        {
            Assert.Contains("provider rejected the job", result);
            Assert.DoesNotContain(host.Requests, request => request.Host == "assets.example.com");
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, configure: services => services.AddSkypoolToken().AddStreamLake().AddSudoRouter(),
            additionalHttpClients: ["skypooltoken", "streamlake", Sudo, "sudorouter-assets"]);

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");
    private static string Id(JsonNode? model) => (string?)model?["id"] ?? "";
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
    { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };

    private static void AddFile(MultipartFormDataContent form, string name, string mime, string fileName)
        => form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } }, name, fileName);
}
