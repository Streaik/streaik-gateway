using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class FredGPTProtoFastRouterTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string FastHost = "api.fastrouter.ai", FastPath = "/api/v1";
    private const string Native = """{"flags":[false,null,9007199254740993]}""";
    private const string FastCatalog = """
        {"data":[{"id":"fastrouter/auto","name":"Native Auto","architecture":{"output_modalities":["text"]}},
            {"id":"vendor/Text","context_length":32768},{"id":"vendor/Paint","architecture":{"output_modalities":["image"]}},
            {"id":"vendor/Speak","architecture":{"output_modalities":["audio"]},"models_extra_params":{"category":["Text to Speech"]}},
            {"id":"vendor/Listen","architecture":{"input_modalities":["audio"],"output_modalities":["text"]}},
            {"id":"vendor/Video","architecture":{"output_modalities":["video"]}},
            {"id":"vendor/Vector","architecture":{"output_modalities":["vector"]}},
            {"id":"vendor/Mixed","architecture":{"output_modalities":["image","text"]}},
            {"id":"vendor/Audio","architecture":{"output_modalities":["audio"]},"models_extra_params":{"category":["Audio Generation"]}},
            {"id":"vendor/Disabled","is_active":false}]}
        """;

    [Fact]
    public async Task Models_use_static_and_live_sources_without_rewriting_native_ids()
    {
        await using var host = await Start();
        using var response = await host.GetAsync("/v1/models", Key("fred"), Key("gptproto"), Key("fastrouter"));
        var rows = (await Read(response))["data"]!.AsArray();
        Assert.Contains(rows, item => (string?)item?["id"] == "fred/deepseek-v4-flash");
        Assert.Contains(rows, item => (string?)item?["id"] == "fred/deepseek-v4-pro");
        Assert.Contains(rows, item => (string?)item?["id"] == "gptproto/vendor/Text" && (string?)item?["owned_by"] == "upstream");
        Assert.Contains(rows, item => (string?)item?["id"] == "fastrouter/auto" && (string?)item?["type"] == "language");
        Assert.Contains(rows, item => (string?)item?["id"] == "fastrouter/vendor/Listen" && (string?)item?["type"] == "transcription");
        Assert.Contains(rows, item => (string?)item?["id"] == "fastrouter/vendor/Speak" && (string?)item?["type"] == "speech");
        Assert.Contains(rows, item => (string?)item?["id"] == "fastrouter/vendor/Vector" && (string?)item?["type"] == "embedding");
        Assert.DoesNotContain(rows, item => (string?)item?["id"] == "fastrouter/vendor/Audio" && (string?)item?["type"] == "speech");
        Assert.DoesNotContain(rows, item => (string?)item?["id"] == "fastrouter/fastrouter/auto");
        Assert.Equal(2, rows.Count(item => (string?)item?["id"] == "fastrouter/vendor/Mixed"));
        Assert.DoesNotContain(rows, item => (string?)item?["id"] == "fastrouter/vendor/Disabled");
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    public async Task Auto_alias_uses_the_native_router_id(string route)
    {
        await using var host = await Start();
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "fastrouter/auto", false).ToJsonString(), Key("fastrouter"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Equal("fastrouter/auto", (string?)Assert.Single(host.Requests).Body!["model"]);
    }

    [Theory]
    [InlineData("fred", Chat, Chat, false)]
    [InlineData("fred", Responses, Chat, true)]
    [InlineData("fred", Messages, Chat, false)]
    [InlineData("fred", Vercel, Chat, true)]
    [InlineData("gptproto", Chat, Chat, true)]
    [InlineData("gptproto", Responses, Responses, false)]
    [InlineData("gptproto", Responses, Responses, true)]
    [InlineData("gptproto", Messages, Messages, false)]
    [InlineData("gptproto", Messages, Messages, true)]
    [InlineData("gptproto", Vercel, Chat, true)]
    [InlineData("fastrouter", Chat, Chat, false)]
    [InlineData("fastrouter", Responses, Responses, true)]
    [InlineData("fastrouter", Messages, Messages, false)]
    [InlineData("fastrouter", Vercel, Chat, true)]
    public async Task Text_routes_keep_native_payloads_and_existing_bridges(string provider, string route, string upstream, bool stream)
    {
        await using var host = await Start();
        var model = provider == "fred" ? "deepseek-v4-flash" : "vendor/Text";
        var request = GatewayTests.Request(route, $"{provider}/{model}", stream);
        var metadata = new JsonObject { ["native_context"] = JsonNode.Parse(Native), ["model"] = "wrong", ["stream"] = !stream, ["authorization"] = "wrong" };
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [provider] = metadata };
        else request[provider] = metadata;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider), ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(stream && upstream == Messages ? "future_content" : "future_response", wire);
        var outbound = Assert.Single(host.Requests, item => item.Method == "POST");
        Assert.Equal(provider switch { "fred" => "api.fredcode.net", "gptproto" => "gptproto.com", _ => FastHost }, outbound.Host);
        Assert.Equal(provider == "fastrouter" ? "/api" + upstream : upstream, outbound.Path);
        Assert.Equal(model, (string?)outbound.Body!["model"]);
        Assert.Equal(Native, outbound.Body["native_context"]?.ToJsonString());
        Assert.Equal(stream, outbound.Stream);
        Assert.Null(outbound.Body["authorization"]);
        Assert.Equal($"Bearer fixture-{provider}", outbound.Headers["Authorization"]);
        if (upstream == Messages) Assert.Equal("2023-06-01", outbound.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Embeddings_keep_exact_native_JSON_and_scoped_result_metadata()
    {
        await using var host = await Start();
        using var response = await host.PostAsync("/api/embeddings", $$$$"""
            {"model":"fastrouter/vendor/Vector","values":["test"],"providerOptions":{"fastrouter":{"native_context":{{{{Native}}}},"input":"wrong"}}}
            """, Key("fastrouter"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("9007199254740993", wire);
        var outbound = Assert.Single(host.Requests);
        Assert.Equal(FastPath + "/embeddings", outbound.Path);
        Assert.Equal("test", (string?)outbound.Body!["input"]![0]);
        Assert.Equal(Native, outbound.Body["native_context"]?.ToJsonString());
    }

    [Fact]
    public async Task Image_jobs_poll_and_Vercel_chat_inlines_hosted_results_without_sending_credentials()
    {
        await using var host = await Start();
        var request = GatewayTests.Request(Vercel, "fastrouter/vendor/Paint", true);
        request["providerMetadata"] = new JsonObject { ["fastrouter"] = new JsonObject { ["native_context"] = JsonNode.Parse(Native) } };
        using var response = await host.PostAsync(Vercel, request.ToJsonString(), Key("fastrouter"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("data:image/png;base64,AQID", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.DoesNotContain("private-signature", wire);
        Assert.Equal(new[] { FastPath + "/models", FastPath + "/images/generations", FastPath + "/images/image-123", "/image.png?token=private-signature" },
            host.Requests.Select(call => call.Path));
        Assert.Equal(Native, host.Requests.ElementAt(1).Body!["native_context"]?.ToJsonString());
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Image_edits_forward_multipart_and_emit_only_completion_events()
    {
        await using var host = await Start();
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("fastrouter/vendor/Paint"), "model");
        form.Add(new StringContent("edit"), "prompt");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent($$"""{"native_context":{{Native}}}"""), "fastrouter");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image", "input.png");
        form.Add(new ByteArrayContent([4, 5, 6]) { Headers = { ContentType = new("image/png") } }, "mask", "mask.png");
        using var response = await host.PostFormAsync("/v1/images/edits", form, Key("fastrouter"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("image_edit.completed", wire);
        Assert.DoesNotContain("image_edit.partial_image", wire);
        Assert.Contains("9007199254740993", wire);
        var edit = Assert.Single(host.Requests);
        Assert.Equal(FastPath + "/images/edits", edit.Path);
        Assert.Contains("input.png", edit.RawBody);
        Assert.Contains("mask.png", edit.RawBody);
        Assert.Contains("9007199254740993", edit.RawBody);
        Assert.DoesNotContain("name=stream", edit.RawBody);
    }

    [Fact]
    public async Task Speech_and_transcription_preserve_batch_results_and_OpenAI_completion_streams()
    {
        await using var host = await Start();
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"fastrouter/vendor/Speak","text":"Hello","outputFormat":"wav","providerOptions":{"fastrouter":{"native_speed":2}}}
            """, Key("fastrouter"));
        var audio = await Read(speech);
        Assert.Equal("AQID", (string?)audio["audio"]?["base64"]);
        Assert.Equal(Native, audio["providerMetadata"]?["fastrouter"]?["diagnostics"]?.ToJsonString());
        Assert.Equal("wav", (string?)host.Requests.First().Body!["output_audio_codec"]);
        Assert.Equal(2, (int?)host.Requests.First().Body!["native_speed"]);
        using var sse = await host.PostAsync("/v1/audio/speech", """
            {"model":"fastrouter/vendor/Speak","input":"Hello","voice":"custom","stream_format":"sse"}
            """, Key("fastrouter"));
        var speechWire = await GatewayTests.Success(sse);
        Assert.Contains("speech.audio.delta", speechWire);
        Assert.Contains("speech.audio.done", speechWire);
        Assert.Null(host.Requests.ElementAt(1).Body!["stream_format"]);

        using var transcript = await host.PostAsync("/api/transcriptions", """
            {"model":"fastrouter/vendor/Listen","audio":"AQID","mediaType":"audio/wav","providerOptions":{"fastrouter":{"native_hint":{"fleet":2}}}}
            """, Key("fastrouter"));
        var json = await Read(transcript);
        Assert.Equal("hello", (string?)json["text"]);
        Assert.Equal(Native, json["providerMetadata"]?["fastrouter"]?["diagnostics"]?.ToJsonString());
        Assert.Contains("native_hint", host.Requests.Last().RawBody);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("fastrouter/vendor/Listen"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var streamed = await host.PostFormAsync("/v1/audio/transcriptions", form, Key("fastrouter"));
        var wire = await GatewayTests.Success(streamed);
        Assert.Contains("transcript.text.delta", wire);
        Assert.Contains("transcript.text.done", wire);
        Assert.Contains("clip.wav", host.Requests.Last().RawBody);
        Assert.DoesNotContain("name=stream", host.Requests.Last().RawBody);
    }

    [Theory]
    [InlineData("Speak", "{\"type\":\"text\",\"text\":\"hello\"}", "/audio/speech", "synthesize_speech")]
    [InlineData("Listen", "{\"type\":\"file\",\"mediaType\":\"audio/wav\",\"url\":\"data:audio/wav;base64,AQID\"}", "/audio/transcriptions", "transcribe_audio")]
    public async Task Vercel_audio_turns_use_provider_executed_media_tools(string model, string part, string endpoint, string tool)
    {
        await using var host = await Start();
        using var response = await host.PostAsync(Vercel, $$$$"""
            {"model":"fastrouter/vendor/{{{{model}}}}","messages":[{"id":"u","role":"user","parts":[{{{{part}}}}]}],
             "providerMetadata":{"fastrouter":{"native_context":{{{{Native}}}}}}}
            """, Key("fastrouter"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains(tool, wire);
        Assert.Contains("9007199254740993", wire);
        Assert.Equal(FastPath + endpoint, host.Requests.Last().Path);
        Assert.Contains("native_context", host.Requests.Last().RawBody);
    }

    [Fact]
    public async Task Video_polling_keeps_native_task_id_model_and_metadata_and_reports_failure()
    {
        var polls = 0;
        await using var host = await Start(call => call.Path == FastPath + "/getAsyncResponse" ? Interlocked.Increment(ref polls) switch
        {
            1 => FixtureHost.Json($$"""{"data":{"status":"processing","progress":42},"diagnostics":{{Native}}}"""),
            2 => FixtureHost.Json("""{"data":{"generations":[{"status":"succeeded","bytesBase64Encoded":"AQID"}]}}"""),
            _ => FixtureHost.Json("""{"data":{"status":"failed"},"message":"Failed with fixture-fastrouter"}""")
        } : Reply(call));
        using var start = await host.PostAsync("/api/videos", $$$$"""
            {"model":"fastrouter/vendor/Video","prompt":"animate","duration":5,"generateAudio":false,
             "providerOptions":{"fastrouter":{"motion":{{{{Native}}}},"model":"wrong"}}}
            """, Key("fastrouter"));
        var operation = (string)(await Read(start))["operation"]!;
        var path = "/api/videos/" + operation;
        var sent = Assert.Single(host.Requests);
        Assert.Equal(FastPath + "/videos", sent.Path);
        Assert.Equal(5, (int?)sent.Body!["length"]);
        Assert.Equal(false, (bool?)sent.Body!["generateAudio"]);
        Assert.Equal(Native, sent.Body!["motion"]?.ToJsonString());
        using var pending = await host.GetAsync(path, Key("fastrouter"));
        Assert.Equal(42, (int?)(await Read(pending))["providerMetadata"]?["fastrouter"]?["data"]?["progress"]);
        using var complete = await host.GetAsync(path, Key("fastrouter"));
        Assert.Equal("AQID", (string?)(await Read(complete))["videos"]?[0]?["data"]);
        using var failed = await host.GetAsync(path, Key("fastrouter"));
        var wire = await GatewayTests.Success(failed);
        Assert.Contains("error", wire);
        Assert.DoesNotContain("fixture-fastrouter", wire);
        Assert.All(host.Requests.Skip(1), poll =>
        {
            Assert.Equal("POST", poll.Method);
            Assert.Equal("video-123", (string?)poll.Body!["taskId"]);
            Assert.Equal("vendor/Video", (string?)poll.Body["model"]);
        });
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage>? reply = null)
        => FixtureHost.StartAsync(reply ?? Reply, configure: services => services.AddFred().AddGPTProto().AddFastRouter(),
            additionalHttpClients: ["fred", "gptproto", "fastrouter", "fastrouter-assets"]);

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest call) => (call.Host, call.Path) switch
    {
        ("gptproto.com", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Text","owned_by":"upstream"}]}"""),
        (FastHost, FastPath + "/models") => FixtureHost.Json(FastCatalog),
        (FastHost, FastPath + "/embeddings") => FixtureHost.Json($$"""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.125]}],"usage":{"prompt_tokens":2,"total_tokens":2},"diagnostics":{{Native}}}"""),
        (FastHost, FastPath + "/images/generations") => FixtureHost.Json("""{"taskId":"image-123","status":"processing"}"""),
        (FastHost, FastPath + "/images/image-123") => FixtureHost.Json($$"""{"fastrouter_assets":{"status":"completed","urls":["https://assets.example.com/image.png?token=private-signature"]},"diagnostics":{{Native}}}"""),
        (FastHost, FastPath + "/images/edits") => FixtureHost.Json($$"""{"created":1,"data":[{"b64_json":"AQID"}],"diagnostics":{{Native}}}"""),
        (FastHost, FastPath + "/audio/speech") => FixtureHost.Json($$"""{"audios":["AQID"],"diagnostics":{{Native}}}"""),
        (FastHost, FastPath + "/audio/transcriptions") => FixtureHost.Json($$"""{"text":"hello","language":"en","duration":2.5,"diagnostics":{{Native}}}"""),
        (FastHost, FastPath + "/videos") => FixtureHost.Json("""{"data":{"taskId":"video-123"}}"""),
        ("assets.example.com", "/image.png?token=private-signature") => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } } },
        (FastHost, _) when call.Path.StartsWith(FastPath + "/", StringComparison.Ordinal) => FixtureHost.Reply(call with { Path = call.Path[4..] }),
        _ => FixtureHost.Reply(call)
    };
}
