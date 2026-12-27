using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Gateway.Tests;

public sealed class PrimitivePricingTests
{
    private static readonly (string, string) OpenAiKey = ("X-OpenAI-Key", "openai-test");
    private static readonly (string, string) RouterKey = ("X-OpenRouter-Key", "router-test");
    private static readonly (string, string) GoogleKey = ("X-Google-Key", "google-test");
    private static readonly (string, string) MistralKey = ("X-Mistral-Key", "mistral-test");
    private const string ImageUsage = """
        {"input_tokens":50,"output_tokens":50,"total_tokens":100,
         "input_tokens_details":{"text_tokens":10,"image_tokens":40},
         "output_tokens_details":{"image_tokens":50,"text_tokens":0}}
        """;

    [Theory]
    [InlineData("gpt-image-2.6-flare", "png", false, true)]
    [InlineData("gpt-image-2.5-flare-2026-09-08", "gif", false, true)]
    [InlineData("gpt-image-2-2026-04-21", "png", true, true)]
    [InlineData("gpt-image-2.6-flare", "svg", false, false)]
    [InlineData("unlisted-image", "png", false, false)]
    public async Task OpenAI_images_use_only_documented_image_usage_and_do_not_price_unknown_or_partial_usage(
        string model, string format, bool edit, bool priced)
    {
        const string svg = """, "svg_usage":{"input_tokens":2,"model":"author","output_tokens":4,"reasoning_tokens":1,"total_tokens":6}""";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(edit ? "/v1/images/edits" : "/v1/images/generations", request.Path);
            if (request.Body is { } body) Assert.Equal(model, (string?)body["model"]);
            return WithHeaders(FixtureHost.Json($$"""{"created":1,"data":[{"b64_json":"AQID","revised_prompt":"native prompt"}],"output_format":"{{format}}","usage":{{ImageUsage}}{{(format == "svg" ? svg : "")}}}"""));
        });
        var files = edit ? """, "files":[{"type":"file","data":"AQID","mediaType":"image/png"}]""" : "";
        using var response = await host.PostAsync("/api/images", $$"""{"model":"openai/{{model}}","prompt":"a scene"{{files}}}""", OpenAiKey);
        var result = await Read(response);
        Assert.Equal(priced ? 0.00187m : (decimal?)null, Cost(result));
        Assert.Equal(100, (int?)result["usage"]!["totalTokens"]);
        Assert.Equal($"openai/{model}", (string?)result["response"]!["modelId"]);
        AssertHeaders(result["response"]!);
        var native = result["providerMetadata"]!["openai"]!;
        Assert.Equal(40, (int?)native["usage"]!["input_tokens_details"]!["image_tokens"]);
        Assert.Equal("native prompt", (string?)native["data"]![0]!["revised_prompt"]);
        Assert.Null(native["data"]![0]!["b64_json"]);
        if (format == "svg") Assert.Equal("author", (string?)native["svg_usage"]!["model"]);
        using var nativeResponse = await host.PostAsync(edit ? "/v1/images/edits" : "/v1/images/generations",
            $$"""{"model":"openai/{{model}}","prompt":"a scene"{{(edit ? """, "images":[{"image_url":"data:image/png;base64,AQID"}]""" : "")}}}""", OpenAiKey);
        var nativeResult = await Read(nativeResponse);
        Assert.Null(nativeResult["providerMetadata"]);
        Assert.Equal("AQID", (string?)nativeResult["data"]![0]!["b64_json"]);
    }

    [Fact]
    public void OpenAI_image_dto_keeps_documented_usage_and_does_not_define_billing_extensions()
    {
        var usage = JsonSerializer.Deserialize<OpenAIImageUsage>(ImageUsage)!;
        Assert.Equal(40, usage.InputTokensDetails!.ImageTokens);
        Assert.Equal(50, usage.OutputTokensDetails!.ImageTokens);
        Assert.Equal(new[] { "ImageTokens", "TextTokens" }, typeof(OpenAIImageTokenDetails).GetProperties().Select(p => p.Name).Order());
        var image = JsonSerializer.Deserialize<OpenAIImagesResponse>("""
            {"created":123,"output_format":"svg","safety_identifier":"opaque-id",
             "svg_usage":{"input_tokens":2,"model":"author","output_tokens":4,"reasoning_tokens":1,"total_tokens":6}}
            """)!;
        Assert.Equal("opaque-id", image.SafetyIdentifier);
        Assert.Equal(1, image.SvgUsage!.ReasoningTokens);
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("\"0.004\"", "0.004")]
    [InlineData("-1", null)]
    [InlineData("{}", null)]
    public async Task OpenRouter_image_cost_is_numeric_and_appears_only_on_the_sdk_route(string reported, string? expected)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/api/v1/images", request.Path);
            return FixtureHost.Json($$"""
                {"created":1,"data":[{"b64_json":"AQID"}],"usage":{"input_tokens":1,"output_tokens":2,"total_tokens":3,"cost":{{reported}}} }
                """);
        }, media: true);
        const string request = """{"model":"openrouter/vendor/image","prompt":"a scene"}""";
        using var sdk = await host.PostAsync("/api/images", request, RouterKey);
        var result = await Read(sdk);
        Assert.Equal(expected is null ? null : JsonNode.Parse(expected)!.GetValue<decimal>(), Cost(result));
        Assert.Equal(3, (int?)result["providerMetadata"]!["openrouter"]!["usage"]!["total_tokens"]);
        using var native = await host.PostAsync("/v1/images/generations", request, RouterKey);
        var nativeBody = await Read(native);
        Assert.Null(nativeBody["providerMetadata"]);
        Assert.Null(nativeBody["usage"]!["cost"]);
        Assert.Equal(3, (int?)nativeBody["usage"]!["total_tokens"]);
    }

    [Fact]
    public async Task Speech_without_a_catalog_rate_omits_cost_and_keeps_the_native_binary_contract()
    {
        await using var host = await FixtureHost.StartAsync(_ => WithHeaders(Binary("audio/mpeg")));
        using var batch = await host.PostAsync("/api/speech", """{"model":"openai/tts-1","text":"hello","voice":"alloy"}""", OpenAiKey);
        var result = await Read(batch);
        Assert.Null(Cost(result));
        Assert.False(result.AsObject().ContainsKey("usage"));
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        Assert.Equal("hello", (string?)result["request"]!["body"]!["input"]);
        Assert.Equal("tts-1", (string?)result["request"]!["body"]!["model"]);
        AssertHeaders(result["response"]!);
        Assert.Null(result["response"]!["body"]);
        using var stream = await host.PostAsync("/api/speech/stream", """{"model":"openai/tts-1","text":[{"text":"hello"}],"voice":"alloy"}""", OpenAiKey);
        var frames = (await GatewayTests.Success(stream)).Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).ToList();
        Assert.Single(frames, part => (string?)part["type"] == "finish");
        Assert.All(frames, part => Assert.Null(Cost(part)));
        AssertHeaders(Assert.Single(frames, part => (string?)part["type"] == "response-metadata"));
        using var native = await host.PostAsync("/v1/audio/speech", """{"model":"openai/tts-1","input":"hello","voice":"alloy"}""", OpenAiKey);
        Assert.Equal(HttpStatusCode.OK, native.StatusCode);
        Assert.Equal("audio/mpeg", native.Content.Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await native.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("gemini-3.8-flash-tts", "standard", true, "0.00023")]
    [InlineData("gemini-3.8-flash-lite-tts", "standard", true, "0.000155")]
    [InlineData("gemini-3.8-flash-lite-tts", "priority", true, null)]
    [InlineData("gemini-3.8-flash-lite-tts", "standard", false, null)]
    public async Task Google_speech_keeps_native_details_and_prices_complete_standard_usage(string model, string tier, bool complete, string? price)
    {
        await using var host = await FixtureHost.StartAsync(_ => WithHeaders(FixtureHost.Json($$$"""
            {"id":"interaction-1","model":"{{{model}}}","outputs":[{"type":"audio","mime_type":"audio/wav","data":"AQID"}],
             "usage":{"total_input_tokens":10{{{(complete ? ",\"total_output_tokens\":25" : "")}}},"future_breakdown":{"items":[0,null,"3",false]} } }
            """)), liveProviders: true);
        using var batch = await host.PostAsync("/api/speech", $$$"""
            {"model":"google/{{{model}}}","text":"hello","providerOptions":{"google":{"service_tier":"{{{tier}}}"}} }
            """, GoogleKey);
        var result = await Read(batch);
        Assert.Equal(price is null ? null : JsonNode.Parse(price)!.GetValue<decimal>(), Cost(result));
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
        Assert.Equal("hello", (string?)result["request"]!["body"]!["input"]);
        Assert.Equal(tier, (string?)result["request"]!["body"]!["service_tier"]);
        AssertHeaders(result["response"]!);
        var body = result["response"]!["body"]!;
        Assert.Equal("interaction-1", (string?)body["id"]);
        Assert.Equal(10, (int?)body["usage"]!["total_input_tokens"]);
        Assert.True(JsonNode.DeepEquals(body["usage"], result["usage"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"items":[0,null,"3",false]}"""), result["usage"]!["future_breakdown"]));
        Assert.Null(body["outputs"]![0]!["data"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"usage\":null")]
    public async Task Google_speech_omits_unavailable_usage(string usageMember)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json($$$"""
            {"outputs":[{"type":"audio","mime_type":"audio/wav","data":"AQID"}]{{{usageMember}}}}
            """), liveProviders: true);
        using var batch = await host.PostAsync("/api/speech", """{"model":"google/gemini-3.8-flash-tts","text":"hello"}""", GoogleKey);
        var result = await Read(batch);
        Assert.False(result.AsObject().ContainsKey("usage"));
        Assert.Equal("AQID", (string?)result["audio"]!["base64"]);
    }

    [Theory]
    [InlineData(false, "{\"type\":\"duration\",\"seconds\":2.5}", "0.0001875")]
    [InlineData(true, "{\"type\":\"duration\",\"seconds\":2.5}", "0.0001875")]
    [InlineData(false, "{\"type\":\"tokens\",\"input_tokens\":100,\"output_tokens\":8}", null)]
    [InlineData(true, "{\"type\":\"duration\",\"seconds\":-1}", null)]
    public async Task OpenAI_transcription_keeps_native_completion_usage_and_prices_reported_duration(bool stream, string usage, string? price)
    {
        var payload = $$$"""{"text":"hello","words":[{"word":"hello","start":0.1,"end":0.4}],"usage":{{{usage}}},"future":{"value":true}}""";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.DoesNotContain("timestamp_granularities", request.RawBody);
            return WithHeaders(stream
                ? FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"hello"}""", payload.Insert(1, "\"type\":\"transcript.text.done\","))
                : FixtureHost.Json(payload));
        });
        using var response = await host.PostAsync(stream ? "/api/transcriptions/stream" : "/api/transcriptions",
            stream ? """{"model":"openai/gpt-transcribe","audio":"AQID","inputAudioFormat":{"type":"wav"}}"""
                   : """{"model":"openai/gpt-transcribe","audio":"AQID","mediaType":"audio/wav","timestampGranularities":["word","segment"]}""", OpenAiKey);
        var raw = await GatewayTests.Success(response);
        var result = stream ? GatewayTests.Part(raw, "finish") : JsonNode.Parse(raw)!;
        Assert.Equal(price is null ? null : JsonNode.Parse(price)!.GetValue<decimal>(), Cost(result));
        Assert.True((bool?)result["providerMetadata"]!["openai"]!["future"]!["value"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(usage), result["usage"]));
        if (stream)
        {
            AssertHeaders(GatewayTests.Part(raw, "response-metadata"));
            Assert.Null(Cost(GatewayTests.Part(raw, "transcript-delta")));
        }
        else
        {
            AssertHeaders(result["response"]!);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(payload), result["response"]!["body"]));
            Assert.Equal(0.4, (double?)Assert.Single(result["words"]!.AsArray())!["endSecond"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mistral_media_prices_the_native_character_and_audio_minute_meters(bool stream)
    {
        const string speechUsage = """
            "usage":{"input_characters":9,"prompt_tokens":4},"audio_data":"AQID","audio_format":"wav"
            """;
        const string stt = """
            "text":"hello","usage":{"prompt_audio_seconds":90},"extra":true
            """;
        await using var host = await FixtureHost.StartAsync(request => WithHeaders(request.Path switch
        {
            "/v1/audio/speech" => stream ? FixtureHost.Sse("""{"type":"speech.audio.delta","audio_data":"AQID"}""",
                $$"""{"type":"speech.audio.done",{{speechUsage}}}""") : FixtureHost.Json("{" + speechUsage + "}"),
            "/v1/audio/transcriptions" => stream ? FixtureHost.Sse($$"""{"type":"transcription.done",{{stt}}}""") : FixtureHost.Json("{" + stt + "}"),
            _ => throw new InvalidOperationException(request.Path)
        }), mistral: true);
        using var speech = await host.PostAsync(stream ? "/api/speech/stream" : "/api/speech",
            stream ? """{"model":"mistral/voxtral-mini-tts-3-0","text":[{"text":"hello"}],"outputFormat":{"type":"wav"}}"""
                   : """{"model":"mistral/voxtral-mini-tts-3-0","text":"hello","outputFormat":"wav"}""", MistralKey);
        var speechWire = await GatewayTests.Success(speech);
        var speechResult = stream ? GatewayTests.Part(speechWire, "finish") : JsonNode.Parse(speechWire)!;
        Assert.Equal(0.00009945m, Cost(speechResult));
        Assert.Null(speechResult["providerMetadata"]!["mistral"]!["audio_data"]);
        AssertHeaders(stream ? GatewayTests.Part(speechWire, "response-metadata") : speechResult["response"]!);
        if (!stream)
        {
            Assert.Equal("hello", (string?)speechResult["request"]!["body"]!["input"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"input_characters":9,"prompt_tokens":4}"""), speechResult["usage"]));
            Assert.Null(speechResult["response"]!["body"]!["audio_data"]);
        }

        using var transcript = await host.PostAsync(stream ? "/api/transcriptions/stream" : "/api/transcriptions",
            stream ? """{"model":"mistral/voxtral-mini-transcribe-3-0","audio":"AQID","inputAudioFormat":{"type":"audio/wav"}}"""
                   : """{"model":"mistral/voxtral-mini-transcribe-3-0","audio":"AQID","mediaType":"audio/wav"}""", MistralKey);
        var transcriptWire = await GatewayTests.Success(transcript);
        var transcription = stream ? GatewayTests.Part(transcriptWire, "finish") : JsonNode.Parse(transcriptWire)!;
        Assert.Equal(0.0044625m, Cost(transcription));
        Assert.True((bool?)transcription["providerMetadata"]!["mistral"]!["extra"]);
        Assert.True(JsonNode.DeepEquals(transcription["providerMetadata"]!["mistral"]!["usage"], transcription["usage"]));
        AssertHeaders(stream ? GatewayTests.Part(transcriptWire, "response-metadata") : transcription["response"]!);
    }

    [Theory]
    [InlineData("gemini-2.5-flash-image", "steps")]
    [InlineData("imagen-4.0-generate-001", "predictions")]
    public async Task Google_images_keep_non_media_response_metadata(string model, string envelope)
    {
        var gemini = envelope == "steps";
        await using var host = await FixtureHost.StartAsync(_ => WithHeaders(FixtureHost.Json(gemini ? """
            {"id":"image-1","steps":[{"type":"model_output","content":[{"type":"image","data":"AQID","mime_type":"image/png","detail":"native"}]}],
             "usage":{"total_input_tokens":4,"total_output_tokens":25,"total_tokens":29}}
            """ : """
            {"predictions":[{"bytesBase64Encoded":"AQID","mimeType":"image/png","detail":"native"}]}
            """)), liveProviders: true);
        using var response = await host.PostAsync("/api/images", $$"""{"model":"google/{{model}}","prompt":"a scene"}""", GoogleKey);
        var result = await Read(response);
        AssertHeaders(result["response"]!);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        var body = result["providerMetadata"]!["google"]!;
        var image = gemini ? body[envelope]![0]!["content"]![0]! : body[envelope]![0]!;
        Assert.Equal("native", (string?)image["detail"]);
        Assert.Null(image[gemini ? "data" : "bytesBase64Encoded"]);
        if (gemini) Assert.Equal(29, (int?)result["usage"]!["totalTokens"]);
        Assert.Null(Cost(result));
    }

    private static HttpResponseMessage WithHeaders(HttpResponseMessage response)
    {
        response.Headers.Add("x-request-id", "media-fixture");
        response.Headers.TryAddWithoutValidation("Set-Cookie", "session=not-for-client");
        response.Headers.TryAddWithoutValidation("X-API-Key", "not-for-client");
        return response;
    }

    private static void AssertHeaders(JsonNode response)
    {
        var safe = response["headers"]!.AsObject();
        Assert.Equal("media-fixture", (string?)Assert.Single(safe, pair => pair.Key.Equals("x-request-id", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.DoesNotContain(safe, pair => pair.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Embedding_uses_the_input_meter_and_rerank_preserves_provider_usage()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/embeddings" => FixtureHost.Json("""{"model":"text-embedding-3-small","data":[{"index":0,"embedding":[1.0,0.0]}],"usage":{"prompt_tokens":20,"total_tokens":21}}"""),
            "/api/v1/rerank" => FixtureHost.Json("""{"id":"r1","results":[{"index":0,"relevance_score":0.8}],"usage":{"cost":0.015,"native":true}}"""),
            _ => throw new InvalidOperationException(request.Path)
        }, media: true);
        using var embed = await host.PostAsync("/api/embeddings", """{"model":"openai/text-embedding-3-small","values":["a"]}""", OpenAiKey);
        var embeddings = await Read(embed);
        Assert.Equal(0.0000004m, Cost(embeddings));
        Assert.Equal(21, (int?)embeddings["usage"]!["tokens"]);
        using var rerank = await host.PostAsync("/api/rerank", """{"model":"openrouter/vendor/rank","query":"a","documents":{"type":"text","values":["a"]}}""", RouterKey);
        var ranking = await Read(rerank);
        Assert.Equal(0.015m, Cost(ranking));
        Assert.True((bool?)ranking["providerMetadata"]!["openrouter"]!["usage"]!["native"]);
    }

    [Fact]
    public async Task OpenRouter_video_has_no_cost_until_completion()
    {
        var polls = 0;
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/api/v1/videos" => FixtureHost.Json("""{"id":"job","usage":{"cost":12}}"""),
            "/api/v1/videos/job" when Interlocked.Increment(ref polls) == 1 => FixtureHost.Json("""{"status":"pending","usage":{"cost":12}}"""),
            "/api/v1/videos/job" => FixtureHost.Json("""{"status":"completed","usage":{"cost":0.75}}"""),
            "/api/v1/videos/job/content?index=0" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        }, services => services.AddStreaikReferences().AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider()), media: true);
        using var start = await host.PostAsync("/api/videos", """{"model":"openrouter/vendor/video","prompt":"move"}""", RouterKey);
        var operation = await Read(start);
        Assert.Null(Cost(operation));
        var path = "/api/videos/" + (string?)operation["operation"];
        using var pending = await host.GetAsync(path, RouterKey);
        Assert.Null(Cost(await Read(pending)));
        using var completed = await host.GetAsync(path, RouterKey);
        Assert.Equal(0.75m, Cost(await Read(completed)));
    }

    private static decimal? Cost(JsonNode result)
    {
        Assert.Null(result["gateway"]);
        Assert.Null(result["cost"]);
        return result["providerMetadata"]?["gateway"]?["cost"]?.GetValue<decimal>();
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Binary(string mime)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
}
