using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.Sovinfra;
using Streaik.Providers.Tapas;
using Streaik.Providers.UncloseAI;

namespace Streaik.Gateway.Tests;

public sealed class SovinfraUncloseAITapasTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Sovinfra = "api.sovinfra.ai", Hermes = "hermes.ai.unturf.com", Qwen = "qwen.ai.unturf.com", Tapas = "tapas.one";
    private const string Raw = """{"nested":[true,0,null,{"label":"native"}]}""";
    private static readonly (string, string) SovKey = ("X-Sovinfra-Key", "sovinfra-fixture"), TapasKey = ("X-Tapas-Key", "tapas-fixture");

    [Fact]
    public async Task Discovers_native_models_and_gates_static_models_by_credential()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (Sovinfra, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Chat","owned_by":"publisher","context_length":8192},{"id":"vendor/tts-1"},{"id":"vendor/whisper-large"},{"id":"vendor/embed","type":"embedding"}]}"""),
            (Hermes, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Shared","owned_by":"hermes-owner"},{"id":"vendor/Shared"},{"id":"inactive","active":false}]}"""),
            (Qwen, "/v1/models") => FixtureHost.Json("""{"data":[{"id":"vendor/Shared","owned_by":"qwen-owner"}]}"""),
            _ => throw new InvalidOperationException($"Unexpected upstream request: {request.Host}{request.Path}")
        });
        using var anonymous = await host.GetAsync("/v1/models");
        var exposed = await Models(anonymous);
        Assert.Equal(2, exposed.Count);
        Assert.Equal("hermes-owner", (string?)exposed["uncloseai/hermes/vendor/Shared"]["owned_by"]);
        Assert.Equal("qwen-owner", (string?)exposed["uncloseai/qwen/vendor/Shared"]["owned_by"]);
        Assert.All(host.Requests, request => Assert.Empty(request.Headers));

        using var configured = await host.GetAsync("/v1/models", SovKey, TapasKey);
        var models = await Models(configured);
        Assert.Equal(8192, (int?)models["sovinfra/vendor/Chat"]["context_window"]);
        Assert.Equal("language", (string?)models["sovinfra/vendor/Chat"]["type"]);
        Assert.Equal("embedding", (string?)models["sovinfra/vendor/embed"]["type"]);
        Assert.Equal("speech", (string?)models["sovinfra/vendor/tts-1"]["type"]);
        Assert.Equal("transcription", (string?)models["sovinfra/vendor/whisper-large"]["type"]);
        foreach (var model in new[] { "tapas-lem", "tapas-llm", "tapas-hybrid" })
            Assert.Equal("language", (string?)models[$"tapas/{model}"]["type"]);
        Assert.DoesNotContain(host.Requests, request => request.Host == Tapas);
        Assert.Equal("Bearer sovinfra-fixture", Assert.Single(host.Requests, request => request.Host == Sovinfra).Headers["Authorization"]);
    }

    [Theory]
    [InlineData("sovinfra", "vendor/Chat", Sovinfra)]
    [InlineData("tapas", "tapas-hybrid", Tapas)]
    [InlineData("uncloseai", "hermes/vendor/Model", Hermes)]
    [InlineData("uncloseai", "Qwen/vendor/Model", Qwen)]
    public async Task Chat_and_protocol_bridges_forward_native_options_and_control_the_routing_envelope(string provider, string model, string upstream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var options = new JsonObject { ["native_option"] = JsonNode.Parse(Raw), ["model"] = "other", ["stream"] = false,
            ["messages"] = "other", ["authorization"] = "wrong" };
        foreach (var (route, stream) in new[] { (Chat, false), (Chat, true), (Responses, false), (Responses, true),
            (Messages, false), (Messages, true), (Vercel, true) })
        {
            var request = GatewayTests.Request(route, $"{provider}/{model}", stream);
            if (route == Vercel) request["providerMetadata"] = new JsonObject { [provider] = options.DeepClone() };
            else request[provider] = options.DeepClone();
            using var response = await host.PostAsync(route, request.ToJsonString(), SovKey, TapasKey, ("X-UncloseAI-Key", "do-not-forward"));
            var wire = await GatewayTests.Success(response);
            Assert.Contains("hello", wire);
            if (route is Chat or Vercel) Assert.Contains("future_response", wire);
            Assert.True(host.Requests.TryDequeue(out var sent));
            Assert.Equal((upstream, Chat, stream), (sent.Host, sent.Path, sent.Stream));
            Assert.Equal(provider == "uncloseai" ? "vendor/Model" : model, (string?)sent.Body!["model"]);
            Assert.Equal(stream, (bool?)sent.Body["stream"] ?? false);
            Assert.Equal("user", (string?)sent.Body["messages"]![0]!["role"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body["native_option"]));
            Assert.Null(sent.Body[provider]);
            Assert.Null(sent.Body["authorization"]);
            Assert.Equal(provider == "uncloseai" ? null : $"Bearer {provider}-fixture", sent.Headers.GetValueOrDefault("Authorization"));
            Assert.DoesNotContain("X-UncloseAI-Key", sent.Headers.Keys);
        }
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("vendor/model")]
    [InlineData("unknown/vendor/model")]
    [InlineData("hermes/")]
    public async Task UncloseAI_rejects_invalid_routes_without_sending_a_request(string model)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, $"uncloseai/{model}", false).ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Sovinfra_embeddings_preserve_options_and_return_native_metadata()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"object":"list","model":"vendor/embed","data":[{"object":"embedding","index":0,"embedding":[0.1,0.2]}],
             "usage":{"prompt_tokens":1,"total_tokens":1},"native_bill":{"tier":7}}
            """));
        using var response = await host.PostAsync("/api/embeddings", $$$$"""
            {"model":"sovinfra/vendor/embed","values":["hello"],"providerOptions":{"sovinfra":{"native_option":{{{{Raw}}}},"input":"wrong"}}}
            """, SovKey);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(7, (int?)body["response"]?["body"]?["native_bill"]?["tier"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal((Sovinfra, "/v1/embeddings"), (sent.Host, sent.Path));
        Assert.Equal("hello", (string?)sent.Body?["input"]?[0]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body?["native_option"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sovinfra_speech_uses_native_binary_or_sse(bool stream)
    {
        await using var host = await Start(_ => stream ? FixtureHost.Sse(
            """{"type":"speech.audio.delta","audio":"AQID"}""",
            """{"type":"speech.audio.done","usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}""")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } });
        using var response = await host.PostAsync("/v1/audio/speech", $$$"""
            {"model":"sovinfra/vendor/tts-1","input":"hello","voice":"voice","response_format":"mp3",
             "stream_format":"{{{(stream ? "sse" : "audio")}}}","sovinfra":{"native_option":{{{Raw}}},"stream_format":"other"}}
            """, SovKey);
        if (stream)
        {
            var output = await GatewayTests.Success(response);
            Assert.Contains("speech.audio.delta", output);
            Assert.Contains("AQID", output);
            Assert.Contains("speech.audio.done", output);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("audio/mpeg", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        }
        var sent = Assert.Single(host.Requests);
        Assert.Equal((Sovinfra, "/v1/audio/speech", stream), (sent.Host, sent.Path, sent.Stream));
        Assert.Equal(stream ? "sse" : "audio", (string?)sent.Body?["stream_format"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Raw), sent.Body?["native_option"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sovinfra_transcription_preserves_native_multipart_fields_and_wire_output(bool stream)
    {
        await using var host = await Start(_ => stream ? FixtureHost.Sse(
            """{"type":"transcript.text.delta","delta":"hello"}""",
            """{"type":"transcript.text.done","text":"hello","native_trace":{"count":2}}""")
            : FixtureHost.Json("""{"text":"hello","native_trace":{"count":2}}"""));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("sovinfra/vendor/whisper-large"), "model");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "source.wav");
        if (stream) form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("caster"), "native_tag");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form, SovKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("native_trace", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal((Sovinfra, "/v1/audio/transcriptions"), (sent.Host, sent.Path));
        Assert.Contains("vendor/whisper-large", sent.RawBody);
        Assert.DoesNotContain("sovinfra/vendor", sent.RawBody);
        Assert.Contains("source.wav", sent.RawBody);
        Assert.Contains("caster", sent.RawBody);
        Assert.Equal(stream, sent.RawBody!.Contains("name=stream", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sovinfra_routes_vercel_audio_chat_to_media_endpoints()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/audio/speech" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } },
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"transcribed","native_trace":{"confidence":1}}"""),
            _ => throw new InvalidOperationException($"Unexpected upstream path: {request.Path}")
        });
        using var speech = await host.PostAsync(Vercel, """
            {"model":"sovinfra/vendor/tts-1","messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"read me"}]}],
             "providerMetadata":{"sovinfra":{"native_option":{"scope":"speech"}}}}
            """, SovKey);
        Assert.Contains("data:audio/mpeg;base64,AQID", await GatewayTests.Success(speech));
        using var transcription = await host.PostAsync(Vercel, """
            {"model":"sovinfra/vendor/whisper-large","messages":[{"id":"m","role":"user",
             "parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}],
             "providerMetadata":{"sovinfra":{"native_option":{"scope":"transcription"}}}}
            """, SovKey);
        var wire = await GatewayTests.Success(transcription);
        Assert.Contains("transcribed", wire);
        Assert.Contains("native_trace", wire);
        Assert.Collection(host.Requests,
            speechRequest => Assert.Equal("speech", (string?)speechRequest.Body?["native_option"]?["scope"]),
            transcriptionRequest => Assert.Contains("""{"scope":"transcription"}""", transcriptionRequest.RawBody));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddSovinfra().AddUncloseAI().AddTapas(),
            configureHost: builder => builder.Configuration["Providers:uncloseai:AllowKeylessModelListing"] = "true",
            additionalHttpClients: ["sovinfra", "uncloseai-hermes", "uncloseai-qwen", "tapas"]);

    private static async Task<Dictionary<string, JsonNode>> Models(HttpResponseMessage response)
        => JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!, model => model!);
}
