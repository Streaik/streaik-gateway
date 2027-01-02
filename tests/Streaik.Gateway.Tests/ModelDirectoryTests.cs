using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class ModelDirectoryTests
{
    [Fact]
    public async Task OpenRouter_excludes_batch_before_expansion_and_lists_only_auto_routers_as_language_only()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/api/v1/models?output_modalities=all" => FixtureHost.Json("""
                {"data":[
                  {"id":"org/multi:batch","architecture":{"output_modalities":["text","image","video","audio"]}},
                  {"id":"org/embed:batch","type":"embedding"},
                  {"id":"openrouter/auto:batch"},
                  {"id":"openrouter/auto","architecture":{"output_modalities":["text","image"]}},
                  {"id":"openrouter/auto-code","type":"image"},
                  {"id":"openrouter/auto-beta","architecture":{"output_modalities":["image"]}},
                  {"id":"org/auto","architecture":{"output_modalities":["text","image"]}},
                  {"id":"org/batch:free","type":"embedding"},
                  {"id":"org/multi:batch-preview","type":"image"}
                ]}
                """),
            "/api/v1/models?output_modalities=speech,transcription" => FixtureHost.Json("""
                {"data":[
                  {"id":"org/stt:batch","type":"transcription"},
                  {"id":"org/tts:BATCH","architecture":{"output_modalities":["speech"]}},
                  {"id":"org/stt","type":"transcription"},
                  {"id":"openrouter/auto","type":"speech"}
                ]}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }, media: true);
        using var response = await host.GetAsync("/v1/models", ("X-OpenRouter-Key", "fixture"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToLookup(item => (string)item!["id"]!, item => (string)item!["type"]!);
        Assert.DoesNotContain(models, group => group.Key.EndsWith(":batch", StringComparison.OrdinalIgnoreCase));
        foreach (var router in new[] { "auto", "auto-code", "auto-beta" })
            Assert.Equal("language", Assert.Single(models[$"openrouter/openrouter/{router}"]));
        Assert.Equal(new[] { "image", "language" }, models["openrouter/org/auto"].Order());
        Assert.Equal("embedding", Assert.Single(models["openrouter/org/batch:free"]));
        Assert.Equal("image", Assert.Single(models["openrouter/org/multi:batch-preview"]));
        Assert.Equal("transcription", Assert.Single(models["openrouter/org/stt"]));
    }

    [Fact]
    public async Task Moonshot_infers_Kimi_families_without_replacing_live_metadata_or_hosted_agents()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""
                {"data":[
                  {"id":"kimi-k3.2-flash","object":"model"},
                  {"id":"kimi-k3.1-pro-highspeed","type":"model","context_length":456789,"max_tokens":1234,"display_name":"Live Highspeed"},
                  {"id":"kimi-k30-preview","type":"unknown"},
                  {"id":"Kimi-next","type":"other","pricing":{"input":"0.000001","output":"0.000002"}},
                  {"id":"kimi-k3-embed","type":"embedding"},
                  {"id":"kimiko","type":"unknown"},
                  {"id":"agent/kimi-test"}
                ]}
                """),
            "/v1/agents" => FixtureHost.Json("""{"items":[{"id":"kimi-test","name":"Hosted"}]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }, moonshotJinaBlackForestLabs: true);
        using var response = await host.GetAsync("/v1/models", ("X-Moonshot-Key", "fixture"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(item => (string)item!["id"]!, item => item!);
        var flash = models["moonshot/kimi-k3.2-flash"];
        Assert.Equal("language", (string?)flash["type"]);
        Assert.Equal(1048576, (int?)flash["context_window"]);
        Assert.Null(flash["max_tokens"]);
        Assert.Null(flash["pricing"]);
        var fast = models["moonshot/kimi-k3.1-pro-highspeed"];
        Assert.Equal("language", (string?)fast["type"]);
        Assert.Equal("Live Highspeed", (string?)fast["name"]);
        Assert.Equal(456789, (int?)fast["context_window"]);
        Assert.Equal(1234, (int?)fast["max_tokens"]);
        Assert.Equal("language", (string?)models["moonshot/kimi-k30-preview"]["type"]);
        Assert.Null(models["moonshot/kimi-k30-preview"]["context_window"]);
        Assert.Equal("language", (string?)models["moonshot/Kimi-next"]["type"]);
        Assert.Equal("0.000001", models["moonshot/Kimi-next"]["pricing"]!["input"]!.ToString());
        Assert.Equal("embedding", (string?)models["moonshot/kimi-k3-embed"]["type"]);
        Assert.Null(models["moonshot/kimi-k3-embed"]["context_window"]);
        Assert.NotEqual("language", (string?)models["moonshot/kimiko"]["type"]);
        Assert.Equal("Hosted", (string?)models["moonshot/agent/kimi-test"]["name"]);
    }

    [Fact]
    public async Task OpenRouter_uses_output_modalities_and_preserves_multimodal_ids()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Host == "openrouter.ai"
            ? FixtureHost.Json("""
                {"data":[
                  {"id":"org/vision-reader","architecture":{"input_modalities":["text","image"],"output_modalities":["text"]}},
                  {"id":"org/multimodal","name":"Model 2.5 · Voice","created":1700000000,"tags":["agent","voice","translate","realtime","tools"],"architecture":{"input_modalities":["text"],"output_modalities":["text","image"]},"top_provider":{"max_completion_tokens":2048}},
                  {"id":"org/speech-to-text","architecture":{"input_modalities":["audio"],"output_modalities":["text"]}}
                ]}
                """) : new HttpResponseMessage(HttpStatusCode.NotFound), media: true);
        using var response = await host.GetAsync("/v1/models", ("X-OpenRouter-Key", "fixture"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToLookup(item => (string)item!["id"]!, item => item!);
        Assert.Equal("language", (string?)Assert.Single(models["openrouter/org/vision-reader"])["type"]);
        Assert.Equal("transcription", (string?)Assert.Single(models["openrouter/org/speech-to-text"])["type"]);
        var multimodal = models["openrouter/org/multimodal"].ToArray();
        Assert.Equal(new[] { "image", "language" }, multimodal.Select(item => (string)item["type"]!).Order());
        Assert.All(multimodal, item =>
        {
            Assert.Equal("Model 2.5 Voice", (string)item["name"]!);
            Assert.Equal(1700000000L, (long)item["created"]!);
            Assert.Equal(2048, (int)item["max_tokens"]!);
            Assert.Null(item["tags"]);
        });
        Assert.Equal(new[] { "/api/v1/models?output_modalities=all", "/api/v1/models?output_modalities=speech,transcription" },
            host.Requests.Where(request => request.Host == "openrouter.ai").Select(request => request.Path));
    }

    [Fact]
    public async Task Listing_normalizes_types_and_tags_and_omits_moderation()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Host switch
        {
            "api.openai.com" => FixtureHost.Json("""
                {"data":[
                  {"id":"gpt-6.2","tags":{"unexpected":true}}, {"id":"text-embedding-3-small"}, {"id":"image-to-video"},
                  {"id":"omni-moderation-latest"}, {"id":"gpt-content-filter","type":" Moderation "},
                  {"id":"vendor/realtime-dashboard"}, {"id":"gpt-4o-audio-preview"},
                  {"id":"gpt-realtime-mini","tags":["Voice","real-time","Realtime","voice"]},
                  {"id":"gpt-realtime"}, {"id":"gpt-realtime-2025-08-28"},
                  {"id":"gpt-realtime-2.1-mini","tags":["realtime-speech","realtime-token","realtime-secret","tools"]}, {"id":"gpt-realtime-2.1"}, {"id":"gpt-realtime-2"},
                  {"id":"gpt-realtime-1.5"}, {"id":"gpt-realtime-2.1-mini-2026-10-01"},
                  {"id":"gpt-realtime-transcribe","type":"transcription","tags":["asr"]},
                  {"id":"gpt-audio-1.5","type":"audio"}, {"id":"gpt-live-1"}, {"id":"gpt-live-1-2026-10-01","type":"language"},
                  {"id":"gpt-live-1.1"}, {"id":"gpt-live-1.2"}, {"id":"gpt-live-1.2-2026-12-18","owned_by":"openai-fixture","context_window":128000},
                  {"id":"gpt-live-transcribe"}, {"id":"gpt-live-transcribe-2026-10-01"}, {"id":"gpt-realtime-whisper"},
                  {"id":"gpt-transcribe","tags":["transcription-file","transcription-file-stream"]},
                  {"id":"gpt-image-1","type":" language ","tags":["streaming","translate","agent"]},
                  {"id":"tts-1"}, {"id":"tts-1-hd"}, {"id":"gpt-4o-mini-tts","type":"model"},
                  {"id":"gpt-4o-mini-tts-2025-12-15"}, {"id":"whisper-1"}
                ]}
                """),
            "generativelanguage.googleapis.com" => FixtureHost.Json("""
                {"data":[{"id":"models/gemini-2.5-flash-native-audio-preview","tags":["voice","agent"]},
                  {"id":"models/gemini-embedding-001","tags":["real-time","translate","provider-tag"]}]}
                """),
            "api.x.ai" => FixtureHost.Json("""
                {"data":[{"id":"grok-voice-latest","type":"model","owned_by":"xai"},{"id":"grok-4"}]}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }, media: true, liveProviders: true);

        using var response = await host.GetAsync("/v1/models", ("X-OpenAI-Key", "fixture"), ("X-Google-Key", "fixture"),
            ("X-SpaceXSI-Key", "fixture"), ("X-AssemblyAI-Key", "fixture"), ("X-Deepgram-Key", "fixture"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(item => ((string)item!["id"]!, (string)item["type"]!), item => item!);
        Assert.DoesNotContain(models.Keys, key => key.Item2 == "moderation" || key.Item1 is "openai/omni-moderation-latest" or "openai/gpt-content-filter");
        Check("openai/gpt-6.2", "language");
        Check("openai/text-embedding-3-small", "embedding");
        Check("openai/image-to-video", "video");
        Check("openai/vendor/realtime-dashboard", "other");
        Check("openai/gpt-4o-audio-preview", "audio");
        Check("openai/gpt-image-1", "language"); // Explicit provider type wins; streaming is not realtime.
        Check("openai/gpt-realtime-mini", "audio", "realtime");
        foreach (var name in new[] { "gpt-realtime", "gpt-realtime-2025-08-28", "gpt-realtime-2.1-mini", "gpt-realtime-2.1", "gpt-realtime-2", "gpt-realtime-1.5", "gpt-realtime-2.1-mini-2026-10-01" })
        {
            Check($"openai/{name}", "audio", "realtime");
            Check($"openai/{name}", "speech", "realtime");
            Check($"openai/{name}/cedar", "audio", "realtime", "voice");
            Check($"openai/{name}/cedar", "speech", "realtime", "voice");
            Assert.Equal(10, models.Keys.Count(key => key.Item2 == "audio" && key.Item1.StartsWith($"openai/{name}/", StringComparison.Ordinal)));
            Assert.True(JsonNode.DeepEquals(models[($"openai/{name}", "speech")]["pricing"], models[($"openai/{name}/cedar", "speech")]["pricing"]));
        }
        Assert.False(models.ContainsKey(("openai/gpt-realtime-mini", "speech")));
        Check("openai/gpt-realtime-mini/cedar", "audio", "realtime", "voice");
        Assert.False(models.ContainsKey(("openai/gpt-realtime-mini/cedar", "speech")));
        Assert.False(models.ContainsKey(("openai/gpt-realtime/yomna", "audio")));
        Assert.False(models.ContainsKey(("openai/gpt-realtime-whisper", "speech")));
        Check("openai/gpt-realtime-transcribe", "transcription", "realtime");
        Check("openai/gpt-audio-1.5", "language");
        Assert.False(models.ContainsKey(("openai/gpt-audio-1.5", "audio")));
        Check("openai/gpt-live-1", "audio", "realtime");
        Check("openai/gpt-live-1-2026-10-01", "audio", "realtime");
        Check("openai/gpt-live-1.2", "audio", "realtime", "video");
        Check("openai/gpt-live-1.2-2026-12-18", "audio", "realtime", "video");
        Check("openai/gpt-live-1.1/yomna", "audio", "realtime", "voice");
        Check("openai/gpt-live-1.2/cedar", "audio", "realtime", "video", "voice");
        Check("openai/gpt-live-1.2-2026-12-18/luciernaga", "audio", "realtime", "video", "voice");
        Assert.Equal(48, models.Keys.Count(key => key.Item1.StartsWith("openai/gpt-live-1.2/", StringComparison.Ordinal)));
        var liveVoice = models[("openai/gpt-live-1.2-2026-12-18/luciernaga", "audio")];
        Assert.Equal("gpt-live-1.2-2026-12-18 Luciérnaga", (string)liveVoice["name"]!);
        Assert.Equal("openai-fixture", (string?)liveVoice["owned_by"]);
        Assert.Equal(128000, (int?)liveVoice["context_window"]);
        Assert.False(models.ContainsKey(("openai/gpt-live-1.2", "video")));
        Check("openai/gpt-live-transcribe", "transcription", "realtime");
        Check("openai/gpt-live-transcribe-2026-10-01", "transcription", "realtime");
        Check("openai/gpt-realtime-whisper", "transcription", "realtime");
        Check("openai/gpt-transcribe", "transcription", "realtime");
        Assert.DoesNotContain(models.Keys, key => key.Item1.StartsWith("openai/tts-1", StringComparison.Ordinal)
            || key.Item1.StartsWith("openai/gpt-4o-mini-tts", StringComparison.Ordinal)
            || key.Item1.StartsWith("openai/gpt-live-transcribe/", StringComparison.Ordinal));
        Check("openai/whisper-1", "transcription");
        Check("google/gemini-2.5-flash-native-audio-preview", "audio", "realtime", "video");
        Check("google/gemini-embedding-001", "embedding");
        Check("spacexsi/grok-voice-latest", "audio", "realtime");
        Check("spacexsi/grok-4", "language");
        Assert.Equal("spacexsi", (string?)models[("spacexsi/grok-voice-latest", "audio")]["owned_by"]);
        Assert.DoesNotContain(models.Keys, key => key.Item1 == "xai/grok-voice-latest");
        Check("assemblyai/assemblyai-stt-3-7-realtime", "transcription", "realtime");
        Check("assemblyai/universal-3-6-pro", "transcription", "realtime");
        Check("deepgram/nova-3", "transcription", "realtime");
        Check("deepgram/aura-2-asteria-en", "speech", "realtime");
        Check("deepgram/aura-2-thalia-en", "speech");

        void Check(string id, string type, params string[] tags)
        {
            var model = models[(id, type)];
            Assert.False(model.AsObject().ContainsKey("types"));
            Assert.Equal(tags.Order(), (model["tags"]?.AsArray().Select(tag => (string)tag!) ?? []).Order());
        }
    }

    [Fact]
    public async Task SpaceXSI_exposes_grok_voice_when_the_language_model_directory_omits_it()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("""{"data":[{"id":"grok-4"}]}"""), liveProviders: true);
        using var response = await host.GetAsync("/v1/models", ("X-SpaceXSI-Key", "fixture"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        var voice = Assert.Single(models, model => (string?)model?["id"] == "spacexsi/grok-voice-latest")!;
        Assert.Equal("audio", (string?)voice["type"]);
        Assert.Equal("spacexsi", (string?)voice["owned_by"]);
        Assert.Equal("realtime", (string?)Assert.Single(voice["tags"]!.AsArray()));
    }

    [Fact]
    public async Task Anthropic_ignores_upstream_tag_values_without_losing_models_or_metadata()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Host == "api.anthropic.com"
            ? FixtureHost.Json("""
                {"data":[{"id":"claude-typed","created_at":"2025-01-01T01:00:00+01:00","tags":["real-time","voice","agent","translate","provider-tag"]},
                  {"id":"claude-untyped","created_at":"not a date","description":"Model description","context_window":16384,"tags":[42]}],"has_more":false}
                """) : new HttpResponseMessage(HttpStatusCode.NotFound));

        using var response = await host.GetAsync("/v1/models", ("X-Anthropic-Key", "fixture"));
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(item => (string)item!["id"]!, item => item!);
        Assert.Equal(2, models.Count);
        Assert.All(models.Values, model =>
        {
            Assert.Equal("language", (string?)model["type"]);
            Assert.Null(model["tags"]);
        });
        Assert.Equal(1735689600L, (long)models["anthropic/claude-typed"]["created"]!);
        Assert.Null(models["anthropic/claude-untyped"]["created"]);
        Assert.Equal("Model description", (string?)models["anthropic/claude-untyped"]["description"]);
        Assert.Equal(16384, (int?)models["anthropic/claude-untyped"]["context_window"]);
    }
}
