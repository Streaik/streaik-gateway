using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class BazaarLinkKugelAudioUVoiceAITests
{
    private static readonly (string, string) Bazaar = ("X-BazaarLink-Key", "fixture-bazaar");
    private static readonly (string, string) Kugel = ("X-KugelAudio-Key", "fixture-kugel");
    private static readonly (string, string) UVoice = ("X-UVoiceAI-Key", "fixture-uvoice");

    [Fact]
    public async Task Lists_native_model_ids_and_localized_voices_without_sending_keys_to_public_discovery()
    {
        await using var host = await Start(request => request.Host switch
        {
            "bazaarlink.ai" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"vendor","description":"Text model"}]}"""),
            "uvoice.app" => FixtureHost.Json("""
                {"voices":[{"voiceID":"base","name":"Reader","gender":"female","supportedLangs":[{"voiceID":42,"langID":"en-US"},{"voiceID":42,"langID":"en-US"}]}]}
                """),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var response = await host.GetAsync("/v1/models", Bazaar, Kugel, UVoice);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("Text model", (string?)models["bazaarlink/vendor/Model"]!["description"]);
        Assert.Equal("speech", (string?)models["kugelaudio/kugel-3"]!["type"]);
        Assert.Equal("speech", (string?)models["kugelaudio/kugel-3.5"]!["type"]);
        Assert.Equal("Reader (EN-US)", (string?)models["uvoiceai/tts/42"]!["name"]);
        Assert.Equal(2, host.Requests.Count);
        var bazaar = Assert.Single(host.Requests, request => request.Host == "bazaarlink.ai");
        Assert.Equal("/api/v1/models", bazaar.Path);
        Assert.Equal("Bearer fixture-bazaar", bazaar.Headers["Authorization"]);
        var voices = Assert.Single(host.Requests, request => request.Host == "uvoice.app");
        Assert.Equal("/?getVoice=true&filter=All&source=API-DOCS", voices.Path);
        Assert.False(voices.Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/messages", true)]
    [InlineData("/api/chat", true)]
    public async Task BazaarLink_keeps_native_text_routes_and_uses_Responses_for_Vercel(string route, bool stream)
    {
        await using var host = await Start(request => route == "/api/chat" && request.Path == "/api/v1/responses"
            ? FixtureHost.Sse(
                """{"type":"response.output_text.delta","sequence_number":0,"item_id":"msg_1","content_index":0,"output_index":0,"delta":"hello"}""",
                """{"type":"response.completed","sequence_number":1,"response":{"id":"resp_1","created_at":1700000000,"status":"completed","output":[],"metadata":{"tracing":{"shards":[5]}},"future_response":{"flags":[true]}}}""")
            : FixtureHost.Reply(request with { Path = request.Path[4..] }));
        const string model = "bazaarlink/vendor/Model";
        var payload = GatewayTests.Request(route, model, stream);
        var native = JsonNode.Parse("""{"future":{"nested":[1,{"enabled":true}]},"model":"override","authorization":"override"}""")!;
        if (route == "/api/chat") payload["providerMetadata"] = new JsonObject { ["bazaarlink"] = native };
        else payload["bazaarlink"] = native;
        using var response = await host.PostAsync(route, payload.ToJsonString(), Bazaar, ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta"));
        var content = await GatewayTests.Success(response);
        Assert.Contains("hello", content);
        Assert.Contains(route == "/api/chat" ? "text-delta" : route == "/v1/messages" ? "future_content" : "future_response", content);
        if (route == "/api/chat")
        {
            var metadata = GatewayTests.Part(content, "finish")["messageMetadata"]!["providerMetadata"]!["bazaarlink"]!;
            Assert.True((bool?)metadata["raw"]!["future_response"]!["flags"]![0]);
            Assert.Equal(5, (int?)metadata["metadata"]!["tracing"]!["shards"]![0]);
        }
        var request = Assert.Single(host.Requests);
        Assert.Equal(("bazaarlink.ai", route == "/api/chat" ? "/api/v1/responses" : $"/api{route}"), (request.Host, request.Path));
        Assert.Equal("Bearer fixture-bazaar", request.Headers["Authorization"]);
        Assert.Equal(stream, request.Stream);
        Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
        Assert.True((bool?)request.Body["future"]!["nested"]![1]!["enabled"]);
        Assert.DoesNotContain("override", request.RawBody);
        if (route == "/v1/messages") Assert.Equal("fixture-beta", request.Headers["anthropic-beta"]);
    }

    [Fact]
    public async Task KugelAudio_uses_regional_auth_preserves_nested_settings_and_reports_actual_audio()
    {
        await using var host = await Start(_ =>
        {
            var response = Audio("application/octet-stream");
            response.Headers.Add("X-Audio-Format", "pcm_24000");
            response.Headers.Add("X-Request-Id", "fixture-request");
            response.Headers.Add("Set-Cookie", "session=not-public");
            return response;
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"kugelaudio/kugel-3.5","text":"Hello there","voice":"12","language":"en","outputFormat":"mp3","instructions":"Read softly",
             "providerOptions":{"kugelaudio":{"voice_id":"999","model_id":"override","text":"override","advanced":{"gains":[0.25,0.5]}}}}
            """, ("X-KugelAudio-Key", "eu-fixture-kugel"));
        var result = await Body(response);
        Assert.Equal(("pcm", "audio/pcm", "AQID"), ((string?)result["audio"]!["format"], (string?)result["audio"]!["mediaType"], (string?)result["audio"]!["base64"]));
        Assert.Equal("instructions", (string?)result["warnings"]![0]!["feature"]);
        Assert.Equal("pcm_24000", (string?)result["providerMetadata"]!["kugelaudio"]!["reportedAudioFormat"]);
        var headers = result["providerMetadata"]!["kugelaudio"]!["headers"]!.AsObject();
        Assert.Contains(headers, item => item.Key.Equals("X-Request-Id", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("not-public", result.ToJsonString());
        var request = Assert.Single(host.Requests);
        Assert.Equal(("api.eu.kugelaudio.com", "/v1/tts/generate"), (request.Host, request.Path));
        Assert.Equal("Bearer fixture-kugel", request.Headers["Authorization"]);
        Assert.Equal(12, (int?)request.Body!["voice_id"]);
        Assert.Equal("kugel-3.5", (string?)request.Body["model_id"]);
        Assert.Equal("Hello there", (string?)request.Body["text"]);
        Assert.Equal("en", (string?)request.Body["language"]);
        Assert.Equal(0.5, (double?)request.Body["advanced"]!["gains"]![1]);
    }

    [Theory]
    [InlineData("/v1/chat/completions", false)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/messages", false)]
    [InlineData("/api/chat", true)]
    public async Task Speech_models_use_existing_chat_contracts(string route, bool stream)
    {
        await using var host = await Start(_ => Audio("audio/wav"));
        var kugel = GatewayTests.Request(route, "kugelaudio/kugel-3", stream);
        var native = JsonNode.Parse("""{"voice_id":"18","future":{"flags":[true]}}""")!;
        if (route == "/api/chat") kugel["providerMetadata"] = new JsonObject { ["kugelaudio"] = native };
        else kugel["kugelaudio"] = native;
        using var first = await host.PostAsync(route, kugel.ToJsonString(), Kugel);
        Assert.Contains("AQID", await GatewayTests.Success(first));
        var request = Assert.Single(host.Requests);
        Assert.Equal("api.kugelaudio.com", request.Host);
        Assert.Equal(18, (int?)request.Body!["voice_id"]);
        Assert.True((bool?)request.Body["future"]!["flags"]![0]);

        var uvoice = GatewayTests.Request(route, "uvoiceai/tts/local", stream);
        using var second = await host.PostAsync(route, uvoice.ToJsonString(), UVoice);
        Assert.Contains("AQID", await GatewayTests.Success(second));
        Assert.Equal("local", (string?)host.Requests.Last().Body!["settings"]!["voiceID"]);
    }

    [Fact]
    public async Task UVoiceAI_downloads_URL_output_without_credentials_and_retains_safe_native_response()
    {
        const string url = "https://hearme.blob.core.windows.net/audiostorage/output.mp3?sig=fixture-private";
        await using var host = await Start(request => request.Host == "api.uvoice.ai"
            ? FixtureHost.Json($$"""{"url":"{{url}}","trace":{"cost":[0.1]},"api_key":"not-public","echo":"{{UVoice.Item2}}"}""")
            : Audio("audio/mpeg"));
        using var response = await host.PostAsync("/api/speech", """
            {"model":"uvoiceai/tts/voice1","text":"Hello there","voice":"ignored","language":"en","speed":1.2,"outputFormat":"wav",
             "providerOptions":{"uvoiceai":{"voiceID":"override","outputType":"url","volume":0.8,"key":-2,"autoBreak":true,"future":{"style":["calm"]}}}}
            """, UVoice);
        var result = await Body(response);
        Assert.Equal("mp3", (string?)result["audio"]!["format"]);
        Assert.Equal(2, result["warnings"]!.AsArray().Count);
        var metadata = result["providerMetadata"]!["uvoiceai"]!["response"]!;
        Assert.Equal(0.1, (double?)metadata["trace"]!["cost"]![0]);
        Assert.DoesNotContain("fixture-private", metadata.ToJsonString());
        Assert.DoesNotContain("not-public", metadata.ToJsonString());
        Assert.DoesNotContain(UVoice.Item2, metadata.ToJsonString());
        Assert.Collection(host.Requests, request =>
        {
            Assert.Equal(("api.uvoice.ai", "/generate"), (request.Host, request.Path));
            Assert.Equal("Bearer fixture-uvoice", request.Headers["Authorization"]);
            var settings = request.Body!["settings"]!;
            Assert.Equal("voice1", (string?)settings["voiceID"]);
            Assert.Equal(1.2, (double)settings["speed"]!, 4);
            Assert.Equal(0.8, (double?)settings["volume"]);
            Assert.True((bool?)settings["autoBreak"]);
            Assert.Equal("calm", (string?)settings["future"]!["style"]![0]);
            Assert.Null(settings["language"]);
        }, request =>
        {
            Assert.Equal(("hearme.blob.core.windows.net", "/audiostorage/output.mp3?sig=fixture-private"), (request.Host, request.Path));
            Assert.False(request.Headers.ContainsKey("Authorization"));
        });
    }

    [Fact]
    public async Task Speech_endpoints_preserve_binary_and_stream_shapes_and_reject_invalid_options_before_network()
    {
        await using var host = await Start(_ => Audio("audio/wav"));
        using var invalidVoice = await host.PostAsync("/v1/audio/speech", """{"model":"kugelaudio/kugel-3","input":"hello","voice":"alloy"}""", Kugel);
        using var invalidVolume = await host.PostAsync("/api/speech", """
            {"model":"uvoiceai/tts/voice","text":"hello","providerOptions":{"uvoiceai":{"volume":4}}}
            """, UVoice);
        Assert.Equal(HttpStatusCode.BadRequest, invalidVoice.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidVolume.StatusCode);
        Assert.Empty(host.Requests);

        using var binary = await host.PostAsync("/v1/audio/speech", """{"model":"uvoiceai/tts/voice","input":"hello"}""", UVoice);
        Assert.Equal(HttpStatusCode.OK, binary.StatusCode);
        Assert.Equal("audio/wav", binary.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await binary.Content.ReadAsByteArrayAsync());
        using var stream = await host.PostAsync("/api/speech/stream", """
            {"model":"kugelaudio/kugel-3","voice":"7","text":[{"text":"hello"}]}
            """, Kugel);
        var sse = await GatewayTests.Success(stream);
        Assert.Contains("AQID", sse);
        Assert.Contains("kugelaudio", sse);
    }

    [Fact]
    public async Task UVoiceAI_never_fetches_an_untrusted_audio_URL()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"url":"https://untrusted.invalid/speech.mp3"}"""));
        using var response = await host.PostAsync("/api/speech", """
            {"model":"uvoiceai/tts/voice","text":"hello","providerOptions":{"uvoiceai":{"outputType":"url"}}}
            """, UVoice);
        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain("untrusted.invalid", await response.Content.ReadAsStringAsync());
        Assert.Equal("api.uvoice.ai", Assert.Single(host.Requests).Host);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddBazaarLink().AddKugelAudio().AddUVoiceAI(),
            additionalHttpClients: ["bazaarlink", "kugelaudio", "uvoiceai", "uvoiceai-public"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Audio(string contentType) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(contentType) } }
    };
}
