using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class StellarBaseMenaVoiceTests
{
    private static readonly (string Name, string Value) Stellar = ("x-stellarbase-key", "fixture-stellar-key");
    private static readonly (string Name, string Value) Mena = ("x-menavoice-key", "fixture-mena-key");
    private static readonly string[] Policies = ["cheap-first", "fast-first", "best", "balanced", "code", "long-context"];
    private const string Catalog = """
        {"data":[{"id":"lab/multi","endpoints":["/v1/chat/completions","/v1/embeddings","/v1/ocr"],"context_length":8192},
        {"id":"image-test","endpoints":["/v1/images/generations","/v1/images/edits"]},
        {"id":"speech-test","endpoints":["/v1/audio/transcriptions"]},{"id":"ocr-only","endpoints":["/v1/ocr"]},
        {"id":"diarization-only","endpoints":["/v1/audio/diarization"]},{"id":"@route:balanced","endpoints":["/v1/chat/completions"]}]}
        """;

    [Fact]
    public async Task DiscoveryPublishesSupportedTypesAndVoiceSlugsWithoutLeakingKeys()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(request.Headers["Authorization"] == $"Bearer {Stellar.Value}" ? Catalog : """{"data":[]}"""),
            "/api/tts/voices" => FixtureHost.Json("""{"voices":[{"id":"layla","nameEn":"Layla","descEn":"Bright"},{"id":"layla"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Stellar, Mena);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        var stellarModels = models.Where(model => Text(model, "id").StartsWith("stellarbase/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(10, stellarModels.Length);
        Assert.Equal(new[] { "embedding", "language" }, stellarModels.Where(model => Text(model, "id") == "stellarbase/lab/multi")
            .Select(model => Text(model, "type")).Order().ToArray());
        Assert.All(Policies, policy => Assert.Single(stellarModels, model => Text(model, "id") == $"stellarbase/@route:{policy}" && Text(model, "type") == "language"));
        Assert.DoesNotContain(stellarModels, model => Text(model, "id").Contains("ocr", StringComparison.Ordinal));
        Assert.DoesNotContain(stellarModels, model => Text(model, "id").Contains("diarization", StringComparison.Ordinal));
        foreach (var quality in new[] { "flash", "pro", "v2" })
        {
            var voice = Assert.Single(models, model => Text(model, "id") == $"menavoice/{quality}/layla");
            Assert.Equal("speech", Text(voice, "type"));
            Assert.Equal("voice", Assert.Single(voice!["tags"]!.AsArray())!.GetValue<string>());
            Assert.Equal(models.Single(model => Text(model, "id") == $"menavoice/{quality}")!["pricing"]!.ToJsonString(), voice["pricing"]!.ToJsonString());
        }
        Assert.DoesNotContain(models, model => Text(model, "id") == "menavoice/clone/layla");
        var voices = Assert.Single(host.Requests, request => request.Path == "/api/tts/voices");
        Assert.Equal("api.menavoice.ai", voices.Host);
        Assert.False(voices.Headers.ContainsKey("x-api-key"));
        Assert.False(voices.Headers.ContainsKey("Authorization"));
        var catalog = Assert.Single(host.Requests, request => request.Path == "/v1/models");
        Assert.Equal("cloud.stellarbase.ai", catalog.Host);
        Assert.Equal($"Bearer {Stellar.Value}", catalog.Headers["Authorization"]);
        using var other = await host.GetAsync("/v1/models", (Stellar.Name, "fixture-other-stellar-key"));
        Assert.DoesNotContain("lab/multi", await GatewayTests.Success(other));
    }

    [Theory]
    [InlineData("cheap-first", "vendor/selected", false)]
    [InlineData("fast-first", null, false)]
    [InlineData("best", " ", false)]
    [InlineData("balanced", "vendor/selected", true)]
    [InlineData("code", null, true)]
    [InlineData("long-context", " ", true)]
    public async Task RoutedChatForwardsPolicyAndUsesStandardResponseModel(string policy, string? selected, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal($"Bearer {Stellar.Value}", request.Headers["Authorization"]);
            Assert.Equal($"@route:{policy}", Text(request.Body, "model"));
            Assert.Equal("hello", Text(request.Body!["messages"]![0], "content"));
            Assert.Equal(0.7, request.Body["temperature"]!.GetValue<double>());
            Assert.Equal(24, request.Body["max_tokens"]!.GetValue<int>());
            Assert.False(request.Body.AsObject().ContainsKey("stream_options"));
            var field = selected is null ? "" : $",\"model\":{System.Text.Json.JsonSerializer.Serialize(selected)}";
            return stream ? FixtureHost.Sse(
                $$"""{"id":"route_test","created":1,"choices":[{"index":0,"delta":{"role":"assistant","content":"hello"},"finish_reason":"stop"}]{{field}}}""",
                """{"id":"route_test","created":1,"choices":[],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}}""", "[DONE]")
                : FixtureHost.Json($$"""{"id":"route_test","created":1,"object":"chat.completion","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3}{{field}}}""");
        });
        using var response = await host.PostAsync("/v1/chat/completions", $$"""
            {"model":"stellarbase/@route:{{policy}}","messages":[{"role":"user","content":[{"type":"text","text":"hello"}]}],
             "temperature":0.7,"max_tokens":24,"stream":{{(stream ? "true" : "false")}}}
            """, Stellar);
        var output = await GatewayTests.Success(response);
        var model = string.IsNullOrWhiteSpace(selected) ? $"stellarbase/@route:{policy}" : $"stellarbase/{selected}";
        var frames = stream ? output.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])).ToArray()
            : [JsonNode.Parse(output)];
        Assert.NotEmpty(frames);
        Assert.All(frames, frame => Assert.Equal(model, Text(frame, "model")));
        Assert.Equal(3, frames[^1]!["usage"]!["total_tokens"]!.GetValue<int>());
    }

    [Fact]
    public async Task StellarCloudBridgesRoutedChatToVercelAndHandlesEmbeddingsAndImages()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(Catalog),
            "/v1/chat/completions" => FixtureHost.Sse("""{"id":"route_test","model":"lab/chosen","choices":[{"index":0,"delta":{"role":"assistant","content":"hello"},"finish_reason":"stop"}]}""", "[DONE]"),
            "/v1/embeddings" => FixtureHost.Json("""{"object":"list","model":"lab/multi","data":[{"object":"embedding","index":0,"embedding":[0.5]}]}"""),
            "/v1/images/generations" or "/v1/images/edits" => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var chat = await host.PostAsync("/api/chat", """
            {"model":"stellarbase/@route:balanced","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}
            """, Stellar);
        var turn = await GatewayTests.Success(chat);
        Assert.Contains("stellarbase/lab/chosen", turn);
        using var embeddings = await host.PostAsync("/v1/embeddings", """{"model":"stellarbase/lab/multi","input":["one","two"]}""", Stellar);
        Assert.Contains("0.5", await GatewayTests.Success(embeddings));
        Assert.Equal("two", host.Requests.Single(request => request.Path == "/v1/embeddings").Body!["input"]![1]!.GetValue<string>());
        using var generate = await host.PostAsync("/v1/images/generations", """{"model":"stellarbase/image-test","prompt":"draw","size":"1024x1024"}""", Stellar);
        Assert.Contains("AQID", await GatewayTests.Success(generate));
        Assert.Equal("b64_json", Text(host.Requests.Single(request => request.Path == "/v1/images/generations").Body, "response_format"));
        using var form = new MultipartFormDataContent { { new StringContent("stellarbase/image-test"), "model" }, { new StringContent("edit"), "prompt" } };
        AddFile(form, "image[]", "one.png", "image/png");
        AddFile(form, "image[]", "two.png", "image/png");
        using var edit = await host.PostFormAsync("/v1/images/edits", form, Stellar);
        Assert.Contains("AQID", await GatewayTests.Success(edit));
        var upload = host.Requests.Single(request => request.Path == "/v1/images/edits").RawBody!;
        Assert.Contains("one.png", upload);
        Assert.Contains("two.png", upload);
        Assert.Contains("image[]", upload);
        Assert.DoesNotContain("stellarbase/image-test", upload);
    }

    [Fact]
    public async Task MenaSpeechReturnsDecodedMp3AndPassesNativeDialogueAndDialect()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/api/tts", request.Path);
            Assert.Equal(Mena.Value, request.Headers["x-api-key"]);
            Assert.False(request.Headers.ContainsKey(Mena.Name));
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return FixtureHost.Json("""{"audio":"AQID","mimeType":"audio/mpeg","voice":"layla,noura","characters":6}""");
        });
        using var native = await host.PostAsync("/v1/audio/speech", """
            {"model":"menavoice/pro/layla","voice":"ignored","dialectId":"egyptian",
             "segments":[{"text":"مرحبا","voiceId":"noura","dialectId":"msa"}]}
            """, Mena);
        native.EnsureSuccessStatusCode();
        Assert.Equal("audio/mpeg", native.Content.Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await native.Content.ReadAsByteArrayAsync());
        var dialogue = Assert.Single(host.Requests).Body!;
        Assert.Equal("pro", Text(dialogue, "quality"));
        Assert.Equal("layla", Text(dialogue, "voiceId"));
        Assert.Equal("egyptian", Text(dialogue, "dialectId"));
        Assert.Equal("noura", Text(dialogue["segments"]![0], "voiceId"));
        Assert.Null(dialogue["text"]);
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"menavoice/clone","text":"مرحبا","providerOptions":{"menavoice":{"voiceId":"library-voice"}}}
            """, Mena);
        var body = await GatewayTests.Success(speech);
        Assert.Contains("AQID", body);
        Assert.Contains("\"characters\":6", body);
        Assert.Equal("library-voice", Text(host.Requests.Last().Body, "voiceId"));
        using var chat = await host.PostAsync("/api/chat", """
            {"model":"menavoice/v2/layla","providerMetadata":{"menavoice":{"dialectId":"saudi"}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}
            """, Mena);
        Assert.Contains("AQID", await GatewayTests.Success(chat));
        Assert.Equal("saudi", Text(host.Requests.Last().Body, "dialectId"));
    }

    [Fact]
    public async Task TranscriptionUsesNativeFileFieldsAndPreservesFormatsAndEmptyText()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json(Catalog),
            "/v1/audio/transcriptions" => request.RawBody!.Contains("\r\nvtt\r\n", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("WEBVTT\n\n", Encoding.UTF8, "text/plain") }
                : FixtureHost.Json("""{"text":"hello"}"""),
            "/api/stt/transcribe" => FixtureHost.Json("""{"text":"","minutes":0.1,"mimeType":"audio/wav"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var stellarForm = AudioForm("stellarbase/speech-test", "cs", "vtt");
        using var captions = await host.PostFormAsync("/v1/audio/transcriptions", stellarForm, Stellar);
        Assert.Equal("text/vtt", captions.Content.Headers.ContentType!.MediaType);
        Assert.Equal("WEBVTT\n\n", await GatewayTests.Success(captions));
        var stellar = Assert.Single(host.Requests);
        Assert.Contains("name=file", stellar.RawBody);
        Assert.Contains("\r\ncs\r\n", stellar.RawBody);
        using var stellarChat = await host.PostAsync("/api/chat", """
            {"model":"stellarbase/speech-test","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}]}
            """, Stellar);
        Assert.Contains("hello", await GatewayTests.Success(stellarChat));

        using var menaForm = AudioForm("menavoice/speech-to-text", "ar-EG", "json");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", menaForm, Mena);
        var result = JsonNode.Parse(await GatewayTests.Success(transcript));
        Assert.Equal("", Text(result, "text"));
        Assert.Equal("audio/wav", Text(result, "mimeType"));
        Assert.Equal(0.1, result!["minutes"]!.GetValue<double>());
        var mena = host.Requests.Last();
        Assert.Equal(Mena.Value, mena.Headers["x-api-key"]);
        Assert.Contains("name=audio", mena.RawBody);
        Assert.Contains("\r\nar-EG\r\n", mena.RawBody);
        Assert.DoesNotContain("response_format", mena.RawBody);
        Assert.DoesNotContain("speech-to-text", mena.RawBody);
        using var vercel = await host.PostAsync("/api/transcriptions", """
            {"model":"menavoice/speech-to-text","audio":"AQID","mediaType":"audio/wav","providerOptions":{"menavoice":{"language":"ar-EG"}}}
            """, Mena);
        var vercelBody = JsonNode.Parse(await GatewayTests.Success(vercel));
        Assert.Equal("", Text(vercelBody, "text"));
        Assert.Equal(0.1, vercelBody!["providerMetadata"]!["menavoice"]!["minutes"]!.GetValue<double>());
    }

    [Fact]
    public async Task OversizeMenaUploadIsRejectedAndStellarRateLimitStatusSurvives()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            var reply = FixtureHost.Json("""{"error":{"type":"rate_limit_exceeded","message":"Wait before retrying"}}""");
            reply.StatusCode = HttpStatusCode.TooManyRequests;
            reply.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(4));
            return reply;
        });
        using var large = AudioForm("menavoice/speech-to-text", "", "json", 25 * 1024 * 1024 + 1);
        using var oversize = await host.PostFormAsync("/v1/audio/transcriptions", large, Mena);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversize.StatusCode);
        Assert.Empty(host.Requests);
        using var stellar = AudioForm("stellarbase/speech-test", "", "json");
        using var limited = await host.PostFormAsync("/v1/audio/transcriptions", stellar, Stellar);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Contains("Wait before retrying", await limited.Content.ReadAsStringAsync());
    }

    private static MultipartFormDataContent AudioForm(string model, string language, string format, int size = 3)
    {
        var form = new MultipartFormDataContent { { new StringContent(model), "model" }, { new StringContent(format), "response_format" } };
        if (language.Length > 0) form.Add(new StringContent(language), "language");
        AddFile(form, "file", "clip.wav", "audio/wav", size);
        return form;
    }

    private static void AddFile(MultipartFormDataContent form, string field, string name, string mime, int size = 3)
    {
        var file = new ByteArrayContent(new byte[size]);
        file.Headers.ContentType = new(mime);
        form.Add(file, field, name);
    }

    private static string Text(JsonNode? node, string key) => node![key]!.GetValue<string>();

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, stellarBaseMenaVoice: true);
}
