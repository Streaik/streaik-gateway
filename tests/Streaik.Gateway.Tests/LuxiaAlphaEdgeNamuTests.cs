using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class LuxiaAlphaEdgeNamuTests
{
    private static readonly (string, string) Luxia = ("x-luxia-key", "luxia-fixture");
    private static readonly (string, string) Alpha = ("x-alphaedge-key", "alpha-fixture");
    private static readonly (string, string) Namu = ("x-namu-key", "namu-fixture");
    private const string Voices = """
        {"data":[{"id":"mouhamad","language":"dje","languages":["ha","dje","ff"],"description":"Male"},
        {"id":"warm","language":"ha","languages":["ha"],"description":"Alias of nadia"}]}
        """;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddLuxia().AddAlphaEdge().AddNamu(),
            additionalHttpClients: ["luxia", "alphaedge", "namu"]);

    [Fact]
    public async Task Discovery_uses_catalog_ids_and_public_Namu_endpoints_only()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""
                {"data":[{"id":"speech-recognition","languages":["ha","fr"]},{"id":"speech-synthesis"},
                {"id":"translation","task":"speech-translation","languages":["ha","fr"]},{"id":"voice-agent","status":"research"}]}
                """),
            "/v1/voices" => FixtureHost.Json(Voices),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Luxia, Alpha, Namu);
        var wire = await GatewayTests.Success(response);
        var models = JsonNode.Parse(wire)!["data"]!.AsArray();
        JsonNode Entry(string id, string type) => Assert.Single(models, m => (string?)m!["id"] == id && (string?)m["type"] == type)!;
        Assert.Equal(7, models.Count(m => ((string)m!["id"]!).StartsWith("luxia/luxia", StringComparison.Ordinal) && (string?)m["type"] == "language"));
        Entry("luxia/document-parse", "language");
        Entry("luxia/text-to-speech", "speech");
        Entry("luxia/luxia-embedding", "embedding");
        Entry("luxia/luxia-rerank-2501", "reranking");
        foreach (var id in new[] { "max", "fast", "handwritten" }) Entry("alphaedge/alphadigit-" + id, "language");
        Entry("alphaedge/alphaaudio-v1", "transcription");
        Entry("namu/speech-recognition", "transcription");
        Entry("namu/speech-synthesis", "speech");
        Entry("namu/translation", "language");
        Entry("namu/translation", "transcription");
        Entry("namu/speech-synthesis/warm", "speech");
        var voice = Entry("namu/speech-synthesis/mouhamad", "speech");
        Assert.Contains("dje", (string?)voice["name"]);
        Assert.Contains("ha, dje, ff", (string?)voice["description"]);
        Assert.DoesNotContain("voice-agent", wire);
        Assert.DoesNotContain("alphadigit-medium", wire);
        Assert.DoesNotContain("realtime", wire);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, request =>
        {
            Assert.Equal("api.namuai-lab.com", request.Host);
            Assert.Equal("GET", request.Method);
            Assert.False(request.Headers.ContainsKey("Authorization"));
        });
    }

    [Theory]
    [InlineData("/api/chat")]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/messages")]
    [InlineData("/v1/responses")]
    public async Task Luxia_adapts_completed_chat_without_assuming_native_streaming(string route)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"id":"chat-123","choices":[{"message":{"role":"assistant","content":"hello"}}]}"""));
        var request = GatewayTests.Request(route, "luxia/luxia3-llm-8b-0731", true);
        using var response = await host.PostAsync(route, request.ToJsonString(), Luxia);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.DoesNotContain("\"cost\"", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("bridge.luxiacloud.com", sent.Host);
        Assert.Equal("/luxia/v1/chat", sent.Path);
        Assert.Equal("luxia-fixture", sent.Headers["apikey"]);
        Assert.False(sent.Headers.ContainsKey("Authorization"));
        Assert.False((bool)sent.Body!["stream"]!);
        Assert.Equal("luxia3-llm-8b-0731", (string?)sent.Body["model"]);
        Assert.Null(sent.Body["stream_options"]);
    }

    [Fact]
    public async Task Luxia_maps_embedding_and_reranking_without_sending_gateway_fields()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/luxia/v1/embedding" => FixtureHost.Json("""{"data":[{"index":1,"embedding":[2]},{"index":0,"embedding":[1]}],"usage":{"prompt_tokens":9,"total_tokens":9}}"""),
            "/luxia/v1/rerank" => FixtureHost.Json("""{"results":[{"index":1,"score":0.95}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var embeddings = await host.PostAsync("/api/embeddings", """{"model":"luxia/luxia-embedding","values":["a","b"]}""", Luxia);
        var result = JsonNode.Parse(await GatewayTests.Success(embeddings))!;
        Assert.Equal("[[1],[2]]", result["embeddings"]!.ToJsonString());
        Assert.Equal(0.000000018m, (decimal)result["providerMetadata"]!["gateway"]!["cost"]!);
        Assert.Equal("""{"inputs":["a","b"]}""", Assert.Single(host.Requests).Body!.ToJsonString());
        using var rerank = await host.PostAsync("/api/rerank", """
            {"model":"luxia/luxia-rerank-2501","query":"test","documents":{"type":"text","values":["a","b"]},"topN":1,"providerOptions":{"luxia":{"lang":"en"}}}
            """, Luxia);
        var ranked = JsonNode.Parse(await GatewayTests.Success(rerank))!;
        Assert.Equal(0.95, (double)ranked["ranking"]![0]!["relevanceScore"]!);
        Assert.Null(ranked["providerMetadata"]!["gateway"]);
        var payload = host.Requests.Last().Body!;
        Assert.Equal(1, (int)payload["top_k"]!);
        Assert.Equal("en", (string?)payload["lang"]);
        Assert.Equal("[\"a\",\"b\"]", payload["documents"]!.ToJsonString());
    }

    [Theory]
    [InlineData("luxia/document-parse", "/luxia/v1/document-parse", "file")]
    [InlineData("alphaedge/alphadigit-max", "/models/alpha-digit-max/ocr", "image")]
    [InlineData("alphaedge/alphadigit-handwritten", "/models/alpha-digit-handwritten/ocr", "image")]
    public async Task Ocr_preserves_native_files_options_and_results(string model, string path, string field)
    {
        var luxia = field == "file";
        await using var host = await Start(_ => FixtureHost.Json(luxia ? """{"content":"parsed","document_items":{"version":"1.0"}}"""
            : """{"text":"parsed","global_confidence":0.97,"words":[{"w":"abc"}]}"""));
        using var response = await host.PostAsync("/api/chat", $$$"""
            {"model":"{{{model}}}","providerMetadata":{"luxia":{"output_mode":"html","ocr":"force"},"alphaedge":{"enable_bbox":true,"pdf_password":"secret"}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"application/pdf","filename":"doc.pdf","url":"data:application/pdf;base64,JVBERg=="}]}]}
            """, luxia ? Luxia : Alpha);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("parsed", wire);
        Assert.Contains(luxia ? "document_items" : "global_confidence", wire);
        Assert.DoesNotContain("secret", wire);
        Assert.DoesNotContain("\"cost\"", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(path, sent.Path);
        Assert.Equal(luxia ? "luxia-fixture" : "alpha-fixture", sent.Headers[luxia ? "apikey" : "X-API-Key"]);
        Assert.Contains($"name={field};", sent.RawBody);
        Assert.Contains("%PDF", sent.RawBody);
        Assert.Contains(luxia ? "name=output_mode\r\n\r\nhtml" : "name=enable_bbox\r\n\r\ntrue", sent.RawBody);
        Assert.Contains(luxia ? "name=ocr\r\n\r\nforce" : "name=pdf_password\r\n\r\nsecret", sent.RawBody);
    }

    [Fact]
    public async Task AlphaEdge_uses_audio_field_and_reports_duration_not_inference_time()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"text":"oui","audio_duration_seconds":45.3,"inference_seconds":1.2}"""));
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"alphaedge/alphaaudio-v1","audio":"YWJj","mediaType":"audio/wav","providerOptions":{"alphaedge":{"enable_diarization":true,"enable_postcorrect":false}}}
            """, Alpha);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(45.3, (double)result["durationInSeconds"]!);
        Assert.Null(result["providerMetadata"]!["gateway"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/models/alpha-audio-v1/transcript", sent.Path);
        Assert.Contains("name=audio;", sent.RawBody);
        Assert.DoesNotContain("name=file;", sent.RawBody);
        Assert.Contains("name=enable_diarization\r\n\r\ntrue", sent.RawBody);
        Assert.Contains("name=enable_postcorrect\r\n\r\nfalse", sent.RawBody);
    }

    [Fact]
    public async Task Speech_projects_integer_Luxia_voice_and_decodes_Namu_json_with_primary_language()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/luxia/v1/text-to-speech" => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            "/v1/voices" => FixtureHost.Json(Voices),
            "/v1/speech" => FixtureHost.Json("""{"voice":"mouhamad","audio":"AQID","sample_rate":24000,"audio_seconds":1.5}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var luxia = await host.PostAsync("/api/chat", """
            {"model":"luxia/text-to-speech","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],
            "providerMetadata":{"luxia":{"voice":76,"lang":"en","tempo":1.1}}}
            """, Luxia);
        var output = await GatewayTests.Success(luxia);
        Assert.Contains("synthesize_speech", output);
        Assert.Contains("AQID", output);
        var payload = Assert.Single(host.Requests).Body!;
        Assert.Equal(76, (int)payload["voice"]!);
        Assert.Equal(1.1, (double)payload["tempo"]!);
        Assert.Null(payload["model"]);
        using var namu = await host.PostAsync("/v1/audio/speech", """{"model":"namu/speech-synthesis/mouhamad","input":"test","format":"json"}""", Namu);
        Assert.Equal(HttpStatusCode.OK, namu.StatusCode);
        Assert.Equal("audio/wav", namu.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await namu.Content.ReadAsByteArrayAsync());
        Assert.False(host.Requests.ElementAt(1).Headers.ContainsKey("Authorization"));
        var speech = host.Requests.Last();
        Assert.Equal("Bearer namu-fixture", speech.Headers["Authorization"]);
        Assert.Equal("dje", (string?)speech.Body!["language"]);
        Assert.Equal("mouhamad", (string?)speech.Body["voice"]);
    }

    [Fact]
    public async Task Namu_translates_text_and_audio_and_preserves_inline_audio()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"text":"Bonjour","audio":"AQID","characters":10}"""));
        using var text = await host.PostAsync("/api/chat", """
            {"model":"namu/translation","providerMetadata":{"namu":{"source":"ha","target":"fr","include_audio":true}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Sannu"}]}]}
            """, Namu);
        var wire = await GatewayTests.Success(text);
        Assert.Contains("Bonjour", wire);
        Assert.Contains("data:audio/wav;base64,AQID", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/translate", sent.Path);
        Assert.Equal("Sannu", (string?)sent.Body!["text"]);
        Assert.True((bool)sent.Body["include_audio"]!);
        using var audio = await host.PostAsync("/v1/chat/completions", """
            {"model":"namu/translation","source":"fr","target":"ha","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"format":"wav","data":"YWJj"}}]}]}
            """, Namu);
        Assert.Contains("Bonjour", await GatewayTests.Success(audio));
        var upload = host.Requests.Last();
        Assert.Equal("/v1/translate", upload.Path);
        Assert.Contains("name=file;", upload.RawBody);
        Assert.Contains("name=source\r\n\r\nfr", upload.RawBody);
        Assert.Contains("name=target\r\n\r\nha", upload.RawBody);
    }

    [Fact]
    public async Task Namu_chat_translates_an_uploaded_audio_file_without_a_discovery_or_usage_call()
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"text":"Bonjour","audio_seconds":2,"audio":"AQID"}"""));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"namu/translation","providerMetadata":{"namu":{"source":"ha","target":"fr","include_audio":true}},
             "messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","filename":"a.wav","url":"data:audio/wav;base64,YWJj"}]}]}
            """, Namu);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Bonjour", wire);
        Assert.Contains("data:audio/wav;base64,AQID", wire);
        var upload = Assert.Single(host.Requests);
        Assert.Equal("/v1/translate", upload.Path);
        Assert.Contains("name=file;", upload.RawBody);
        Assert.Contains("name=include_audio\r\n\r\ntrue", upload.RawBody);
    }

    [Fact]
    public async Task Inference_time_and_conflicting_token_totals_are_not_billable()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/models/alpha-audio-v1/transcript" => FixtureHost.Json("""{"text":"oui","inference_seconds":2.1}"""),
            "/luxia/v1/embedding" => FixtureHost.Json("""{"data":[{"index":0,"embedding":[1]}],"usage":{"prompt_tokens":8,"total_tokens":9}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var transcript = await host.PostAsync("/api/transcriptions", """{"model":"alphaedge/alphaaudio-v1","audio":"YWJj","mediaType":"audio/wav"}""", Alpha);
        var result = JsonNode.Parse(await GatewayTests.Success(transcript))!;
        Assert.Null(result["durationInSeconds"]);
        Assert.Null(result["usage"]);
        using var embedding = await host.PostAsync("/api/embeddings", """{"model":"luxia/luxia-embedding","values":["test"]}""", Luxia);
        Assert.DoesNotContain("\"cost\"", await GatewayTests.Success(embedding));
    }

    [Theory]
    [InlineData("namu/voice-agent")]
    [InlineData("alphaedge/alphadigit-medium")]
    [InlineData("namu/translation")]
    public async Task Unsupported_models_and_translation_pairs_do_not_contact_upstream(string model)
    {
        await using var host = await Start(_ => throw new InvalidOperationException());
        using var response = await host.PostAsync("/v1/chat/completions", $$"""
            {"model":"{{model}}","source":"fr","target":"dje","messages":[{"role":"user","content":"test"}]}
            """, Alpha, Namu);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }
}
