using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class LongCatSubQTTSReaderTests
{
    private static readonly (string Name, string Value) LongCat = ("X-LongCat-Key", "fixture-longcat");
    private static readonly (string Name, string Value) SubQ = ("X-SubQ-Key", "fixture-subq");
    private static readonly (string Name, string Value) TTSReader = ("X-TTSReader-Key", "fixture-ttsreader");
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Snap = "subq/subq-snap-1.1", Speech = "ttsreader/ttsSync";

    [Fact]
    public async Task Discovery_uses_live_text_catalogs_and_local_speech_model()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/openai/v1/models" => FixtureHost.Json("""{"data":[{"id":"LongCat-Flash","owned_by":"meituan"}]}"""),
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"subq-preview"},{"id":"subq-snap-1.1"},{"id":"subq-snap-future"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var uncredentialed = await host.GetAsync("/v1/models");
        var anonymous = (await Json(uncredentialed))["data"]!.AsArray();
        Assert.DoesNotContain(anonymous, model => (string?)model!["id"] == Speech);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", LongCat, SubQ, TTSReader);
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("meituan", (string?)models["longcat/LongCat-Flash"]!["owned_by"]);
        Assert.Equal("language", (string?)models["subq/subq-preview"]!["type"]);
        Assert.Equal("decision", (string?)models[Snap]!["type"]);
        Assert.Equal(393216, (int?)models[Snap]!["context_window"]);
        Assert.Equal("decision", (string?)models["subq/subq-snap-future"]!["type"]);
        Assert.Equal("speech", (string?)models[Speech]!["type"]);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, sent => Assert.Equal("Bearer " + (sent.Host == "api.subq.ai" ? SubQ.Value : LongCat.Value), sent.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("longcat", Chat, Chat, false)]
    [InlineData("longcat", Chat, Chat, true)]
    [InlineData("longcat", Messages, Messages, false)]
    [InlineData("longcat", Messages, Messages, true)]
    [InlineData("longcat", Responses, Chat, false)]
    [InlineData("longcat", Responses, Chat, true)]
    [InlineData("longcat", Vercel, Chat, true)]
    [InlineData("subq", Chat, Chat, false)]
    [InlineData("subq", Chat, Chat, true)]
    [InlineData("subq", Responses, Responses, false)]
    [InlineData("subq", Responses, Responses, true)]
    [InlineData("subq", Messages, Responses, false)]
    [InlineData("subq", Messages, Responses, true)]
    [InlineData("subq", Vercel, Responses, true)]
    public async Task Text_turns_choose_the_expected_upstream_and_preserve_extensions(string id, string ingress, string upstream, bool stream)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = upstream }));
        var request = Turn(ingress, id == "subq" ? "subq/subq-preview" : "longcat/LongCat-Flash", stream);
        var options = JsonNode.Parse("""{"trace":{"values":[1,null,{"future":true}]},"model":"ignored","stream":false,"authorization":"fake"}""");
        if (ingress == Vercel) request["providerMetadata"] = new JsonObject { [id] = options };
        else request[id] = options;
        if (ingress == Chat && id == "subq")
        {
            request["max_completion_tokens"] = 128;
            if (stream) request["max_tokens"] = 42;
        }
        var credential = id == "subq" ? SubQ : LongCat;
        using var response = await host.PostAsync(ingress, request.ToJsonString(), credential, TTSReader, ("X-Unscoped", "do-not-forward"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (ingress != Messages || id == "subq" || !stream) Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        var expectedPath = id == "subq" ? upstream : upstream == Messages ? "/anthropic" + upstream : "/openai" + upstream;
        Assert.Equal(expectedPath, sent.Path);
        Assert.Equal(id == "subq" ? "api.subq.ai" : "api.longcat.chat", sent.Host);
        Assert.Equal("Bearer " + credential.Value, sent.Headers["Authorization"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal(id == "subq" ? "subq-preview" : "LongCat-Flash", (string?)sent.Body!["model"]);
        Assert.True((bool?)sent.Body["trace"]!["values"]![2]!["future"]);
        Assert.Null(sent.Body["trace"]!["values"]![1]);
        Assert.Null(sent.Body["authorization"]);
        Assert.DoesNotContain("X-Unscoped", sent.Headers.Keys);
        Assert.DoesNotContain(TTSReader.Name, sent.Headers.Keys);
        if (id == "longcat" && ingress == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        if (id == "subq" && ingress == Chat)
        {
            Assert.Equal(stream ? 42 : 128, (int?)sent.Body["max_tokens"]);
            Assert.Null(sent.Body["max_completion_tokens"]);
        }
    }

    [Fact]
    public async Task LongCat_forwards_allowlisted_Anthropic_headers_on_native_Messages()
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = Messages }));
        using var response = await host.PostAsync(Messages, Turn(Messages, "longcat/LongCat-Flash", false).ToJsonString(),
            LongCat, ("anthropic-version", "2025-01-01"), ("anthropic-beta", "vendor-feature"));
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("2025-01-01", sent.Headers["anthropic-version"]);
        Assert.Equal("vendor-feature", sent.Headers["anthropic-beta"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    public async Task SubQ_keeps_early_access_status_and_sanitizes_errors(string path, bool stream)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"error":{"message":"Not enrolled for fixture-subq"}}""", HttpStatusCode.Forbidden));
        using var response = await host.PostAsync(path, Turn(path, "subq/subq-preview", stream).ToJsonString(), SubQ);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var error = await response.Content.ReadAsStringAsync();
        Assert.Contains("early access", error);
        Assert.DoesNotContain(SubQ.Value, error);
    }

    [Fact]
    public async Task SubQ_maps_Decisions_questions_inline_images_answers_and_safe_raw_metadata()
    {
        await using var host = await Start(sent =>
        {
            Assert.Equal("/v1/systemone", sent.Path);
            Assert.Equal("Bearer " + SubQ.Value, sent.Headers["Authorization"]);
            Assert.Equal("subq-snap-1.1", (string?)sent.Body!["model"]);
            Assert.Equal("Review this", (string?)sent.Body["state"]);
            Assert.Equal("image/png", (string?)sent.Body["images"]![0]!["mediaType"]);
            Assert.Equal("AQID", (string?)sent.Body["images"]![0]!["base64"]);
            var answers = new JsonObject();
            foreach (var (id, question) in sent.Body["questions"]!.AsObject())
                answers[id] = JsonNode.Parse((string?)question!["type"] switch
                {
                    "noul" => """{"type":"noul","noul":0.8}""",
                    "choice" => """{"type":"choice","choice":"option-0","confidence":0.9,"probabilities":{"option-0":0.9,"option-1":0.1}}""",
                    "score" => """{"type":"score","score":0.5,"confidence":0.6,"probabilities":{"0":0.5,"1":0.5,"2":0}}""",
                    _ => throw new InvalidOperationException(id)
                });
            var response = FixtureHost.Json(new JsonObject { ["answers"] = answers,
                ["usage"] = JsonNode.Parse("""{"input_tokens":7,"output_tokens":3}"""),
                ["trace"] = JsonNode.Parse("""{"opaque":[1,null],"authorization":"fixture-subq"}""") }.ToJsonString());
            response.Headers.TryAddWithoutValidation("X-Request-Id", "decision-fixture-id");
            response.Headers.TryAddWithoutValidation("Set-Cookie", "private-cookie");
            return response;
        });

        using var native = await host.PostAsync("/v1/decisions", """
            {"model":"subq/subq-snap-1.1","input":[{"role":"user","content":[{"type":"input_text","text":"Review this"},
             {"type":"input_image","image_url":"data:image/png;base64,AQID"}]}],
             "questions":[{"name":"p","type":"predicate","instructions":"Check"},
              {"name":"c","type":"choice","instructions":"Choose","choices":[{"value":true,"description":"yes"},{"value":"no"}]},
              {"name":"s","type":"score","instructions":"Score","levels":[{"label":"low"},{"label":"medium"},{"label":"high"}]}]}
            """, SubQ);
        var openai = await Json(native);
        Assert.Equal(10, (int?)openai["usage"]!["total_tokens"]);
        Assert.Equal(0.8, (double?)openai["answers"]![0]!["probability"]);
        Assert.True((bool?)openai["answers"]![1]!["choice"]);
        Assert.Equal(0.9, (double?)openai["answers"]![1]!["confidence"]);
        Assert.Equal(0.25, (double?)openai["answers"]![2]!["score"]);
        Assert.Equal(0.5, (double?)openai["answers"]![2]!["probabilities"]![1]!["value"]);
        Assert.Equal("true: yes", (string?)host.Requests.Single().Body!["questions"]!["question-1"]!["criteria"]!["option-0"]);
        AssertSafeRaw(openai);

        using var sdk = await host.PostAsync("/api/decisions", """
            {"model":"subq/subq-snap-1.1","state":[{"type":"text","text":"Review this"},
             {"type":"file","mediaType":"image/png","data":{"type":"data","data":"AQID"}}],
             "questions":{"flag":{"type":"boolean","instructions":"Check"}}}
            """, SubQ);
        var vercel = await Json(sdk);
        Assert.Equal(0.8, (double?)vercel["answers"]!["flag"]!["probability"]);
        Assert.Equal("decision-fixture-id", (string?)vercel["response"]!["id"]);
        AssertSafeRaw(vercel);

        static void AssertSafeRaw(JsonNode result)
        {
            var raw = result["providerMetadata"]!["subq"]!;
            Assert.Equal(1, (int?)raw["trace"]!["opaque"]![0]);
            Assert.Null(raw["trace"]!["opaque"]![1]);
            Assert.Null(raw["trace"]!["authorization"]);
            Assert.DoesNotContain(SubQ.Value, result.ToJsonString());
            Assert.DoesNotContain("private-cookie", result.ToJsonString());
        }
    }

    [Fact]
    public async Task SubQ_rejects_misrouted_models_and_unsupported_Decision_options_without_upstream_requests()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream request."));
        using var chat = await host.PostAsync(Chat, Turn(Chat, Snap, false).ToJsonString(), SubQ);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, chat.StatusCode);
        using var wrong = await host.PostAsync("/api/decisions", """
            {"model":"subq/subq-preview","state":[{"type":"text","text":"test"}],"questions":{"q":{"type":"boolean","instructions":"Check"}}}
            """, SubQ);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        using var options = await host.PostAsync("/api/decisions", """
            {"model":"subq/subq-snap-1.1","state":[{"type":"text","text":"test"}],"questions":{"q":{"type":"boolean","instructions":"Check"}},
             "providerOptions":{"subq":{"routing":"ignored"}}}
            """, SubQ);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, options.StatusCode);
        using var image = await host.PostAsync("/v1/decisions", """
            {"model":"subq/subq-snap-1.1","input":[{"role":"user","content":[{"type":"input_text","text":"test"},
             {"type":"input_image","image_url":"https://image.test/example.png"}]}],"questions":[{"type":"predicate","instructions":"Check"}]}
            """, SubQ);
        Assert.Equal(HttpStatusCode.BadRequest, image.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task TTSReader_prefers_typed_speech_controls_and_keeps_raw_options_and_safe_headers()
    {
        await using var host = await Start(Mp3);
        using var response = await host.PostAsync("/api/speech", """
            {"model":"ttsreader/ttsSync","text":"Hello","voice":" typed-voice ","language":"en-US","speed":1.25,"outputFormat":"wav","instructions":"ignored",
             "providerOptions":{"ttsreader":{"voice":"fallback","language":"de","Language":"fr","rate":0.8,"quality":"high",
             "trace":{"values":[1,null]},"text":"ignored","model":"ignored","authorization":"fake","headers":{"host":"fake"}},"elsewhere":{"bad":true}}}
            """, TTSReader);
        var result = await Json(response);
        Assert.Equal("mp3", (string?)result["audio"]!["format"]);
        Assert.Equal("audio/mpeg", (string?)result["audio"]!["mediaType"]);
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        var metadataHeaders = result["providerMetadata"]!["ttsreader"]!["headers"]!.AsObject();
        Assert.Equal("speech-fixture-id", (string?)Assert.Single(metadataHeaders,
            header => header.Key.Equals("x-request-id", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.DoesNotContain("private-cookie", result.ToJsonString());
        Assert.Contains("instructions", result["warnings"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        AssertTTS(sent);
        Assert.Equal("Hello", (string?)sent.Body!["text"]);
        Assert.Equal("typed-voice", (string?)sent.Body["voice"]);
        Assert.Equal("en-US", (string?)sent.Body["language"]);
        Assert.Equal(1.25, (double?)sent.Body["rate"]);
        Assert.Equal("high", (string?)sent.Body["quality"]);
        Assert.Equal(1, (int?)sent.Body["trace"]!["values"]![0]);
        Assert.Null(sent.Body["model"]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["headers"]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Vercel, true)]
    public async Task TTSReader_reuses_audio_and_attachment_adapters(string ingress, bool stream)
    {
        await using var host = await Start(Mp3);
        var request = Turn(ingress, Speech, stream);
        var options = new JsonObject { ["voice"] = "fallback", ["language"] = "en-US", ["trace"] = 7 };
        if (ingress == Vercel) request["providerMetadata"] = new JsonObject { ["ttsreader"] = options };
        else request["ttsreader"] = options;
        using var response = await host.PostAsync(ingress, request.ToJsonString(), TTSReader);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("speech-fixture-id", wire);
        var sent = Assert.Single(host.Requests);
        AssertTTS(sent);
        Assert.Equal("fallback", (string?)sent.Body!["voice"]);
        Assert.Equal("en-US", (string?)sent.Body["language"]);
        Assert.Equal(7, (int?)sent.Body["trace"]);
        Assert.False(sent.Stream);
    }

    [Fact]
    public async Task TTSReader_exposes_binary_MP3_on_the_existing_OpenAI_speech_route()
    {
        await using var host = await Start(Mp3);
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"ttsreader/ttsSync","input":"Hello","voice":"reader","ttsreader":{"language":"en-US"}}
            """, TTSReader);
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("audio/mpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
        AssertTTS(Assert.Single(host.Requests));
    }

    [Fact]
    public async Task TTSReader_frames_buffered_MP3_on_the_existing_Vercel_speech_stream_route()
    {
        await using var host = await Start(Mp3);
        using var response = await host.PostAsync("/api/speech/stream", """
            {"model":"ttsreader/ttsSync","text":[{"text":"Hello"},{"text":" world"}],"voice":"reader",
             "providerOptions":{"ttsreader":{"language":"en-US","rate":0.8}},"outputFormat":{"type":"wav"}}
            """, TTSReader);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("mp3", wire);
        Assert.Contains("speech-fixture-id", wire);
        var sent = Assert.Single(host.Requests);
        AssertTTS(sent);
        Assert.Equal("Hello world", (string?)sent.Body!["text"]);
        Assert.Equal(0.8, (double?)sent.Body["rate"]);
        Assert.False(sent.Stream);
    }

    private static HttpResponseMessage Mp3(FixtureHost.UpstreamRequest _)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new("application/octet-stream");
        response.Headers.TryAddWithoutValidation("X-Request-Id", "speech-fixture-id");
        response.Headers.TryAddWithoutValidation("Set-Cookie", "private-cookie");
        return response;
    }

    private static void AssertTTS(FixtureHost.UpstreamRequest sent)
    {
        Assert.Equal("ttsreader.com", sent.Host);
        Assert.Equal("/api/ttsSync", sent.Path);
        Assert.Equal("Bearer UAPI-" + TTSReader.Value, sent.Headers["Authorization"]);
    }

    private static JsonObject Turn(string route, string model, bool stream)
    {
        var request = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""",
            Vercel => """{"id":"test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        request["model"] = model;
        if (route != Vercel) request["stream"] = stream;
        return request;
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddLongCat().AddSubQ().AddTTSReader(),
            additionalHttpClients: ["longcat", "subq", "ttsreader"]);
}
