using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class APIyiChainGPTAbacusAITests
{
    private static readonly (string, string) ApiYi = ("X-APIyi-Key", "test-apiyi");
    private static readonly (string, string) Chain = ("X-ChainGPT-Key", "test-chain");
    private static readonly (string, string) Abacus = ("X-AbacusAI-Key", "test-abacus");
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", WebChat = "/api/chat";

    [Fact]
    public async Task Models_merge_dynamic_and_static_entries_without_sharing_credentials()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Host switch
        {
            "api.apiyi.com" => FixtureHost.Json("""{"data":[{"id":"vendor/model","owned_by":"vendor"}]}"""),
            "routellm.abacus.ai" => FixtureHost.Json("""{"data":[{"id":"gpt-6-luna","owned_by":"OpenAI"},{"id":"flux_kontext_edit"}]}"""),
            _ => throw new InvalidOperationException("ChainGPT listing should be static.")
        }, apiYiChainGptAbacusAI: true);
        using var response = await host.GetAsync("/v1/models", ApiYi, Chain, Abacus);
        var models = (await Body(response))["data"]!.AsArray();
        Assert.Contains(models, m => (string?)m?["id"] == "apiyi/vendor/model" && (string?)m?["owned_by"] == "vendor" && (string?)m?["type"] == "language");
        Assert.Contains(models, m => (string?)m?["id"] == "chaingpt/general_assistant" && (string?)m?["type"] == "language");
        Assert.Contains(models, m => (string?)m?["id"] == "chaingpt/smart_contract_generator");
        Assert.Equal("decision", (string?)Assert.Single(models, m => (string?)m?["id"] == "abacusai/gpt-6-luna")!["type"]);
        Assert.Contains(models, m => (string?)m?["id"] == "abacusai/jev-latest" && (string?)m?["type"] == "decision");
        Assert.Contains(models, m => (string?)m?["id"] == "abacusai/flux_kontext_edit" && (string?)m?["type"] == "image");
        Assert.Equal(2, host.Requests.Count);
        Assert.Equal("Bearer test-apiyi", Assert.Single(host.Requests, r => r.Host == "api.apiyi.com").Headers["Authorization"]);
        Assert.Equal("Bearer test-abacus", Assert.Single(host.Requests, r => r.Host == "routellm.abacus.ai").Headers["Authorization"]);
        Assert.All(host.Requests, r => Assert.Equal("/v1/models", r.Path));
    }

    [Theory]
    [InlineData("apiyi", Chat, Chat, false)]
    [InlineData("apiyi", Responses, Chat, true)]
    [InlineData("apiyi", Messages, Chat, false)]
    [InlineData("apiyi", WebChat, Chat, true)]
    [InlineData("abacusai", Chat, Chat, true)]
    [InlineData("abacusai", Responses, Responses, false)]
    [InlineData("abacusai", Responses, Responses, true)]
    [InlineData("abacusai", Messages, Messages, false)]
    [InlineData("abacusai", Messages, Messages, true)]
    [InlineData("abacusai", WebChat, Chat, true)]
    public async Task Text_protocols_use_the_intended_upstream_and_preserve_scoped_options(string provider, string ingress, string upstream, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(FixtureHost.Reply, apiYiChainGptAbacusAI: true);
        var body = TextRequest(ingress, provider + "/vendor/Model", stream);
        var options = JsonNode.Parse("""{"future_request":{"tune":[false,7]},"model":"ignored"}""");
        if (ingress == WebChat) body["providerMetadata"] = new JsonObject { [provider] = options };
        else body[provider] = options;
        var key = provider == "apiyi" ? ApiYi : Abacus;
        using var response = await host.PostAsync(ingress, body.ToJsonString(), key, Chain, ("anthropic-version", "2023-06-01"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var request = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(upstream, request.Path);
        Assert.Equal(provider == "apiyi" ? "api.apiyi.com" : "routellm.abacus.ai", request.Host);
        Assert.Equal($"Bearer {key.Item2}", request.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
        Assert.Equal(7, (int?)request.Body["future_request"]!["tune"]![1]);
        Assert.Null(request.Body[provider]);
        Assert.Equal(stream, request.Stream);
        if (upstream == Messages) Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task APIyi_embeddings_keep_raw_body_and_safe_headers_on_the_sdk_surface()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/embeddings", request.Path);
            Assert.Equal("vendor/vector", (string?)request.Body!["model"]);
            Assert.Equal(false, (bool?)request.Body["native"]!["flag"]);
            var reply = FixtureHost.Json("""{"object":"list","model":"vendor/vector","data":[{"object":"embedding","embedding":[0.5],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2},"diagnostics":{"rank":2}}""");
            reply.Headers.Add("X-Request-Id", "embedding-id");
            reply.Headers.Add("Set-Cookie", "secret-cookie");
            return reply;
        }, apiYiChainGptAbacusAI: true);
        using var sdk = await host.PostAsync("/api/embeddings", """
            {"model":"apiyi/vendor/vector","values":["test"],"providerOptions":{"apiyi":{"native":{"flag":false}}}}
            """, ApiYi);
        var result = await Body(sdk);
        Assert.Equal(0.5, (double?)result["embeddings"]![0]![0]);
        Assert.Equal(2, (int?)result["response"]!["body"]!["diagnostics"]!["rank"]);
        Assert.Contains("embedding-id", result["response"]!["headers"]!.ToJsonString());
        Assert.DoesNotContain("secret-cookie", result.ToJsonString());
        using var native = await host.PostAsync("/v1/embeddings", """
            {"model":"apiyi/vendor/vector","input":"test","apiyi":{"native":{"flag":false}}}
            """, ApiYi);
        Assert.Equal("apiyi/vendor/vector", (string?)(await Body(native))["model"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(WebChat, true)]
    public async Task ChainGPT_translates_a_chat_turn_and_keeps_native_diagnostics(string ingress, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.chaingpt.org", request.Host);
            Assert.Equal("/chat/stream", request.Path);
            Assert.Equal("Bearer test-chain", request.Headers["Authorization"]);
            Assert.Equal("general_assistant", (string?)request.Body!["model"]);
            Assert.Equal("user: find", (string?)request.Body["question"]);
            Assert.Equal("on", (string?)request.Body["chatHistory"]);
            Assert.Equal("sdk-9", (string?)request.Body["sdkUniqueId"]);
            return stream ? FixtureHost.Sse("""{"delta":"hello ","early_diagnostics":{"hops":[1,null]}}""", """{"data":{"text":"world","diagnostics":{"hops":[2]}}}""", "[DONE]")
                : FixtureHost.Json("""{"data":{"bot":"hello world","diagnostics":{"hops":[2]}}}""");
        }, apiYiChainGptAbacusAI: true);
        var body = TextRequest(ingress, "chaingpt/general_assistant", stream);
        var options = JsonNode.Parse("""{"chatHistory":"on","sdkUniqueId":"sdk-9"}""");
        if (ingress == WebChat) body["providerMetadata"] = new JsonObject { ["chaingpt"] = options };
        else body["chaingpt"] = options;
        using var response = await host.PostAsync(ingress, body.ToJsonString(), Chain);
        var json = await GatewayTests.Success(response);
        Assert.Contains("hello ", json);
        Assert.Contains("world", json);
        Assert.Contains("diagnostics", json);
        Assert.Contains("chaingpt", json);
        if (stream) Assert.Contains("early_diagnostics", json);
    }

    [Fact]
    public async Task ChainGPT_rejects_tools_and_redacts_authentication_from_upstream_errors()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"error":{"message":"token test-chain is limited"}}""", HttpStatusCode.TooManyRequests),
            apiYiChainGptAbacusAI: true);
        using var unsupported = await host.PostAsync(Chat, """
            {"model":"chaingpt/general_assistant","messages":[{"role":"user","content":"test"}],"tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]}
            """, Chain);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Empty(host.Requests);
        using var failed = await host.PostAsync(Chat, TextRequest(Chat, "chaingpt/general_assistant", false).ToJsonString(), Chain);
        Assert.Equal(HttpStatusCode.TooManyRequests, failed.StatusCode);
        Assert.DoesNotContain("test-chain", await failed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AbacusAI_decisions_normalize_missing_counts_but_keep_the_original_body_on_the_sdk_surface()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/decisions", request.Path);
            Assert.Equal("Bearer test-abacus", request.Headers["Authorization"]);
            Assert.Equal("jev-latest", (string?)request.Body!["model"]);
            return FixtureHost.Json("""{"model":"jev-latest","answers":[{"type":"predicate","name":"flag","probability":0.9}],"usage":{"input_tokens":4},"diagnostics":{"mode":[2]}}""");
        }, apiYiChainGptAbacusAI: true);
        using var native = await host.PostAsync("/v1/decisions", """
            {"model":"abacusai/jev-latest","input":"evidence","questions":[{"type":"predicate","name":"flag","instructions":"Flag?"}]}
            """, Abacus);
        var result = await Body(native);
        Assert.Equal(0, (int?)result["usage"]!["output_tokens"]);
        Assert.Equal(4, (int?)result["usage"]!["total_tokens"]);
        Assert.Equal(2, (int?)result["diagnostics"]!["mode"]![0]);
        using var sdk = await host.PostAsync("/api/decisions", """
            {"model":"abacusai/jev-latest","state":[{"type":"json","value":{"sample":[true,null]}}],"questions":{"flag":{"type":"boolean","instructions":"Flag?"}}}
            """, Abacus);
        var verdict = await Body(sdk);
        Assert.Equal(0, (int?)verdict["usage"]!["outputTokens"]);
        Assert.Equal(2, (int?)verdict["response"]!["body"]!["diagnostics"]!["mode"]![0]);
        Assert.Null(verdict["response"]!["body"]!["usage"]!["output_tokens"]);
        var state = JsonNode.Parse((string)host.Requests.Last().Body!["input"]!)!;
        Assert.True((bool?)state["sample"]![0]);
    }

    [Fact]
    public async Task AbacusAI_images_merge_config_and_download_without_provider_auth_or_exposing_private_urls()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Host == "media.example.com")
            {
                Assert.DoesNotContain("Authorization", request.Headers.Keys, StringComparer.OrdinalIgnoreCase);
                var media = new ByteArrayContent([1, 2, 3]);
                media.Headers.ContentType = new("image/png");
                return new(HttpStatusCode.OK) { Content = media };
            }
            Assert.Equal(Chat, request.Path);
            Assert.Equal("Bearer test-abacus", request.Headers["Authorization"]);
            Assert.Equal("image", (string?)request.Body!["modalities"]![0]);
            Assert.Equal("paint", (string?)request.Body["image_config"]!["prompt"]);
            if ((string?)request.Body["model"] == "flux_kontext_edit")
                Assert.Equal("data:image/png;base64,BAUG", (string?)request.Body["messages"]![0]!["content"]![1]!["image_url"]!["url"]);
            else
            {
                Assert.Equal("3:2", (string?)request.Body["image_config"]!["aspect_ratio"]);
                Assert.Equal(0, (int?)request.Body["image_config"]!["seed"]);
                Assert.Equal("test", (string?)request.Body["image_config"]!["native"]!["mode"]);
            }
            return FixtureHost.Json("""
                {"id":"image-1","created":1,"choices":[{"finish_reason":"stop","message":{"images":[{"type":"image_url","image_url":{"url":"https://media.example.com/image.png?sig=private"}}]}}],"diagnostics":{"steps":[7]},"usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5}}
                """);
        }, apiYiChainGptAbacusAI: true);
        using var generation = await host.PostAsync("/api/images", """
            {"model":"abacusai/flux-v1","prompt":"paint","aspectRatio":"3:2","seed":0,"providerOptions":{"abacusai":{"image_config":{"native":{"mode":"test"}}}}}
            """, Abacus);
        var image = await Body(generation);
        Assert.Contains("AQID", image["images"]!.ToJsonString());
        Assert.Equal(7, (int?)image["providerMetadata"]!["abacusai"]!["body"]!["diagnostics"]!["steps"]![0]);
        Assert.DoesNotContain("sig=private", image.ToJsonString());
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"abacusai/flux_kontext_edit","prompt":"paint","images":[{"image_url":"data:image/png;base64,BAUG"}]}
            """, Abacus);
        Assert.Equal("AQID", (string?)(await Body(edit))["data"]![0]!["b64_json"]);
        using var stream = await host.PostAsync("/v1/images/generations", """
            {"model":"abacusai/flux-v1","prompt":"paint","stream":true}
            """, Abacus);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, stream.StatusCode);
        Assert.Equal(2, host.Requests.Count(r => r.Method == "POST"));
    }

    [Fact]
    public async Task AbacusAI_speech_supports_binary_output_and_assembles_native_base64_fragments_for_both_sse_contracts()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(Chat, request.Path);
            Assert.Equal("text", (string?)request.Body!["modalities"]![0]);
            Assert.Equal("audio", (string?)request.Body["modalities"]![1]);
            Assert.Equal("mp3", (string?)request.Body["audio"]!["format"]);
            Assert.Equal("read this", (string?)request.Body["messages"]![1]!["content"]);
            if (!request.Stream) return FixtureHost.Json("""
                {"choices":[{"finish_reason":"stop","message":{"audio":{"format":"mp3","data":"AQID"}}}],"diagnostics":{"voice":"fixture"}}
                """);
            Assert.True((bool?)request.Body["stream_options"]!["include_usage"]);
            return FixtureHost.Sse("""{"id":"audio1","choices":[{"delta":{"audio":{"data":"AQ"}}}],"diagnostics":{"details":[true,null]}}""",
                """{"choices":[{"delta":{"audio":{"data":"ID"}}}]}""", """{"choices":[{"finish_reason":"stop","delta":{}}]}""",
                """{"choices":[],"usage":{"prompt_tokens":2,"completion_tokens":5,"total_tokens":7}}""", "[DONE]");
        }, apiYiChainGptAbacusAI: true);
        using var binary = await host.PostAsync("/v1/audio/speech", """{"model":"abacusai/audio-model","input":"read this"}""", Abacus);
        Assert.Equal("audio/mpeg", binary.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await binary.Content.ReadAsByteArrayAsync());
        using var native = await host.PostAsync("/v1/audio/speech", """{"model":"abacusai/audio-model","input":"read this","stream_format":"sse"}""", Abacus);
        var nativeWire = await GatewayTests.Success(native);
        Assert.Contains("speech.audio.delta", nativeWire);
        Assert.Contains("AQID", nativeWire);
        Assert.Contains("speech.audio.done", nativeWire);
        using var sdk = await host.PostAsync("/api/speech/stream", """
            {"model":"abacusai/audio-model","text":[{"text":"read "},{"text":"this"}],"includeRawChunks":true}
            """, Abacus);
        var sdkWire = await GatewayTests.Success(sdk);
        Assert.Contains("AQID", sdkWire);
        Assert.Contains("diagnostics", sdkWire);
        Assert.Contains("providerMetadata", sdkWire);
    }

    [Fact]
    public async Task AbacusAI_transcription_keeps_raw_metadata_and_streams_only_complete_transcripts()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(Chat, request.Path);
            Assert.False((bool?)request.Body!["stream"]);
            var input = request.Body["messages"]![0]!["content"]![0]!["input_audio"]!;
            Assert.Equal("AQID", (string?)input["data"]);
            Assert.Equal("wav", (string?)input["format"]);
            return FixtureHost.Json("""
                {"id":"transcript-1","choices":[{"finish_reason":"stop","message":{"content":"some speech"}}],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11},"diagnostics":{"language":"en"}}
                """);
        }, apiYiChainGptAbacusAI: true);
        using var sdk = await host.PostAsync("/api/transcriptions", """
            {"model":"abacusai/transcribe-model","audio":"AQID","mediaType":"audio/wav","providerOptions":{"abacusai":{"language":"en","prompt":"specific","native":{"setting":[2]}}}}
            """, Abacus);
        var transcript = await Body(sdk);
        Assert.Equal("some speech", (string?)transcript["text"]);
        Assert.Equal("en", (string?)transcript["providerMetadata"]!["abacusai"]!["body"]!["diagnostics"]!["language"]);
        var batch = Assert.Single(host.Requests).Body!;
        Assert.Contains("Transcription context: specific", (string?)batch["messages"]![0]!["content"]![1]!["text"]);
        Assert.Equal(2, (int?)batch["native"]!["setting"]![0]);

        using var streaming = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"abacusai/transcribe-model","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true}
            """, Abacus);
        var streamingWire = await GatewayTests.Success(streaming);
        Assert.Contains("some speech", streamingWire);
        Assert.Contains("emulated", streamingWire);
        Assert.Contains("diagnostics", streamingWire);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("abacusai/transcribe-model", Encoding.UTF8), "model");
        form.Add(new StringContent("true", Encoding.UTF8), "stream");
        var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "test.wav");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Abacus);
        var nativeWire = await GatewayTests.Success(native);
        Assert.Contains("transcript.text.done", nativeWire);
        Assert.DoesNotContain("transcript.text.delta", nativeWire);
        Assert.Contains("total_tokens", nativeWire);
    }

    private static JsonObject TextRequest(string route, string model, bool stream)
    {
        var result = JsonNode.Parse(route switch
        {
            Responses => """{"input":"find"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"find"}]}""",
            WebChat => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"find"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"find"}]}"""
        })!.AsObject();
        result["model"] = model;
        if (route != WebChat) result["stream"] = stream;
        return result;
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
