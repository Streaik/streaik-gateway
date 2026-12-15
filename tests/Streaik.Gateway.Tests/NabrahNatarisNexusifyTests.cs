using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.Nabrah;
using Streaik.Providers.Nataris;
using Streaik.Providers.Nexusify;

namespace Streaik.Gateway.Tests;

public sealed class NabrahNatarisNexusifyTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Speech = "/v1/audio/speech", Transcription = "/v1/audio/transcriptions";
    private const string Synth = "/api/ext/tts/generations", Upload = "/api/ext/stt/async-transcribe", Poll = "/api/ext/stt/jobs/job_7";
    private static readonly (string Name, string Value) Nabrah = ("X-Nabrah-Key", "fixture-nabrah"),
        Nataris = ("X-Nataris-Key", "fixture-nataris"), Nexusify = ("X-Nexusify-Key", "fixture-nexusify");

    [Fact]
    public async Task Discovery_combines_Nataris_live_and_static_models_and_advertises_only_implemented_modalities()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.nataris.ai", request.Host);
            Assert.Equal("/v1/models", request.Path);
            Assert.Equal("Bearer " + Nataris.Value, request.Headers["Authorization"]);
            return FixtureHost.Json("""{"data":[{"id":"native/model","contextLength":16384,"name":"Live Model"},{"id":"nataris-fast"}]}""");
        });
        using var response = await host.GetAsync("/v1/models", Nabrah, Nataris, Nexusify);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(item => (string)item!["id"]!);

        Assert.Equal(16384, (int?)models["nataris/native/model"]!["context_window"]);
        Assert.Equal("Live Model", (string?)models["nataris/native/model"]!["name"]);
        Assert.Contains("nataris/nataris-fast", models.Keys);
        Assert.Contains("nataris/nataris-balanced", models.Keys);
        Assert.Contains("nataris/nataris-quality", models.Keys);
        Assert.Equal("speech", (string?)models["nabrah/nabrah_tts_v1"]!["type"]);
        Assert.Equal("transcription", (string?)models["nabrah/transcription"]!["type"]);
        Assert.Equal("language", (string?)models["nexusify/gpt-5"]!["type"]);
        Assert.DoesNotContain(models.Values, item => ((string)item!["id"]!).StartsWith("nexusify/") && (string?)item["type"] == "image");
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Nataris_chat_and_compatibility_routes_forward_flat_text_and_native_options(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var body = TextRequest(route, "nataris/nataris-fast", stream);
        AddOptions(body, route, "nataris");
        using var response = await host.PostAsync(route, body.ToJsonString(), Nataris);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.nataris.ai", sent.Host);
        Assert.Equal(Chat, sent.Path);
        Assert.Equal(stream, (bool?)sent.Body!["stream"]);
        Assert.Equal("nataris-fast", (string?)sent.Body["model"]);
        Assert.Contains("first", (string)sent.Body["messages"]![0]!["content"]!);
        Assert.Contains("second", (string)sent.Body["messages"]![0]!["content"]!);
        AssertNativeOptions(sent, "nataris");
    }

    [Theory]
    [InlineData(Responses, false, Responses)]
    [InlineData(Responses, true, Responses)]
    [InlineData(Chat, false, Chat)]
    [InlineData(Messages, false, Chat)]
    [InlineData(Messages, true, Chat)]
    [InlineData(Vercel, true, Chat)]
    public async Task Nexusify_uses_native_Responses_and_Chat_based_compatibility(string route, bool stream, string upstream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var body = TextRequest(route, "nexusify/gpt-5", stream);
        AddOptions(body, route, "nexusify");
        using var response = await host.PostAsync(route, body.ToJsonString(), Nexusify);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route == Responses) Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.nexusify.co", sent.Host);
        Assert.Equal(upstream, sent.Path);
        Assert.Equal(stream, (bool?)sent.Body!["stream"]);
        Assert.Equal("gpt-5", (string?)sent.Body["model"]);
        Assert.Equal("Bearer " + Nexusify.Value, sent.Headers["Authorization"]);
        AssertNativeOptions(sent, "nexusify");
    }

    [Theory]
    [InlineData(Speech, false)]
    [InlineData(Speech, true)]
    [InlineData(Chat, false)]
    [InlineData(Responses, false)]
    [InlineData(Messages, false)]
    [InlineData(Vercel, false)]
    public async Task Nabrah_speech_preserves_voice_format_and_native_options(string route, bool stream)
    {
        await using var host = await Start(_ => BinaryAudio());
        var body = route == Speech ? new JsonObject { ["model"] = "nabrah/nabrah_tts_v1", ["input"] = "test" }
            : TextRequest(route, "nabrah/nabrah_tts_v1", stream: false, multipartText: false);
        if (stream) body["stream_format"] = "sse";
        var options = JsonNode.Parse("""{"voice":"voice-project","response_format":"wav","dialect":{"name":"ar"},"stream":false,"api_key":"not-a-key"}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { ["nabrah"] = options };
        else body["nabrah"] = options;

        using var response = await host.PostAsync(route, body.ToJsonString(), Nabrah);
        if (route == Speech && !stream)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("audio/wav", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        }
        else Assert.Contains("AQID", await GatewayTests.Success(response));

        var sent = Assert.Single(host.Requests);
        AssertNabrah(sent, Synth, "POST");
        Assert.Equal("nabrah_tts_v1", (string?)sent.Body!["model"]);
        Assert.Equal("test", (string?)sent.Body["input"]);
        Assert.Equal("wav", (string?)sent.Body["response_format"]);
        Assert.Equal("voice-project", (string?)sent.Body["voice"]);
        Assert.Equal("ar", (string?)sent.Body["dialect"]!["name"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        Assert.Null(sent.Body["api_key"]);
    }

    [Fact]
    public async Task Nabrah_polls_the_transcription_job_and_returns_raw_safe_metadata_on_chat()
    {
        await using var host = await Start(request => request.Path == Upload
            ? FixtureHost.Json("""{"id":"job_7","status":"queued"}""") : CompletedJob());
        using var response = await host.PostAsync(Vercel, """
            {"model":"nabrah/transcription","messages":[{"id":"user-1","role":"user","parts":[{"type":"file","filename":"clip.wav","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}],
             "providerMetadata":{"nabrah":{"hints":["one","two"],"settings":{"punctuate":true},"audio_file":"wrong","api_key":"not-a-key"}}}
            """, Nabrah);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("transcribed", wire);
        Assert.Contains("job_7", wire);
        Assert.Contains("native_detail", wire);
        Assert.DoesNotContain(Nabrah.Value, wire);

        Assert.Collection(host.Requests, sent =>
        {
            AssertNabrah(sent, Upload, "POST");
            Assert.Contains("name=audio_file", sent.RawBody);
            Assert.Contains("clip.wav", sent.RawBody);
            Assert.Contains("name=hints", sent.RawBody);
            Assert.Contains("one", sent.RawBody);
            Assert.Contains("two", sent.RawBody);
            Assert.Contains("{\"punctuate\":true}", sent.RawBody);
            Assert.DoesNotContain("wrong", sent.RawBody);
            Assert.DoesNotContain("not-a-key", sent.RawBody);
        }, sent => AssertNabrah(sent, Poll, "GET"));
    }

    [Fact]
    public async Task Nabrah_OpenAI_transcription_stream_emits_completion_in_the_existing_wire_format()
    {
        await using var host = await Start(_ => CompletedJob());
        using var form = new MultipartFormDataContent();
        using var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new("audio/wav");
        form.Add(audio, "file", "clip.wav");
        form.Add(new StringContent("nabrah/transcription"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new StringContent("""{"nabrah":{"hint":"native-hint"}}"""), "providerOptions");
        using var response = await host.PostFormAsync(Transcription, form, Nabrah);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("transcript.text.delta", wire);
        Assert.Contains("transcript.text.done", wire);
        Assert.Contains("transcribed", wire);
        var sent = Assert.Single(host.Requests);
        AssertNabrah(sent, Upload, "POST");
        Assert.Contains("native-hint", sent.RawBody);
        Assert.DoesNotContain("name=stream", sent.RawBody);
    }

    private static JsonObject TextRequest(string route, string model, bool stream, bool multipartText = true)
    {
        var prompt = JsonNode.Parse(route switch
        {
            Chat when multipartText => """{"messages":[{"role":"user","content":[{"type":"text","text":"first"},{"type":"text","text":"second"}]}]}""",
            Responses when multipartText => """{"input":[{"role":"user","content":[{"type":"input_text","text":"first"},{"type":"input_text","text":"second"}]}]}""",
            Messages when multipartText => """{"max_tokens":32,"messages":[{"role":"user","content":[{"type":"text","text":"first"},{"type":"text","text":"second"}]}]}""",
            Vercel when multipartText => """{"messages":[{"id":"user-1","role":"user","parts":[{"type":"text","text":"first"},{"type":"text","text":"second"}]}]}""",
            Responses => """{"input":"test"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"test"}]}""",
            Vercel => """{"messages":[{"id":"user-1","role":"user","parts":[{"type":"text","text":"test"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"test"}]}"""
        })!.AsObject();
        prompt["model"] = model;
        if (route != Vercel) prompt["stream"] = stream;
        return prompt;
    }

    private static void AddOptions(JsonObject body, string route, string provider)
    {
        var options = JsonNode.Parse("""{"vendor_config":{"switches":[true,null,3]},"model":"wrong","authorization":"not-a-key"}""");
        if (route == Vercel) body["providerMetadata"] = new JsonObject { [provider] = options };
        else body[provider] = options;
    }

    private static void AssertNativeOptions(FixtureHost.UpstreamRequest sent, string provider)
    {
        Assert.Equal("[true,null,3]", sent.Body!["vendor_config"]!["switches"]!.ToJsonString());
        Assert.Null(sent.Body[provider]);
        Assert.Null(sent.Body["providerMetadata"]);
        Assert.Null(sent.Body["authorization"]);
    }

    private static void AssertNabrah(FixtureHost.UpstreamRequest sent, string path, string method)
    {
        Assert.Equal("api.nabrah.ai", sent.Host);
        Assert.Equal(path, sent.Path);
        Assert.Equal(method, sent.Method);
        Assert.Equal(Nabrah.Value, sent.Headers["X-API-Key"]);
        Assert.False(sent.Headers.ContainsKey("Authorization"));
    }

    private static HttpResponseMessage BinaryAudio()
    {
        var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new("application/octet-stream");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage CompletedJob() => FixtureHost.Json("""
        {"id":"job_7","status":"completed","result":{"text_result":"transcribed","audio_duration":1.25},"native_detail":{"flag":true},"api_key":"fixture-nabrah"}
        """);

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddNabrah().AddNataris().AddNexusify(),
            additionalHttpClients: ["nabrah", "nataris", "nexusify"]);
}
