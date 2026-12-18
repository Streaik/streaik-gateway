using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class TogetherTranscriptionTests
{
    private const string FileRoute = "/v1/audio/transcriptions";
    private const string SecretRoute = "/v1/realtime/client_secrets";
    private const string Whisper = "openai/whisper-large-v3";
    private const string Parakeet = "nvidia/parakeet-tdt-0.6b-v3";
    private const string Nemotron = "nvidia/nemotron-3-asr-streaming-0.6b";
    private const string Nemotron35 = "nvidia/nemotron-3.5-asr-streaming-0.6b";
    private static readonly (string, string) Key = ("X-Together-Key", "together-fixture");

    [Fact]
    public async Task Discovery_corrects_the_listed_models_without_changing_unrelated_types()
    {
        var kimi = new[] { "kimi-k2.6", "kimi-k2.7-code", "kimi-k2.7-code-highspeed", "kimi-k3", "kimi-k3.1-pro" };
        var together = new[] { Whisper, Parakeet, Nemotron, Nemotron35 };
        var hidden = new[] { "deepgram/flux", "deepgram/nova-3-en", "deepgram/nova-3-multi", "facebook/cwm" };
        await using var host = await FixtureHost.StartAsync(r => (r.Host, r.Path) switch
        {
            ("api.moonshot.ai", "/v1/models") => FixtureHost.Json(JsonSerializer.Serialize(new { data = Models(kimi.Append("unrelated")) })),
            ("api.moonshot.ai", "/v1/agents") => FixtureHost.Json("""{"items":[]}"""),
            ("api.together.ai", "/v1/models") => FixtureHost.Json(JsonSerializer.Serialize(Models(together.Concat(hidden).Append("project/custom")))),
            ("api.together.ai", "/v2/supported-models?product=PRODUCT_SERVERLESS&limit=100") => FixtureHost.Json("""{"data":[]}"""),
            _ => throw new InvalidOperationException(r.Path)
        }, compatibleChat: true, moonshotJinaBlackForestLabs: true);
        using var response = await host.GetAsync("/v1/models", Key, ("X-Moonshot-Key", "moonshot-fixture"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(model => (string)model!["id"]!, model => model!);
        Assert.All(kimi, id => Assert.Equal("language", (string?)models[$"moonshot/{id}"]["type"]));
        Assert.All(together, id =>
        {
            var model = models[$"together/{id}"];
            Assert.Equal("transcription", (string?)model["type"]);
            var tags = model["tags"]!.AsArray().Select(tag => (string?)tag).ToArray();
            Assert.Contains("realtime", tags);
            Assert.Equal(((string?)model["id"]) is "together/openai/whisper-large-v3" or "together/nvidia/parakeet-tdt-0.6b-v3", tags.Contains("transcription-file"));
        });
        Assert.All(hidden, id => Assert.False(models.ContainsKey($"together/{id}")));
        Assert.NotEqual("language", (string?)models["moonshot/unrelated"]["type"]);
        Assert.True(models.ContainsKey("together/project/custom"));

        static IEnumerable<object> Models(IEnumerable<string> ids) => ids.Select(id => new { id, type = "unknown" });
    }

    [Theory]
    [InlineData(Whisper)]
    [InlineData(Parakeet)]
    [InlineData(Nemotron)]
    [InlineData(Nemotron35)]
    public async Task Secret_uses_the_native_model_and_never_returns_the_provider_key(string model)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"value":"short-lived","expires_at":1999999999,"unexpected":"together-fixture"}"""), compatibleChat: true);
        using var response = await host.PostAsync(SecretRoute, SecretBody("together/" + model), Key);
        var json = await GatewayTests.Success(response);
        Assert.DoesNotContain("together-fixture", json);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("short-lived", (string?)JsonNode.Parse(json)!["value"]);
        Assert.Equal(1999999999L, (long?)JsonNode.Parse(json)!["expires_at"]);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(SecretRoute, upstream.Path);
        Assert.Equal("api.together.ai", upstream.Host);
        Assert.Equal("Bearer together-fixture", upstream.Headers["Authorization"]);
        Assert.True(JsonNode.DeepEquals(upstream.Body, JsonNode.Parse(SecretBody(model))));
    }

    [Fact]
    public async Task Missing_credentials_and_unlisted_models_cannot_mint_secrets()
    {
        await using var host = await FixtureHost.StartAsync(compatibleChat: true);
        using var missing = await host.PostAsync(SecretRoute, SecretBody("together/" + Whisper));
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        using var unsupported = await host.PostAsync(SecretRoute, """{"session":{"model":"together/deepgram/flux"}}""", Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Whisper)]
    [InlineData(Parakeet)]
    public async Task Batch_upload_and_chat_route_to_the_native_multipart_endpoint(string model)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"text":"hello","language":"en","duration":1,"segments":[{"start":0,"end":1,"text":"hello"}],"words":[{"word":"hello","start":0,"end":1}]}"""), compatibleChat: true);
        using var native = await host.PostFormAsync(FileRoute, Upload(model), Key);
        Assert.NotNull(JsonNode.Parse(await GatewayTests.Success(native))!["words"]);
        using var batch = await host.PostAsync("/api/transcriptions", $$$$"""{"model":"together/{{{{model}}}}","audio":"UklGRg==","mediaType":"audio/wav","providerOptions":{"together":{"language":"en"}}}""", Key);
        var transcript = JsonNode.Parse(await GatewayTests.Success(batch))!;
        Assert.Equal("together/" + model, (string?)transcript["response"]!["modelId"]);
        Assert.Equal("hello", (string?)transcript["segments"]![0]!["text"]);
        using var chat = await host.PostAsync("/api/chat", $$"""{"model":"together/{{model}}","messages":[{"id":"input","role":"user","parts":[{"type":"file","mediaType":"audio/wav","filename":"sample.wav","url":"data:audio/wav;base64,UklGRg=="}]}]}""", Key);
        Assert.Contains("hello", await GatewayTests.Success(chat));
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, r =>
        {
            Assert.Equal(FileRoute, r.Path);
            Assert.Contains("\r\n" + model + "\r\n", r.RawBody);
            Assert.Contains("RIFF", r.RawBody);
        });
    }

    [Theory]
    [InlineData(Nemotron)]
    [InlineData(Nemotron35)]
    public async Task Realtime_only_models_reject_file_upload_without_contacting_together(string model)
    {
        await using var host = await FixtureHost.StartAsync(compatibleChat: true);
        using var native = await host.PostFormAsync(FileRoute, Upload(model), Key);
        using var batch = await host.PostAsync("/api/transcriptions", $$"""{"model":"together/{{model}}","audio":"UklGRg==","mediaType":"audio/wav"}""", Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, native.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, batch.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static string SecretBody(string model) => JsonSerializer.Serialize(new { session = new { model } });

    private static MultipartFormDataContent Upload(string model)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent("together/" + model), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        var file = new ByteArrayContent("RIFF"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "sample.wav");
        return form;
    }
}
