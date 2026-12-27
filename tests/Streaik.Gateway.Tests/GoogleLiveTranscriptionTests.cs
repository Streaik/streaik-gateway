using System.Net;
using System.Text.Json.Nodes;
using Streaik.Catalog;

namespace Streaik.Gateway.Tests;

public sealed class GoogleLiveTranscriptionTests
{
    private static readonly string[] Retired = ["gemini-2.5-computer-use-preview-10-2025", "gemini-2.5-flash", "gemini-2.5-pro",
        "gemini-3.1-flash-lite-preview", "gemini-3.5-flash", "gemini-3.7-flash", "gemini-4-argon", "antigravity-preview-05-2026"];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_omits_retired_models_and_agent_on_all_sources(bool fallback)
    {
        var ids = Retired.Append("gemini-3.8-flash").Append("gemini-2.5-flash-lite").ToArray();
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1beta/models?pageSize=1000" => fallback ? FixtureHost.Json("{}") : FixtureHost.Json(
                System.Text.Json.JsonSerializer.Serialize(new { models = ids.Select(id => new { name = $"models/{id}", supportedGenerationMethods = new[] { "generateContent" } }) })),
            "/v1beta/openai/models" when fallback => FixtureHost.Json(System.Text.Json.JsonSerializer.Serialize(new
            {
                data = ids.SelectMany(id => new[] { "language", "transcription" }.Select(type => new { id = $"models/{id}", type }))
            })),
            "/v1beta/agents?page_size=1000" => FixtureHost.Json("""{"agents":[{"id":"antigravity-preview-05-2026"},{"id":"antigravity-preview-09-2026"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        }, liveProviders: true);
        using var response = await host.GetAsync("/v1/models", ("x-google-key", "google-fixture-key"));
        var data = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        var discovered = data.Select(row => (string?)row?["id"]).ToArray();
        Assert.All(Retired, id => Assert.DoesNotContain(discovered, model => model == $"google/{id}" || model == $"google/agents/{id}"));
        Assert.Equal(2, discovered.Count(model => model == "google/gemini-3.8-flash"));
        Assert.Contains("google/gemini-2.5-flash-lite", discovered);
        Assert.Contains("google/agents/antigravity-preview-09-2026", discovered);
        foreach (var card in new[] { "google", "google/batch", "google/flex", "google/priority", "google/contributor" })
            Assert.All(Retired, id => Assert.False(ProviderCatalog.ReadPricing(card)!.ContainsKey($"google/{id}")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Catalog_distinguishes_transcription_from_voice_on_both_Google_listings(bool useFallback)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1beta/models?pageSize=1000" => useFallback ? FixtureHost.Json("{}") : FixtureHost.Json("""
                {"models":[{"name":"models/gemini-3.5-transcribe-live","supportedGenerationMethods":["bidiGenerateContent"]},{"name":"models/gemini-transcribe-live-1","supportedGenerationMethods":["bidiGenerateContent"]},{"name":"models/gemini-transcribe-1","supportedGenerationMethods":["generateContent"]},{"name":"models/gemini-2.5-flash-native-audio-preview"}]}
                """),
            "/v1beta/openai/models" when useFallback => FixtureHost.Json("""
                {"data":[{"id":"models/gemini-3.5-transcribe-live","type":"audio"},{"id":"models/gemini-transcribe-live-1","type":"audio"},{"id":"models/gemini-transcribe-1","type":"language","tags":["realtime"]},{"id":"models/gemini-2.5-flash-native-audio-preview"}]}
                """),
            "/v1beta/agents?page_size=1000" => FixtureHost.Json("{}"),
            _ => throw new InvalidOperationException("Unexpected Google request.")
        }, liveProviders: true);
        using var catalog = await host.GetAsync("/v1/models", ("x-google-key", "google-fixture-key"));
        var data = JsonNode.Parse(await GatewayTests.Success(catalog))!["data"]!.AsArray();
        var live = Assert.Single(data, row => (string?)row?["id"] == "google/gemini-3.5-transcribe-live")!;
        Assert.Equal("transcription", (string?)live["type"]);
        Assert.Equal("realtime", (string?)Assert.Single(live["tags"]!.AsArray()));
        Assert.Equal("0.0000035", live["pricing"]!["input"]!.ToString());
        Assert.Equal("0.000021", live["pricing"]!["output"]!.ToString());
        var current = Assert.Single(data, row => (string?)row?["id"] == "google/gemini-transcribe-live-1")!;
        Assert.Equal("transcription", (string?)current["type"]);
        Assert.Equal("realtime", (string?)Assert.Single(current["tags"]!.AsArray()));
        Assert.Equal(0.0000025m, decimal.Parse(current["pricing"]!["input"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));
        var batch = Assert.Single(data, row => (string?)row?["id"] == "google/gemini-transcribe-1")!;
        Assert.Equal("transcription", (string?)batch["type"]);
        Assert.Null(batch["tags"]);
        Assert.Equal(0.0000075m, decimal.Parse(batch["pricing"]!["output"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));
        var voice = Assert.Single(data, row => (string?)row?["id"] == "google/gemini-2.5-flash-native-audio-preview")!;
        Assert.Equal("audio", (string?)voice["type"]);
    }

    [Theory]
    [InlineData("gemini-3.5-transcribe-live")]
    [InlineData("gemini-transcribe-live-1")]
    public async Task Transcribe_Live_mints_a_constrained_beta_token_and_rejects_file_uploads(string model)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"name":"auth_tokens/temporary-google-token"}"""), liveProviders: true);
        using var token = await host.PostAsync($"/api/realtime/token/google/{model}", """
            {"sessionConfig":{"providerOptions":{"google":{"uses":1,"bidiGenerateContentSetup":{
              "model":"models/not-the-route-model","generationConfig":{"responseModalities":["TEXT"]},
              "inputAudioTranscription":{"languageCodes":["nl-NL"],"mode":"VERBATIM"}}}}}}
            """, ("x-google-key", "google-fixture-key"));
        Assert.True(token.Headers.CacheControl?.NoStore);
        var output = await GatewayTests.Success(token);
        Assert.DoesNotContain("google-fixture-key", output);
        var payload = JsonNode.Parse(output)!;
        Assert.Equal("auth_tokens/temporary-google-token", (string?)payload["token"]);
        Assert.EndsWith(".v1beta.GenerativeService.BidiGenerateContentConstrained", (string?)payload["url"]);

        using var file = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"google/{{model}}","audio":"YXVkaW8=","mediaType":"audio/wav"}
            """, ("x-google-key", "google-fixture-key"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, file.StatusCode);

        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/v1beta/auth_tokens", upstream.Path);
        Assert.Equal("google-fixture-key", upstream.Headers["x-goog-api-key"]);
        Assert.Equal(1, (int?)upstream.Body!["uses"]);
        Assert.False(upstream.Body.AsObject().ContainsKey("fieldMask")); // An omitted field mask locks the whole setup.
        Assert.True(DateTimeOffset.TryParse((string?)upstream.Body["newSessionExpireTime"], out var startBefore));
        Assert.True(DateTimeOffset.TryParse((string?)upstream.Body["expireTime"], out var expires));
        Assert.True(startBefore < expires);
        Assert.Equal(expires.ToUnixTimeSeconds(), (long?)payload["expiresAt"]);
        var setup = upstream.Body["bidiGenerateContentSetup"]!;
        Assert.Equal($"models/{model}", (string?)setup["model"]);
        Assert.Equal("TEXT", (string?)Assert.Single(setup["generationConfig"]!["responseModalities"]!.AsArray()));
        Assert.Equal("nl-NL", (string?)Assert.Single(setup["inputAudioTranscription"]!["languageCodes"]!.AsArray()));
        Assert.Equal("VERBATIM", (string?)setup["inputAudioTranscription"]!["mode"]);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Batch_transcription_uses_native_audio_and_keeps_usage_and_cost(bool chat, bool hasCompleteUsage)
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1beta/interactions" => FixtureHost.Json($$"""
                {"steps":[{"type":"model_output","content":[{"type":"text","text":"Hello","annotations":[
                  {"type":"word_info","text":"Hello","start_offset":"0.100s","end_offset":"0.400s","speaker":"spk:0","language_code":"en"}]}]}],
                 "usage":{"total_input_tokens":100,"input_tokens_by_modality":[{"modality":"audio","tokens":100}]{{(hasCompleteUsage ? ",\"total_output_tokens\":10,\"total_tokens\":110" : "")}}}
                }
                """),
            _ => throw new InvalidOperationException($"Unexpected Google request {request.Path}")
        }, liveProviders: true);
        using var reply = await host.PostAsync(chat ? "/api/chat" : "/api/transcriptions", chat ? """
            {"model":"google/gemini-transcribe-1","messages":[{"id":"u","role":"user","parts":[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}],
              "providerMetadata":{"google":{"generation_config":{"transcription_config":{"mode":{"type":"verbatim","timestamp_granularities":["word"]}}}}}}
            """ : """
            {"model":"google/gemini-transcribe-1","audio":"AQID","mediaType":"audio/wav",
              "providerOptions":{"google":{"generation_config":{"transcription_config":{"mode":{"type":"verbatim","timestamp_granularities":["word"]}}}}}}
            """, ("x-google-key", "google-fixture-key"));
        var wire = await GatewayTests.Success(reply);
        var result = chat ? GatewayTests.Part(wire, "finish")["messageMetadata"]! : JsonNode.Parse(wire)!;
        Assert.Contains("Hello", wire);
        var metadata = result["providerMetadata"]!;
        Assert.Equal("spk:0", (string?)metadata["google"]!["annotations"]![0]!["speaker"]);
        if (hasCompleteUsage)
        {
            Assert.Equal(0.0002m, (decimal?)metadata["gateway"]!["cost"]);
            // The chat stream may also carry existing gateway timing metrics.
            Assert.All(metadata["gateway"]!.AsObject(), field => Assert.True(field.Key == "cost" || chat && field.Key == "ttft"));
        }
        else Assert.Null(metadata["gateway"]);
        if (!chat)
        {
            Assert.Equal(0.1, (double?)result["segments"]![0]!["startSecond"]);
            Assert.True(JsonNode.DeepEquals(result["segments"], result["words"]));
            Assert.True(JsonNode.DeepEquals(metadata["google"]!["usage"], result["usage"]));
            Assert.Equal("model_output", (string?)result["response"]!["body"]!["steps"]![0]!["type"]);
            Assert.Contains(result["response"]!["headers"]!.AsObject(), field => field.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase));
        }
        var body = Assert.Single(host.Requests).Body!;
        Assert.Equal("gemini-transcribe-1", (string?)body["model"]);
        Assert.Equal("audio", (string?)Assert.Single(body["input"]!.AsArray())!["type"]);
        Assert.Equal("word", (string?)body["generation_config"]!["transcription_config"]!["mode"]!["timestamp_granularities"]![0]);
    }

    [Theory]
    [InlineData("null", "{\"type\":\"verbatim\",\"timestamp_granularities\":[\"word\"]}")]
    [InlineData("{\"type\":\"verbatim\",\"diarization_mode\":\"speaker\"}", "{\"type\":\"verbatim\",\"diarization_mode\":\"speaker\",\"timestamp_granularities\":[\"word\"]}")]
    [InlineData("{\"type\":\"verbatim\",\"timestamp_granularities\":[]}", "{\"type\":\"verbatim\",\"timestamp_granularities\":[]}")]
    [InlineData("\"smart\"", "\"smart\"")]
    public async Task Batch_timestamp_defaults_fill_only_missing_Gemini_verbatim_options(string nativeMode, string expectedMode)
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""
            {"steps":[{"type":"model_output","content":[{"type":"text","text":"Hello","annotations":[{"type":"word_info","text":"Hello","language_code":"en"}]}]}]}
            """), liveProviders: true);
        var config = new JsonObject { ["language_codes"] = new JsonArray(JsonValue.Create("en-US")) };
        if (nativeMode != "null") config["mode"] = JsonNode.Parse(nativeMode);
        var native = new JsonObject { ["google"] = new JsonObject { ["generation_config"] = new JsonObject { ["transcription_config"] = config } } };
        using var response = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"google/gemini-transcribe-1","audio":"AQID","mediaType":"audio/wav","timestampGranularities":["word","segment"],"providerOptions":{{native}} }
            """, ("x-google-key", "google-fixture-key"));
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        var sent = Assert.Single(host.Requests).Body!["generation_config"]!["transcription_config"]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedMode), sent["mode"]));
        Assert.Equal("en-US", (string?)sent["language_codes"]![0]);
        Assert.Null(result["words"]);
        Assert.Empty(result["segments"]!.AsArray());
        Assert.Equal(new[] { "timestampGranularities.word", "timestampGranularities.segment" },
            result["warnings"]!.AsArray().Select(value => (string?)value!["feature"]));
    }
}
