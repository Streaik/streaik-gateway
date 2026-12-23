using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class OmneityNeuralRingLogfareTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Native = """{"vendor_option":{"values":[null,0,false]},"model":"wrong","authorization":"wrong"}""";

    [Fact]
    public async Task Discovery_requires_provider_credentials_and_preserves_catalog_fields()
    {
        await using var host = await Start(Reply);
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("neuralring/", await GatewayTests.Success(anonymous));
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("omneity"), Key("neuralring"), Key("logfare"));
        var catalog = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("language", (string?)catalog["omneity/vendor/Model"]!["type"]);
        var neural = catalog["neuralring/vendor/Model"]!;
        Assert.Equal("EU Model", (string?)neural["name"]);
        Assert.Equal(65536, (int)neural["context_window"]!);
        Assert.Equal(0.000002m, (decimal)neural["pricing"]!["output"]!);
        Assert.Equal("image", (string?)catalog["logfare/vendor/pixels"]!["type"]);
        Assert.Equal("speech", (string?)catalog["logfare/vendor/read"]!["type"]);
        Assert.Equal("transcription", (string?)catalog["logfare/vendor/listen"]!["type"]);
        Assert.Equal("embedding", (string?)catalog["logfare/text-embedding-3-small"]!["type"]);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, VerifyAuth);
    }

    [Theory]
    [InlineData("omneity", Chat, false, Chat)]
    [InlineData("omneity", Responses, true, Chat)]
    [InlineData("omneity", Messages, false, Chat)]
    [InlineData("omneity", Vercel, true, Chat)]
    [InlineData("neuralring", Chat, true, Chat)]
    [InlineData("neuralring", Responses, false, Chat)]
    [InlineData("neuralring", Messages, true, Messages)]
    [InlineData("neuralring", Vercel, true, Chat)]
    [InlineData("logfare", Chat, false, Chat)]
    [InlineData("logfare", Responses, false, Responses)]
    [InlineData("logfare", Responses, true, Responses)]
    [InlineData("logfare", Messages, false, Messages)]
    [InlineData("logfare", Vercel, true, Chat)]
    public async Task Text_routes_preserve_native_fields_and_select_the_expected_transport(string provider, string route, bool stream, string endpoint)
    {
        await using var host = await Start(Reply);
        var body = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(Native) };
        else body[provider] = JsonNode.Parse(Native);
        using var response = await host.PostAsync(route, body.ToJsonString(), Key(provider), ("anthropic-version", "2023-06-01"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(endpoint == Messages && stream ? "future_content" : "future_response", wire);

        var upstream = Assert.Single(host.Requests, request => request.Method == "POST");
        VerifyAuth(upstream);
        Assert.Equal(provider == "neuralring" ? "/api" + endpoint : endpoint, upstream.Path);
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal("vendor/Model", (string?)upstream.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"values":[null,0,false]}"""), upstream.Body["vendor_option"]));
        Assert.Null(upstream.Body["authorization"]);
        Assert.Null(upstream.Body[provider]);
        if (endpoint == Messages) Assert.Equal("2023-06-01", upstream.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Logfare_embeddings_and_image_operations_use_dedicated_routes()
    {
        await using var host = await Start(Reply);
        using var embed = await host.PostAsync("/api/embeddings", $$$"""{"model":"logfare/vendor/vector","values":["hi"],"providerOptions":{"logfare":{{{Native}}} }}""", Key("logfare"));
        var embedding = await GatewayTests.Success(embed);
        Assert.Contains("embedding", embedding);
        Assert.Contains("vendor_embedding", embedding);

        using var image = await host.PostAsync("/v1/images/generations", $$"""{"model":"logfare/vendor/pixels","prompt":"draw","stream":true,"logfare":{{Native}}}""", Key("logfare"));
        var events = await GatewayTests.Success(image);
        Assert.Contains("image_generation.completed", events);
        Assert.Contains("AQID", events);
        Assert.Contains("vendor_image", events);

        using var edit = new MultipartFormDataContent();
        edit.Add(new StringContent("logfare/vendor/pixels"), "model");
        edit.Add(new StringContent("edit this"), "prompt");
        edit.Add(new StringContent(Native), "logfare");
        edit.Add(File("image/png"), "image", "input.png");
        edit.Add(File("image/png"), "mask", "mask.png");
        using var edited = await host.PostFormAsync("/v1/images/edits", edit, Key("logfare"));
        Assert.Contains("AQID", await GatewayTests.Success(edited));

        var wire = host.Requests.ToArray();
        Assert.Equal(["/v1/embeddings", "/v1/images/generations", "/v1/images/edits"], wire.Select(request => request.Path));
        Assert.All(wire, VerifyAuth);
        Assert.Equal("vendor/vector", (string?)wire[0].Body!["model"]);
        Assert.Equal("b64_json", (string?)wire[1].Body!["response_format"]);
        Assert.Null(wire[1].Body!["stream"]);
        Assert.Contains("vendor_option", wire[2].RawBody);
        Assert.Contains("name=\"image[]\"", wire[2].RawBody);
        Assert.Contains("mask.png", wire[2].RawBody);
        Assert.DoesNotContain("authorization", wire[2].RawBody);
    }

    [Fact]
    public async Task Logfare_media_chat_and_audio_streaming_reuse_batch_endpoints()
    {
        await using var host = await Start(Reply);
        using var speech = await host.PostAsync("/v1/audio/speech", $$"""
            {"model":"logfare/vendor/read","input":"say hello","voice":"v","stream_format":"sse","logfare":{{Native}}}
            """, Key("logfare"));
        Assert.Contains("speech.audio.done", await GatewayTests.Success(speech));

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("logfare/vendor/listen"), "model");
        form.Add(new StringContent(Native), "logfare");
        form.Add(new StringContent("true"), "stream");
        form.Add(File("audio/wav"), "file", "clip.wav");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Key("logfare"));
        Assert.Contains("transcript.text.done", await GatewayTests.Success(transcript));

        using var chat = await host.PostAsync(Vercel, """
            {"model":"logfare/vendor/pixels","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"draw"}]}]}
            """, Key("logfare"));
        Assert.Contains("AQID", await GatewayTests.Success(chat));

        var wire = host.Requests.ToArray();
        Assert.Equal(["/v1/audio/speech", "/v1/audio/transcriptions", "/v1/models", "/v1/images/generations"], wire.Select(request => request.Path));
        Assert.All(wire, VerifyAuth);
        Assert.Null(wire[0].Body!["stream_format"]);
        Assert.NotNull(wire[0].Body!["vendor_option"]);
        Assert.Contains("vendor_option", wire[1].RawBody);
        Assert.DoesNotContain("name=stream", wire[1].RawBody);
        Assert.DoesNotContain("name=\"stream\"", wire[1].RawBody);
    }

    [Fact]
    public async Task Logfare_chat_audio_preserves_native_options_and_transcript_metadata()
    {
        await using var host = await Start(Reply);
        using var speech = await host.PostAsync(Vercel, """
            {"model":"logfare/vendor/read","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"say this"}]}],
             "providerMetadata":{"logfare":{"voice":"native-voice","vendor_option":{"style":false}}}}
            """, Key("logfare"));
        Assert.Contains("data:audio/mpeg;base64,AQID", await GatewayTests.Success(speech));

        using var transcription = await host.PostAsync(Chat, """
            {"model":"logfare/vendor/listen","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"data":"AQID","format":"wav"}}]}],
             "logfare":{"language":"nl","vendor_option":{"values":[null,false]}}}
            """, Key("logfare"));
        var wire = await GatewayTests.Success(transcription);
        Assert.Contains("hello", wire);
        Assert.Contains("vendor_transcript", wire);
        var requests = host.Requests.Where(request => request.Method == "POST").ToArray();
        Assert.Equal("native-voice", (string?)requests[0].Body!["voice"]);
        Assert.False((bool)requests[0].Body!["vendor_option"]!["style"]!);
        Assert.Contains("vendor_option", requests[1].RawBody);
    }

    [Fact]
    public async Task Unsupported_capabilities_do_not_contact_upstream()
    {
        await using var host = await Start(Reply);
        using var embedding = await host.PostAsync("/v1/embeddings", """{"model":"omneity/vendor/Model","input":"hi"}""", Key("omneity"));
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"neuralring/vendor/Model","prompt":"draw"}""", Key("neuralring"));
        Assert.False(embedding.IsSuccessStatusCode);
        Assert.False(image.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddOmneity().AddNeuralRing().AddLogfare(),
            additionalHttpClients: ["omneity", "neuralring", "logfare", "logfare-assets"]);

    private static HttpResponseMessage Reply(FixtureHost.UpstreamRequest request) => (request.Host, request.Path) switch
    {
        ("neuralring.eu", "/api/v1/models") => FixtureHost.Json("""{"data":[{"slug":"vendor/Model","name":"EU Model","contextLength":65536,"pricing":{"unit":"per_1m_tokens","input":1,"output":2}}]}"""),
        ("logfare.ai", "/v1/models") => FixtureHost.Json("""
            {"data":[{"id":"vendor/Model"},{"id":"vendor/pixels","type":"image"},{"id":"vendor/read","type":"tts"},
             {"id":"vendor/listen","type":"stt"},{"id":"text-embedding-3-small"}]}
            """),
        ("logfare.ai", "/v1/embeddings") => FixtureHost.Json("""
            {"object":"list","model":"vendor/vector","data":[{"object":"embedding","embedding":[0.5],"index":0}],"usage":{"prompt_tokens":1,"total_tokens":1},"vendor_embedding":{"trace":[true,null]}}
            """),
        ("logfare.ai", "/v1/images/generations" or "/v1/images/edits") => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID","vendor_image":{"values":[true,null]}}]}"""),
        ("logfare.ai", "/v1/audio/speech") => new(HttpStatusCode.OK) { Content = File("audio/mpeg") },
        ("logfare.ai", "/v1/audio/transcriptions") => FixtureHost.Json("""{"text":"hello","duration":1,"vendor_transcript":{"trace":[false,null]}}"""),
        ("neuralring.eu", _) => FixtureHost.Reply(request with { Path = request.Path[4..] }),
        _ => FixtureHost.Reply(request)
    };

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");

    private static void VerifyAuth(FixtureHost.UpstreamRequest request)
    {
        var provider = request.Host switch { "api.sawalni.com" => "omneity", "neuralring.eu" => "neuralring", "logfare.ai" => "logfare", _ => throw new InvalidOperationException(request.Host) };
        Assert.Equal($"Bearer fixture-{provider}", request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey(Key(provider).Item1));
    }

    private static ByteArrayContent File(string mime) => new([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
