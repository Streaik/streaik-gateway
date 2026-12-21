using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.Helicone;
using Streaik.Providers.Requesty;
using Streaik.Providers.Routeway;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class HeliconeRoutewayRequestyTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Registry = "/v1/public/model-registry/models", Audio = "/v1/audio/speech", Transcript = "/v1/audio/transcriptions";
    private const string ImageUrl = "data:image/png;base64,AQID";
    private const string RequestyCatalog = """
        {"data":[{"id":"vendor/Model","api":"chat","max_output_tokens":25,"input_price":"0.001","output_price":0.002},
        {"id":"vendor/Embed","api":"embedding"},{"id":"vendor/Picture","api":"image"},{"id":"vendor/Listen","api":"transcription"},{"id":"vendor/Read","api":"speech"}]}
        """;

    [Fact]
    public async Task Models_accumulate_native_ids_modalities_and_prices_without_forwarding_credentials()
    {
        await using var host = await Start();
        using var unconfigured = await host.GetAsync("/v1/models");
        await GatewayTests.Success(unconfigured);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("helicone"), Key("routeway"), Key("requesty"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal(128000, (int?)models["helicone/vendor/Model"]!["context_window"]);
        Assert.Equal("Fixture Lab", (string?)models["helicone/vendor/Model"]!["owned_by"]);
        Assert.Equal("Route Text", (string?)models["routeway/vendor/Model"]!["name"]);
        Assert.Equal("image", (string?)models["routeway/vendor/Picture"]!["type"]);
        Assert.Equal(25, (int?)models["requesty/vendor/Model"]!["max_tokens"]);
        Assert.Equal(0.001m, (decimal?)models["requesty/vendor/Model"]!["pricing"]!["input"]);
        Assert.Equal(0.002m, (decimal?)models["routeway/vendor/Model"]!["pricing"]!["output"]);
        foreach (var (model, type) in new[] { ("Embed", "embedding"), ("Picture", "image"), ("Listen", "transcription"), ("Read", "speech") })
            Assert.Equal(type, (string?)models["requesty/vendor/" + model]!["type"]);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.False(request.Headers.ContainsKey("Authorization")));
        Assert.Contains(host.Requests, request => request is { Host: "api.helicone.ai", Path: Registry });
    }

    [Theory]
    [InlineData("helicone", Chat, Chat, false)]
    [InlineData("helicone", Responses, Responses, true)]
    [InlineData("helicone", Messages, Chat, false)]
    [InlineData("helicone", Vercel, Chat, true)]
    [InlineData("routeway", Chat, Chat, true)]
    [InlineData("routeway", Responses, Responses, false)]
    [InlineData("routeway", Messages, Messages, true)]
    [InlineData("routeway", Vercel, Chat, true)]
    [InlineData("requesty", Chat, Chat, false)]
    [InlineData("requesty", Responses, Chat, false)]
    [InlineData("requesty", Responses, Chat, true)]
    [InlineData("requesty", Messages, Messages, false)]
    [InlineData("requesty", Vercel, Chat, true)]
    public async Task Text_protocols_select_native_endpoints_or_existing_chat_bridge(string provider, string route, string upstream, bool stream)
    {
        await using var host = await Start();
        var body = GatewayTests.Request(route, provider + "/vendor/Model", stream);
        var options = JsonNode.Parse("""{"route_config":{"values":[0,false,null]},"model":"other","api_key":"wrong"}""")!;
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = options };
        else body["providerOptions"] = new JsonObject { [provider] = options };
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(stream && upstream == Messages ? "future_content" : "future_response", wire);
        if (stream) Assert.Contains(route switch { Chat => "[DONE]", Messages => "message_stop", Responses => "response.completed", _ => "finish" }, wire);
        var sent = Assert.Single(host.Requests, request => request.Method == "POST");
        Assert.Equal(upstream, sent.Path);
        Assert.Equal("Bearer fixture-" + provider, sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal("[0,false,null]", sent.Body["route_config"]!["values"]!.ToJsonString());
        Assert.Null(sent.Body["api_key"]);
        Assert.Null(sent.Body["providerOptions"]);
        if (upstream == Messages) Assert.Equal("fixture-beta", sent.Headers["anthropic-beta"]);
        if (provider == "requesty" && upstream == Chat) Assert.Contains("0.0725", wire);
        if (provider == "requesty" && route == Responses)
        {
            var result = stream ? GatewayTests.Part(wire, "response.completed")["response"]! : JsonNode.Parse(wire)!;
            Assert.Equal(0.0725m, (decimal?)result["metadata"]!["gateway"]!["cost"]);
        }
    }

    [Theory]
    [InlineData("routeway")]
    [InlineData("requesty")]
    public async Task Image_edits_keep_their_distinct_wire_formats_and_inline_public_assets(string provider)
    {
        await using var host = await Start();
        using var response = await host.PostAsync("/v1/images/edits", $$$$"""
            {"model":"{{{{provider}}}}/vendor/Picture","prompt":"paint","images":[{"image_url":"{{{{ImageUrl}}}}"}],
              "mask":{"image_url":"{{{{ImageUrl}}}}"},"{{{{provider}}}}":{"native":{"values":[false,null]}}}
            """, Key(provider));
        var result = await Body(response);
        Assert.Equal("AQID", (string?)result["data"]![0]!["b64_json"]);
        Assert.Equal(4, (int?)result["providerMetadata"]![provider]!["data"]![0]!["revision"]);
        var sent = Assert.Single(host.Requests, request => request.Path == "/v1/images/edits");
        if (provider == "routeway")
        {
            Assert.Equal("AQID", (string?)sent.Body!["images"]![0]);
            Assert.Equal("AQID", (string?)sent.Body["mask"]);
            Assert.Equal("[false,null]", sent.Body["native"]!["values"]!.ToJsonString());
        }
        else
        {
            Assert.StartsWith("multipart/form-data", sent.ContentType);
            Assert.Contains("image[]", sent.RawBody);
            Assert.Contains("name=mask", sent.RawBody);
            Assert.Contains("{\"values\":[false,null]}", sent.RawBody);
        }
        var download = Assert.Single(host.Requests, request => request.Host == "media.example.com");
        Assert.False(download.Headers.ContainsKey("Authorization"));

        using var stream = await host.PostAsync("/v1/images/generations", $$$$"""
            {"model":"{{{{provider}}}}/vendor/Picture","prompt":"paint","stream":true,"providerOptions":{"{{{{provider}}}}":{"quality":"high"}}}
            """, Key(provider));
        var events = await GatewayTests.Success(stream);
        Assert.Contains("image_generation.completed", events);
        Assert.Contains("AQID", events);
        Assert.Equal("high", (string?)Assert.Single(host.Requests, request => request.Path == "/v1/images/generations").Body!["quality"]);
        var turn = GatewayTests.Request(Vercel, provider + "/vendor/Picture", true);
        using var chat = await host.PostAsync(Vercel, turn.ToJsonString(), Key(provider));
        Assert.Contains("tool-output-available", await GatewayTests.Success(chat));

        using var form = new MultipartFormDataContent();
        var image = new ByteArrayContent([1, 2, 3]);
        image.Headers.ContentType = new("image/png");
        form.Add(image, "image[]", "sample.png");
        form.Add(new StringContent(provider + "/vendor/Picture"), "model");
        form.Add(new StringContent("paint"), "prompt");
        form.Add(new StringContent("""{"seed":5,"native":{"values":[false,null]}}"""), provider);
        using var upload = await host.PostFormAsync("/v1/images/edits", form, Key(provider));
        Assert.Equal("AQID", (string?)((await Body(upload))["data"]![0]!["b64_json"]));
        var uploaded = host.Requests.Last(request => request.Path == "/v1/images/edits");
        if (provider == "routeway") Assert.Equal(5, (int?)uploaded.Body!["seed"]);
        else Assert.Contains("{\"values\":[false,null]}", uploaded.RawBody);
    }

    [Fact]
    public async Task Requesty_supports_embeddings_speech_events_and_buffered_transcripts()
    {
        await using var host = await Start();
        var key = Key("requesty");
        using var embedding = await host.PostAsync("/v1/embeddings", """
            {"model":"requesty/vendor/Embed","input":["hello"],"requesty":{"routing":{"tier":"fast"}}}
            """, key);
        Assert.Equal(0.25, (double?)((await Body(embedding))["data"]![0]!["embedding"]![0]));
        Assert.Equal("fast", (string?)Assert.Single(host.Requests, request => request.Path == "/v1/embeddings").Body!["routing"]!["tier"]);

        using var audio = await host.PostAsync(Audio, """{"model":"requesty/vendor/Read","input":"hello","response_format":"wav"}""", key);
        audio.EnsureSuccessStatusCode();
        Assert.Equal("audio/wav", audio.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await audio.Content.ReadAsByteArrayAsync());
        using var speech = await host.PostAsync(Audio, """
            {"model":"requesty/vendor/Read","input":"hello","stream_format":"sse","requesty":{"native":{"note":null}}}
            """, key);
        var events = await GatewayTests.Success(speech);
        Assert.Equal(4, (int?)GatewayTests.Part(events, "speech.audio.delta")["sequence"]);
        Assert.Equal(7, (int?)GatewayTests.Part(events, "speech.audio.done")["usage"]!["input_tokens"]);

        using var transcript = await host.PostAsync("/api/transcriptions", """
            {"model":"requesty/vendor/Listen","audio":"AQID","mediaType":"audio/wav","providerOptions":{"requesty":{"timestamp_granularities":["word","segment"],"native":{"hint":true}}}}
            """, key);
        var result = await Body(transcript);
        Assert.Equal("hello", (string?)result["text"]);
        Assert.Equal(2, (double?)result["durationInSeconds"]);
        Assert.Equal("hi", (string?)result["providerMetadata"]!["requesty"]!["words"]![0]!["word"]);
        var sent = Assert.Single(host.Requests, request => request.Path == Transcript);
        Assert.Equal(2, sent.RawBody!.Split("timestamp_granularities[]", StringSplitOptions.None).Length - 1);
        Assert.Contains("verbose_json", sent.RawBody);
        Assert.Contains("{\"hint\":true}", sent.RawBody);

        using var nativeTranscript = await host.PostFormAsync(Transcript, TranscriptForm(), key);
        Assert.Equal("hi", (string?)((await Body(nativeTranscript))["words"]![0]!["word"]));
        var nativeRequest = host.Requests.Last(request => request.Path == Transcript);
        Assert.Contains("timestamp_granularities[]", nativeRequest.RawBody);

        using var speechTurn = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "requesty/vendor/Read", true).ToJsonString(), key);
        var speechChat = await GatewayTests.Success(speechTurn);
        Assert.Contains("synthesize_speech", speechChat);
        Assert.Contains("AQID", speechChat);

        using var transcriptionTurn = await host.PostAsync(Vercel, """
            {"model":"requesty/vendor/Listen","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, key);
        var transcriptChat = await GatewayTests.Success(transcriptionTurn);
        Assert.Contains("transcribe_audio", transcriptChat);
        Assert.Contains("hello", transcriptChat);

        static MultipartFormDataContent TranscriptForm()
        {
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent([1, 2, 3]);
            file.Headers.ContentType = new("audio/wav");
            form.Add(file, "file", "clip.wav");
            form.Add(new StringContent("requesty/vendor/Listen"), "model");
            form.Add(new StringContent("verbose_json"), "response_format");
            form.Add(new StringContent("word"), "timestamp_granularities[]");
            return form;
        }
    }

    private static Task<FixtureHost> Start() => FixtureHost.StartAsync(Reply, configure: services => services.AddHelicone().AddRouteway().AddRequesty(),
        additionalHttpClients: ["helicone", "helicone-registry", "routeway", "routeway-assets", "requesty", "requesty-assets"]);

    private static (string, string) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => (request.Host, request.Path) switch
    {
        ("api.helicone.ai", Registry) => FixtureHost.Json("""{"data":{"models":[{"id":"vendor/Model","author":"Fixture Lab","contextLength":128000}]}}"""),
        ("api.routeway.ai", "/v1/models") => FixtureHost.Json("""
            {"data":[{"id":"vendor/Model","short_name":"Route Text","pricing":{"input":{"price_per_token_usd":"0.001"},"output":{"price_per_token_usd":0.002}}},
            {"id":"vendor/Picture","type":"image"}]}
            """),
        ("router.eu.requesty.ai", "/v1/models/all") => FixtureHost.Json(RequestyCatalog),
        ("router.eu.requesty.ai", Chat) when request.Stream => FixtureHost.Sse("""
            {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}],"future_response":true}
            """, """
            {"id":"chat_1","object":"chat.completion.chunk","created":1,"model":"vendor/Model","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"cost":"0.0725"}}
            """, "[DONE]"),
        ("router.eu.requesty.ai", Chat) => FixtureHost.Json("""
            {"id":"chat_1","object":"chat.completion","created":1,"model":"vendor/Model","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"future_response":true,"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"cost":"0.0725"}}
            """),
        (_, "/v1/images/edits") => FixtureHost.Json("""{"created":1,"data":[{"url":"https://media.example.com/a.png","revision":4}]}"""),
        (_, "/v1/images/generations") => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"}]}"""),
        ("media.example.com", "/a.png") => Bytes("image/png"),
        (_, "/v1/embeddings") => FixtureHost.Json("""{"object":"list","model":"vendor/Embed","data":[{"object":"embedding","index":0,"embedding":[0.25]}],"usage":{"prompt_tokens":1,"total_tokens":1}}"""),
        (_, Audio) when request.Stream => FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID","sequence":4}""",
            """{"type":"speech.audio.done","usage":{"input_tokens":7,"output_tokens":2,"total_tokens":9}}"""),
        (_, Audio) => Bytes("audio/wav"),
        (_, Transcript) => FixtureHost.Json("""{"text":"hello","usage":{"seconds":2},"words":[{"word":"hi","start":0,"end":1}]}"""),
        _ => FixtureHost.Reply(request)
    };

    private static HttpResponseMessage Bytes(string media) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(media) } } };
}
