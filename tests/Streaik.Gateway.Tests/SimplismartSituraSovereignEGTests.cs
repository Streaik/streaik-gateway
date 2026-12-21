using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.Simplismart;
using Streaik.Providers.Situra;
using Streaik.Providers.SovereignEG;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class SimplismartSituraSovereignEGTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Raw = """{"values":[null,false,9007199254740993]}""";
    private const string Flux = "simplismart/infer/flux", WhisperV2 = "simplismart/v2/infer/whisper", WhisperV3 = "simplismart/infer/whisper";

    [Theory]
    [InlineData("situra", Messages)]
    [InlineData("sovereigneg", Chat)]
    [InlineData("simplismart", Responses)]
    public async Task Another_providers_credential_cannot_authorize_inference(string provider, string route)
    {
        await using var host = await Start();
        using var response = await host.PostAsync(route, GatewayTests.Request(route, provider + "/vendor/Model", false).ToJsonString(),
            Key(provider == "situra" ? "sovereigneg" : "situra"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Models_use_scoped_auth_and_preserve_ids_types_and_catalog_fields()
    {
        await using var host = await Start();
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Json(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("situra"), Key("sovereigneg"), Key("simplismart"));
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("language", (string?)models["situra/vendor/Model"]!["type"]);
        Assert.Equal("embedding", (string?)models["situra/vendor/text-embedding"]!["type"]);
        Assert.Equal("Egypt Model", (string?)models["sovereigneg/vendor/Model"]!["name"]);
        Assert.Equal(16384, (int?)models["sovereigneg/vendor/Model"]!["context_window"]);
        Assert.Equal("image", (string?)models[Flux]!["type"]);
        Assert.Equal("transcription", (string?)models[WhisperV2]!["type"]);
        Assert.Equal("transcription", (string?)models[WhisperV3]!["type"]);
        Assert.Equal("language", (string?)models["simplismart/Qwen/Qwen3-14B"]!["type"]);
        Assert.Equal(2, host.Requests.Count);
        foreach (var request in host.Requests)
            AssertBearer(request, request.Host == "api.situra.ai" ? "situra" : "sovereigneg", "/v1/models");
    }

    [Fact]
    public async Task SovereignEG_chat_still_works_when_model_discovery_fails()
    {
        await using var host = await Start(sent => sent.Path == "/v1/models"
            ? FixtureHost.Json("{}", HttpStatusCode.ServiceUnavailable) : Reply(sent));
        using var response = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "sovereigneg/vendor/Model", true).ToJsonString(), Key("sovereigneg"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Collection(host.Requests, model => AssertBearer(model, "sovereigneg", "/v1/models"),
            chat => AssertBearer(chat, "sovereigneg", Chat));
    }

    [Theory]
    [InlineData("situra", Chat, false, "future_response")]
    [InlineData("situra", Responses, true, "response.completed")]
    [InlineData("situra", Vercel, true, "finish")]
    [InlineData("sovereigneg", Chat, true, "[DONE]")]
    [InlineData("sovereigneg", Messages, false, "future_response")]
    [InlineData("sovereigneg", Responses, false, "future_response")]
    [InlineData("sovereigneg", Vercel, true, "finish")]
    [InlineData("simplismart", Chat, false, "future_response")]
    [InlineData("simplismart", Messages, true, "message_stop")]
    [InlineData("simplismart", Responses, false, "future_response")]
    [InlineData("simplismart", Vercel, true, "finish")]
    public async Task Text_turns_use_chat_transport_and_preserve_native_fields(string provider, string route, bool stream, string terminal)
    {
        await using var host = await Start();
        var body = GatewayTests.Request(route, provider + "/vendor/Model", stream);
        var options = JsonNode.Parse($$"""{"future":{{Raw}},"model":"override","stream":false,"authorization":"override","messages":[]} """);
        if (route is Vercel or Responses)
            body["providerMetadata"] = new JsonObject { [provider] = options, ["other"] = new JsonObject { ["foreign"] = true } };
        else body[provider] = options;

        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), Key(provider == "situra" ? "sovereigneg" : "situra"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(terminal, wire);
        Assert.Contains("future_response", wire);
        foreach (var lookup in host.Requests.Where(request => request.Path == "/v1/models"))
            AssertBearer(lookup, "sovereigneg", "/v1/models");
        var sent = Assert.Single(host.Requests.Where(request => request.Path != "/v1/models"));
        AssertBearer(sent, provider, provider == "simplismart" ? "/chat/completions" : Chat);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(Raw, sent.Body["future"]!.ToJsonString());
        Assert.NotEmpty(sent.Body["messages"]!.AsArray());
        foreach (var key in new[] { provider, "providerMetadata", "providerOptions", "authorization", "foreign" }) Assert.False(sent.Body.AsObject().ContainsKey(key));
    }

    [Theory]
    [InlineData(false, "2023-06-01")]
    [InlineData(true, "2024-01-01")]
    public async Task Situra_messages_uses_native_wire_and_only_its_api_key(bool stream, string version)
    {
        await using var host = await Start();
        var body = GatewayTests.Request(Messages, "situra/vendor/Model", stream);
        body["situra"] = JsonNode.Parse($$"""{"future":{{Raw}},"model":"wrong","stream":false,"x-api-key":"wrong"}""");
        var keys = new List<(string, string)> { Key("situra"), Key("sovereigneg"), ("anthropic-beta", "fixture-beta") };
        if (stream) keys.Add(("anthropic-version", version));
        using var response = await host.PostAsync(Messages, body.ToJsonString(), keys.ToArray());
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains("future_response", output);
        if (stream) Assert.Contains("message_stop", output);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.situra.ai", Messages), (sent.Host, sent.Path));
        Assert.Equal(Key("situra").Item2, sent.Headers["x-api-key"]);
        Assert.Equal(version, sent.Headers["anthropic-version"]);
        Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        Assert.False(sent.Headers.ContainsKey("Authorization"));
        Assert.False(sent.Headers.ContainsKey("X-sovereigneg-Key"));
        Assert.Equal(stream, sent.Stream);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(Raw, sent.Body["future"]!.ToJsonString());
        Assert.Null(sent.Body["x-api-key"]);
    }

    [Theory]
    [InlineData("situra")]
    [InlineData("sovereigneg")]
    public async Task Embeddings_use_native_endpoint_and_keep_sdk_response_metadata(string provider)
    {
        await using var host = await Start();
        var options = $$"""{"future":{{Raw}},"input":"wrong","model":"wrong","authorization":"wrong"}""";
        using var native = await host.PostAsync("/v1/embeddings",
            $$"""{"model":"{{provider}}/vendor/text-embedding","input":["hi"],"{{provider}}":{{options}} }""", Key(provider));
        Assert.Equal(provider + "/vendor/text-embedding", (string?)(await Json(native))["model"]);
        using var sdk = await host.PostAsync("/api/embeddings",
            $$"""{"model":"{{provider}}/vendor/text-embedding","values":["hi"],"providerOptions":{"{{provider}}":{{options}} } }""", Key(provider));
        Assert.Contains("future_response", await GatewayTests.Success(sdk));
        Assert.Equal(2, host.Requests.Count);
        foreach (var sent in host.Requests)
        {
            AssertBearer(sent, provider, "/v1/embeddings");
            Assert.Equal("vendor/text-embedding", (string?)sent.Body!["model"]);
            Assert.Equal("hi", (string?)sent.Body["input"]![0]);
            Assert.Equal(Raw, sent.Body["future"]!.ToJsonString());
            Assert.Null(sent.Body["authorization"]);
        }
    }

    [Fact]
    public async Task Flux_returns_inline_images_and_completion_frames_with_native_metadata()
    {
        await using var host = await Start();
        using var primitive = await host.PostAsync("/api/images", $$"""
            {"model":"{{Flux}}","prompt":"a tree","size":"640x480","seed":42,"n":2,
             "providerOptions":{"simplismart":{"future":{{Raw}},"width":1,"num_images_per_prompt":9} } }
            """, Key("simplismart"));
        var result = await Json(primitive);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.Equal(Raw, result["providerMetadata"]!["simplismart"]!["future_response"]!.ToJsonString());
        using var streaming = await host.PostAsync("/v1/images/generations", $$"""
            {"model":"{{Flux}}","prompt":"a tree","stream":true,"n":2}
            """, Key("simplismart"));
        var wire = await GatewayTests.Success(streaming);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("BAUG", wire);
        Assert.Contains("future_response", wire);
        var sent = host.Requests.First();
        AssertBearer(sent, "simplismart", "/model/infer/flux");
        Assert.Equal(640, (int?)sent.Body!["width"]);
        Assert.Equal(480, (int?)sent.Body["height"]);
        Assert.Equal(42, (int?)sent.Body["seed"]);
        Assert.Equal(2, (int?)sent.Body["num_images_per_prompt"]);
        Assert.Equal(Raw, sent.Body["future"]!.ToJsonString());
        Assert.Null(sent.Body["model"]);
        Assert.Null(sent.Body["stream"]);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    [InlineData(Vercel)]
    public async Task Flux_chat_adapters_route_to_image_generation(string route)
    {
        await using var host = await Start();
        using var response = await host.PostAsync(route, GatewayTests.Request(route, Flux, true).ToJsonString(), Key("simplismart"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("future_response", wire);
        AssertBearer(Assert.Single(host.Requests), "simplismart", "/model/infer/flux");
    }

    [Fact]
    public async Task Flux_rejects_edits_and_rejects_invalid_upstream_images()
    {
        await using var host = await Start(sent => sent.Path == "/model/infer/flux" ? FixtureHost.Json("""{"images":["invalid!"]}""") : Reply(sent));
        using var edit = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"{{Flux}}","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, Key("simplismart"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.Empty(host.Requests);
        using var generate = await host.PostAsync("/v1/images/generations", $$"""{"model":"{{Flux}}","prompt":"generate"}""", Key("simplismart"));
        Assert.Equal(HttpStatusCode.BadGateway, generate.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Whisper_uses_both_model_paths_and_keeps_raw_transcript_and_segments()
    {
        await using var host = await Start();
        using var primitive = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"{{WhisperV2}}","audio":"data:audio/wav;base64,AQID",
             "providerOptions":{"simplismart":{"task":"translate","language":"de","audio_data":"wrong","streaming":true,"future":{{Raw}} } } }
            """, Key("simplismart"));
        var result = await Json(primitive);
        Assert.Equal("hello audio", (string?)result["text"]);
        Assert.Equal(1.25, (double?)result["segments"]![0]!["endSecond"]);
        Assert.Equal(Raw, result["providerMetadata"]!["simplismart"]!["future_response"]!.ToJsonString());
        var v2 = Assert.Single(host.Requests);
        AssertBearer(v2, "simplismart", "/model/v2/infer/whisper");
        Assert.Equal("AQID", (string?)v2.Body!["audio_data"]);
        Assert.Equal("de", (string?)v2.Body["language"]);
        Assert.Equal("translate", (string?)v2.Body["task"]);
        Assert.False((bool?)v2.Body["streaming"]);
        Assert.Equal(Raw, v2.Body["future"]!.ToJsonString());

        using var form = WhisperForm(false);
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Key("simplismart"));
        var verbose = await Json(native);
        Assert.Equal("transcribe", (string?)verbose["task"]);
        Assert.Equal(1.25, (double?)verbose["segments"]![0]!["end"]);
        Assert.Equal(Raw, verbose["providerMetadata"]!["simplismart"]!["future_response"]!.ToJsonString());
        using var streamForm = WhisperForm(true);
        using var streamed = await host.PostFormAsync("/v1/audio/transcriptions", streamForm, Key("simplismart"));
        var events = await GatewayTests.Success(streamed);
        Assert.Contains("transcript.text.delta", events);
        Assert.Contains("transcript.text.done", events);
        foreach (var request in host.Requests.Skip(1))
        {
            AssertBearer(request, "simplismart", "/model/infer/whisper");
            Assert.Equal("primer", (string?)request.Body!["initial_prompt"]);
            Assert.Equal("translate", (string?)request.Body["task"]);
            Assert.False((bool?)request.Body["streaming"]);
            Assert.Equal(Raw, request.Body["future"]!.ToJsonString());
        }
    }

    [Theory]
    [InlineData(Chat, "[DONE]")]
    [InlineData(Responses, "response.completed")]
    [InlineData(Messages, "message_stop")]
    [InlineData(Vercel, "finish")]
    public async Task Whisper_chat_adapters_route_inline_audio_without_using_text_chat(string route, string terminal)
    {
        await using var host = await Start();
        var body = JsonNode.Parse(route switch
        {
            Chat => """{"messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"AQID","format":"wav"}}]}]}""",
            Responses => """{"input":[{"role":"user","content":[{"type":"input_file","filename":"clip.wav","file_data":"data:audio/wav;base64,AQID"}]}]}""",
            Messages => """{"messages":[{"role":"user","content":[{"type":"document","source":{"type":"base64","media_type":"audio/wav","data":"AQID"}}]}],"max_tokens":100}""",
            _ => """{"messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}"""
        })!.AsObject();
        body["model"] = WhisperV2;
        if (route != Vercel) body["stream"] = true;
        var options = JsonNode.Parse($$"""{"future":{{Raw}} }""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { ["simplismart"] = options };
        else body["simplismart"] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Key("simplismart"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello audio", wire);
        Assert.Contains("future_response", wire);
        Assert.Contains(terminal, wire);
        var sent = Assert.Single(host.Requests);
        AssertBearer(sent, "simplismart", "/model/v2/infer/whisper");
        Assert.Equal("AQID", (string?)sent.Body!["audio_data"]);
        Assert.Equal(Raw, sent.Body["future"]!.ToJsonString());
    }

    private static MultipartFormDataContent WhisperForm(bool stream)
    {
        var form = new MultipartFormDataContent();
        var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "clip.wav");
        form.Add(new StringContent(WhisperV3), "model");
        form.Add(new StringContent(stream ? "json" : "verbose_json"), "response_format");
        form.Add(new StringContent(stream ? "true" : "false"), "stream");
        form.Add(new StringContent("primer"), "prompt");
        form.Add(new StringContent($$"""{"future":{{Raw}},"task":"translate"}"""), "simplismart");
        return form;
    }

    private static (string, string) Key(string id) => ($"X-{id}-Key", id + "-fixture");

    private static void AssertBearer(FixtureHost.UpstreamRequest sent, string provider, string path)
    {
        Assert.Equal(path, sent.Path);
        Assert.Equal(provider switch { "situra" => "api.situra.ai", "sovereigneg" => "backend.sovereigneg.com", _ => "api.simplismart.live" }, sent.Host);
        Assert.Equal("Bearer " + Key(provider).Item2, sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey("x-api-key"));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage>? reply = null)
        => FixtureHost.StartAsync(reply ?? Reply, configure: services => services.AddSimplismart().AddSitura().AddSovereignEG(),
            additionalHttpClients: ["simplismart", "situra", "sovereigneg"]);

    private static async Task<JsonObject> Json(HttpResponseMessage response)
        => JsonNode.Parse(await GatewayTests.Success(response))!.AsObject();

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest sent) => sent.Path switch
    {
        "/v1/models" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","display_name":"Egypt Model","owned_by":"vendor","context_window":16384},{"id":"vendor/text-embedding"}]}"""),
        "/v1/embeddings" => FixtureHost.Json($$"""{"object":"list","model":"vendor/text-embedding","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"usage":{"prompt_tokens":1,"total_tokens":1},"future_response":{{Raw}} }"""),
        "/model/infer/flux" => FixtureHost.Json($$"""{"images":["AQID","BAUG"],"future_response":{{Raw}} }"""),
        "/model/infer/whisper" or "/model/v2/infer/whisper" => FixtureHost.Json($$"""
            {"transcription":["hello"," audio"],"language":"en","request_time":1.25,"segments":[{"text":"hello audio","start":0,"end":1.25}],"future_response":{{Raw}} }
            """),
        Chat or "/chat/completions" when sent.Stream => FixtureHost.Sse(
            """{"id":"chatcmpl-fixture","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{"role":"assistant","content":"hello"}}]}""",
            $$"""{"id":"chatcmpl-fixture","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"future_response":{{Raw}} }""", "[DONE]"),
        Chat or "/chat/completions" => FixtureHost.Json($$"""
            {"id":"chatcmpl-fixture","object":"chat.completion","created":1,"model":"vendor/Model","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"future_response":{{Raw}} }
            """),
        Messages when sent.Stream => FixtureHost.Sse(
            """{"type":"message_start","message":{"id":"msg_fixture","type":"message","role":"assistant","model":"vendor/Model","content":[],"usage":{"input_tokens":1,"output_tokens":0}}}""",
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hello"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}""",
            $$"""{"type":"message_stop","future_response":{{Raw}} }"""),
        Messages => FixtureHost.Json($$"""
            {"id":"msg_fixture","type":"message","role":"assistant","model":"vendor/Model","content":[{"type":"text","text":"hello"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1},"future_response":{{Raw}} }
            """),
        _ => throw new InvalidOperationException($"Unexpected upstream route {sent.Host}{sent.Path}.")
    };
}
