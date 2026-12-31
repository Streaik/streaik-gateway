using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class OyuCicoraBodhanTests
{
    private static readonly (string, string) Oyu = ("X-Oyu-Key", "oyu-fixture"), Bodhan = ("X-BodhanAI-Key", "bodhan-fixture"), Cicora = ("X-Cicora-Key", "cicora-fixture");
    private const string Chat = "/v1/chat/completions";
    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond) => StartAsync(r =>
    {
        Assert.Equal("Bearer " + (r.Host switch { "api.oyu.so" => Oyu.Item2, "api.bodhan.ai" => Bodhan.Item2, "api.cicora.ai" => Cicora.Item2,
            _ => throw new InvalidOperationException(r.Host) }), r.Headers["Authorization"]);
        return r.Path switch
        {
            "/v1/models" => Json("""{"data":[{"id":"oyuLLM"},{"id":"orchu"},{"id":"shidten"},{"id":"NewChat"}]}"""),
            "/v1/models?limit=1000&offset=0" => Json("""{"data":[{"id":"org/Case","available":true,"architecture":{"output_modalities":["text","image"]}},{"id":"off","available":false,"architecture":{"output_modalities":["text"]}}]}"""),
            "/v1/models?limit=1000&offset=2" => Json("""{"data":[{"id":"Jev","available":true,"supported_parameters":["state","questions"]}]}"""),
            "/v1/models?limit=1000&offset=3" => Json("""{"data":[]}"""),
            "/v1/images/models" => Json("""
                {"data":[{"id":"public-id","canonical_slug":"other/slug","available":true,"capabilities":{"generation":true,"edit":true},
                 "pricing":[{"currency":"EUR","enabled":true,"operation":"GENERATION","resolution":"1K","dimensionRule":null,"pricePerImage":0.125},
                 {"currency":"EUR","enabled":true,"operation":"GENERATION","resolution":"2K","dimensionRule":{"kind":"grid_scale"},"pricePerImage":0.75}]},
                 {"id":"org/Case","available":true}]}
                """),
            "/v1/videos/models" => Json("""{"data":[{"id":"video","available":true,"minimum_price_per_second":7}]}"""),
            "/api/models?kind=audio" => Json("""{"data":[{"id":"vendor/audio","available":true,"audio":{"operations":["speech","transcription"],"profiles":[{"operation":"speech","profiles":[{"voice":"Sam","format":"mp3"},{"voice":"Sam","format":"pcm"}]}]}},{"id":"song","available":true,"audio":{"operations":["music"]}}]}"""),
            _ => respond(r)
        };
    }, configure: services => services.AddOyu().AddCicora().AddBodhanAI().AddStreaikReferences()
        .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider()), additionalHttpClients: ["oyu", "cicora", "bodhanai", "cicora-delivery"]);

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    [Fact]
    public async Task Discovery_is_key_scoped_and_preserves_ids_and_modalities()
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        using var unkeyed = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Oyu, Bodhan, Cicora);
        var rows = (await Read(response))["data"]!.AsArray().ToLookup(x => (string)x!["id"]!, x => (string)x!["type"]!);
        Assert.Equal(45, rows.Count(r => r.Key.StartsWith("bodhanai/indic-speak/")));
        Assert.Equal(4, rows.Count(r => r.Key.StartsWith("oyu/tsuurAI/")));
        foreach (var id in new[] { "oyu/tAiL", "oyu/NewChat", "bodhanai/indic-ocr" }) Assert.Equal("language", Assert.Single(rows[id]));
        Assert.Equal("image", Assert.Single(rows["oyu/shidten"]));
        Assert.Equal("image", Assert.Single(rows["cicora/public-id"]));
        Assert.Empty(rows["cicora/other/slug"]);
        Assert.Empty(rows["cicora/off"]);
        Assert.Equal("decision", Assert.Single(rows["cicora/Jev"]));
        Assert.Equal(new[] { "image", "language" }, rows["cicora/org/Case"].Order());
        Assert.Equal("speech", Assert.Single(rows["cicora/vendor/audio/Sam"]));
        Assert.Equal(new[] { "speech", "transcription" }, rows["cicora/vendor/audio"].Order());
    }

    [Theory]
    [InlineData("indic-translate", "/translate", "target_language", "translation")]
    [InlineData("indic-transliterate", "/transliterate", "language", "transliteration")]
    public async Task Bodhan_native_tasks_never_forward_chat_settings(string model, string path, string field, string result)
    {
        await using var host = await Start(r => Json(new JsonObject { [result] = "output", ["truncated"] = true,
            ["usage"] = new JsonObject { ["prompt_tokens"] = 2, ["completion_tokens"] = 3, ["total_tokens"] = 5 } }.ToJsonString()));
        using var response = await host.PostAsync(Chat, $$$"""
            {"model":"bodhanai/{{{model}}}","temperature":0.7,"max_tokens":40,"messages":[{"role":"user","content":"source"}],
             "bodhanai":{"{{{field}}}":"hi","script":"roman","source":"bad"}}
            """, Bodhan, Cicora);
        var reply = await Read(response);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(path, sent.Path);
        Assert.Equal(4, sent.Body!.AsObject().Count);
        Assert.Equal("hi", (string?)sent.Body[field]);
        Assert.Equal(40, (int?)sent.Body["max_output_tokens"]);
        Assert.Equal("length", (string?)reply["choices"]![0]!["finish_reason"]);
        Assert.Equal(5, (int?)reply["usage"]!["total_tokens"]);
        Assert.DoesNotContain("\"cost\"", reply.ToJsonString());
    }

    [Fact]
    public async Task Truncated_Bodhan_stream_preserves_usage_and_length_without_requesting_upstream_streaming()
    {
        await using var host = await Start(r => Json("""
            {"translation":"partial","truncated":true,"usage":{"prompt_tokens":8,"completion_tokens":4,"total_tokens":12}}
            """));
        using var response = await host.PostAsync("/api/chat", """
            {"model":"bodhanai/indic-translate","messages":[{"role":"user","id":"u","parts":[{"type":"text","text":"source"}]}],
             "providerMetadata":{"bodhanai":{"target_language":"hi"}}}
            """, Bodhan);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"finishReason\":\"length\"", wire);
        Assert.Contains("\"truncated\":true", wire);
        Assert.Contains("\"completionTokens\":4", wire);
        Assert.Contains("\"completion_tokens\":4", wire);
        Assert.Null(Assert.Single(host.Requests).Body!["stream"]);
    }

    [Fact]
    public async Task Cicora_incomplete_image_stream_does_not_repeat_generation()
    {
        await using var host = await Start(r => Sse("""{"type":"image_generation.partial_image","partial_image_index":0,"b64_json":"AQID"}"""));
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"cicora/public-id","prompt":"draw","partial_images":1,"stream":true}""", Cicora);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Contains("partial_image", wire);
        Assert.DoesNotContain("image_generation.completed", wire);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Theory]
    [InlineData("oyu/anir", false)]
    [InlineData("bodhanai/indic-transcribe", true)]
    public async Task File_transcription_sends_only_supported_fields(string model, bool language)
    {
        await using var host = await Start(r => Json("""{"text":"transcript"}"""));
        using var response = await host.PostAsync("/api/transcriptions", $$$$"""
            {"model":"{{{{model}}}}","audio":"AQID","mediaType":"audio/wav","providerOptions":{"oyu":{"language":"hi"},"bodhanai":{"language":"hi"}}}
            """, Oyu, Bodhan);
        Assert.Contains("transcript", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/audio/transcriptions", sent.Path);
        Assert.Equal(language, sent.RawBody!.Contains("language"));
        Assert.DoesNotContain("response_format", sent.RawBody);
    }

    [Fact]
    public async Task Ocr_keeps_native_blocks_and_sends_only_one_page()
    {
        await using var host = await Start(r => r.Path switch
        {
            Chat => Json("""{"id":"ocr","created":1,"model":"indic-ocr","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"page"}}],"blocks":[{"label":"Title","bbox_xyxy":[1,2,3,4]}],"usage":{"prompt_tokens":8,"completion_tokens":2,"total_tokens":10}}"""),
            "/v1/ocr" => Json("""{"text":"page","engine":"tail","seconds":1.2}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var indic = await host.PostAsync(Chat, """
            {"model":"bodhanai/indic-ocr","messages":[{"role":"user","content":[{"type":"text","text":"not a prompt"},{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}],"table_format":"markdown","max_tokens":4096}
            """, Bodhan);
        Assert.Contains("bbox_xyxy", await GatewayTests.Success(indic));
        var sent = Assert.Single(host.Requests).Body!;
        Assert.Single(sent["messages"]![0]!["content"]!.AsArray());
        Assert.Equal("markdown", (string?)sent["table_format"]);
        Assert.Null(sent["stream"]);
        using var tail = await host.PostAsync(Chat, """
            {"model":"oyu/tAiL","messages":[{"role":"user","content":[{"type":"file","file":{"file_data":"data:application/pdf;base64,AQID","filename":"p.pdf"}}]}]}
            """, Oyu);
        Assert.Contains("engine", await GatewayTests.Success(tail));
        Assert.Contains("application/pdf", host.Requests.Last().RawBody);
    }

    [Fact]
    public async Task Orchu_batch_and_portrait_edit_preserve_all_outputs()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/translations" => Json("""{"translations":["one","two"],"count":2,"ms":11}"""),
            "/v1/images/edits" => Json("""{"created":1,"data":[{"b64_json":"AQID","emotion":"wink"},{"b64_json":"BAUG"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var batch = await host.PostAsync(Chat, """{"model":"oyu/orchu","messages":[{"role":"user","content":"unused"}],"oyu":{"texts":["a","b"],"target":"mn","preserve_format":false}}""", Oyu);
        Assert.Contains("two", await GatewayTests.Success(batch));
        Assert.Null(Assert.Single(host.Requests).Body!["text"]);
        using var edit = await host.PostAsync("/v1/images/edits", """{"model":"oyu/shidten","prompt":"","images":[{"image_url":"data:image/png;base64,AQID"}],"outfit":"tee","glasses":false}""", Oyu);
        Assert.Equal(2, (await Read(edit))["data"]!.AsArray().Count);
        Assert.Contains("tee", host.Requests.Last().RawBody);
    }

    [Theory]
    [InlineData("oyu/tsuurAI/simple_male", "simple_male")]
    [InlineData("bodhanai/indic-speak/Kavya", "Kavya")]
    [InlineData("cicora/vendor/audio/Sam", "Sam")]
    public async Task Speech_uses_published_voice_and_native_input(string model, string voice)
    {
        await using var host = await Start(r => Binary("audio/wav"));
        using var response = await host.PostAsync("/api/speech", $$$$"""{"model":"{{{{model}}}}","text":"hello","language":"hi","providerOptions":{"bodhanai":{"style":"news"}}}""", Oyu, Bodhan, Cicora);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST").Body!;
        Assert.Equal(voice, (string?)sent["voice"]);
        Assert.Equal("hello", (string?)sent[voice == "simple_male" ? "text" : "input"]);
        if (voice == "Kavya") Assert.Equal("news", (string?)JsonNode.Parse((string)sent["instructions"]!)!["style"]);
        if (voice == "Sam") Assert.Equal("vendor/audio", (string?)sent["model"]);
    }

    [Theory]
    [InlineData("oyu/oyuLLM")]
    [InlineData("cicora/org/Case")]
    public async Task Responses_replay_is_inline_and_MCP_is_rejected(string model)
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync("/v1/responses", $$"""
            {"model":"{{model}}","input":[{"role":"user","content":"request"},{"type":"function_call","name":"lookup","call_id":"c1","arguments":"{}"},{"type":"function_call_output","call_id":"c1","output":"ready"}]}
            """, Cicora, Oyu);
        await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("/v1/responses", sent.Path);
        Assert.Equal("c1", (string?)sent.Body!["input"]![2]!["call_id"]);
        Assert.Null(sent.Body["previous_response_id"]);
        using var mcp = await host.PostAsync("/v1/responses", $$"""{"model":"{{model}}","input":"test","tools":[{"type":"mcp","server_label":"demo","server_url":"https://example.org/mcp"}]}""", Oyu, Cicora);
        Assert.False(mcp.IsSuccessStatusCode);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Cicora_stream_keeps_the_exact_non_USD_charge_and_usage()
    {
        await using var host = await Start(r => Sse(
            """{"id":"chat1","model":"org/Case","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}""",
            """{"id":"chat1","model":"org/Case","choices":[],"usage":{"prompt_tokens":4,"completion_tokens":1,"total_tokens":5,"cost":1.23,"currency":"EUR"},"cicora":{"billing":{"total_charge":"1.23456789"}}}""", "[DONE]"));
        using var response = await host.PostAsync("/api/chat", """{"model":"cicora/org/Case","messages":[{"id":"1","role":"user","parts":[{"type":"text","text":"hello"}]}]}""", Cicora);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"cost\":1.23456789", wire);
        Assert.Contains("EUR", wire);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Decisions_and_System_One_use_separate_paths()
    {
        await using var host = await Start(r => Json("""{"model":"Jev","answers":{"ok":{"type":"noul","noul":0.75}},"usage":{"input_tokens":8,"output_tokens":0}}"""));
        foreach (var system in new[] { false, true })
        {
            using var response = await host.PostAsync("/api/decisions", $$$$"""
                {"model":"cicora/Jev","state":[{"type":"json","value":{"paid":true}}],"questions":{"ok":{"type":"boolean","instructions":"Paid?"}},"providerOptions":{"cicora":{"systemone":{{{{(system ? "true" : "false")}}}}}}}
                """, Cicora);
            Assert.Contains("0.75", await GatewayTests.Success(response));
            Assert.Equal(system ? "/v1/systemone" : "/api/alpha/decisions", host.Requests.Last().Path);
            Assert.Null(host.Requests.Last().Body!["systemone"]);
        }
    }

    [Fact]
    public async Task Cicora_preserves_messages_version_tools_and_stream_terminal()
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync("/v1/messages", """
            {"model":"cicora/org/Case","messages":[{"role":"user","content":"test"}],"stream":true,"max_tokens":40,
             "tools":[{"name":"lookup","input_schema":{"type":"object"}}]}
            """, Cicora, ("anthropic-version", "2023-06-01"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("message_stop", wire);
        Assert.DoesNotContain("[DONE]", wire);
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        Assert.False(sent.Headers.ContainsKey("x-api-key"));
        Assert.Equal("lookup", (string?)sent.Body!["tools"]![0]!["name"]);
    }

    [Fact]
    public async Task Cicora_pcm_turns_and_audio_geometry_round_trip()
    {
        await using var host = await Start(r =>
        {
            var result = Binary("audio/pcm");
            result.Headers.Add("X-Audio-Sample-Rate", "16000");
            result.Headers.Add("X-Audio-Channels", "2");
            return result;
        });
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"cicora/vendor/audio","input":[{"voice":"Sam","text":"test"},{"text":"again","instructions":"quiet"}],"response_format":"pcm"}
            """, Cicora);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("16000", response.Headers.GetValues("X-Audio-Sample-Rate").Single());
        Assert.Equal("2", response.Headers.GetValues("X-Audio-Channels").Single());
        Assert.Equal("quiet", (string?)Assert.Single(host.Requests, r => r.Method == "POST").Body!["input"]![1]!["instructions"]);
    }

    [Fact]
    public async Task Cicora_accepts_URL_and_multipart_and_preserves_speaker_metadata()
    {
        await using var host = await Start(r => Json("""{"text":"hello","duration":1.25,"words":[{"word":"hello","speaker":"A"}],"usage":{"seconds":1.25}}"""));
        using var url = await host.PostAsync("/v1/audio/transcriptions", """
            {"model":"cicora/vendor/audio","input_audio":{"url":"https://media.example.org/input.wav"},"response_format":"verbose_json","diarize":true}
            """, Cicora);
        Assert.Contains("speaker", await GatewayTests.Success(url));
        Assert.Equal("https://media.example.org/input.wav", (string?)host.Requests.Last().Body!["input_audio"]!["url"]);
        using var file = await host.PostAsync("/api/transcriptions", """
            {"model":"cicora/vendor/audio","mediaType":"audio/wav","audio":"AQID","timestampGranularities":["word","segment"],"providerOptions":{"cicora":{"keyterms":["word","name"]}}}
            """, Cicora);
        Assert.Contains("speaker", await GatewayTests.Success(file));
        var sent = host.Requests.Last();
        Assert.Contains("timestamp_granularities[]", sent.RawBody);
        Assert.Contains("[\"word\",\"name\"]", sent.RawBody);
        Assert.Contains("verbose_json", sent.RawBody);
    }

    [Theory]
    [InlineData("1K", true)]
    [InlineData("2K", false)]
    [InlineData("unknown", false)]
    public async Task Only_a_unique_flat_image_tariff_applies_to_the_delivered_count(string resolution, bool known)
    {
        await using var host = await Start(r => Json("""{"created":1,"data":[{"b64_json":"AQID"},{"b64_json":"BAUG"}]}"""));
        using var response = await host.PostAsync("/api/images", $$$$"""
            {"model":"cicora/public-id","prompt":"draw","n":3,"providerOptions":{"cicora":{"resolution":"{{{{resolution}}}}"}}}
            """, Cicora);
        var metadata = (await Read(response))["providerMetadata"]!;
        Assert.Equal(known ? 0.25m : (decimal?)null, (decimal?)metadata["gateway"]?["cost"]);
        if (known) Assert.Contains("EUR", metadata.ToJsonString());
        Assert.Equal("public-id", (string?)host.Requests.Last().Body!["model"]);
    }

    [Fact]
    public async Task Image_stream_and_partial_job_use_distinct_contracts_without_resubmission()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/images" => Sse("""{"type":"image_generation.partial_image","partial_image_index":0,"b64_json":"BAUG"}""",
                """{"type":"image_generation.completed","b64_json":"AQID"}""", "[DONE]"),
            "/v1/images/jobs" => Json("""{"id":"j1","status":"QUEUED"}""", HttpStatusCode.Accepted),
            "/v1/images/jobs/j1" => Json("""{"id":"j1","status":"PARTIALLY_COMPLETED","error_code":"partial","data":[{"index":1}],"billing":{"settlement_status":"settled","currency":"EUR","net_amount":"1.23","reserved_amount":"5"}}"""),
            "/v1/images/jobs/j1/content?index=1" => Binary("image/png"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var stream = await host.PostAsync("/v1/images/generations", """{"model":"cicora/public-id","prompt":"draw","partial_images":1,"stream":true}""", Cicora);
        var wire = await GatewayTests.Success(stream);
        Assert.Contains("image_generation.partial_image", wire);
        Assert.Contains("image_generation.completed", wire);
        using var response = await host.PostAsync("/api/images", """{"model":"cicora/public-id","prompt":"draw","providerOptions":{"cicora":{"async":true}}}""", Cicora, ("Idempotency-Key", "one"));
        var result = await Read(response);
        Assert.Equal(1.23m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Contains("PARTIALLY_COMPLETED", result.ToJsonString());
        Assert.Equal("one", Assert.Single(host.Requests, r => r.Path == "/v1/images/jobs").Headers["Idempotency-Key"]);
    }

    [Fact]
    public async Task Video_poll_ignores_holds_and_downloads_all_outputs_on_origin()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/videos" => Json("""{"id":"v1","status":"pending","usage":{"cost":9}}""", HttpStatusCode.Accepted),
            "/v1/videos/v1" => Json("""{"id":"v1","status":"completed","unsigned_urls":["https://untrusted.invalid/a","/b"],"usage":{"cost":0.42}}"""),
            "/v1/videos/v1/content?index=0" or "/v1/videos/v1/content?index=1" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/videos", """{"model":"cicora/video","prompt":"scene","duration":5}""", Cicora);
        var start = await Read(response);
        Assert.Null(start["providerMetadata"]?["gateway"]?["cost"]);
        using var done = await host.GetAsync("/api/videos/" + (string?)start["operation"], Cicora);
        Assert.Equal(0.42m, (decimal?)(await Read(done))["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(2, host.Requests.Count(r => r.Path.Contains("/content?")));
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Music_downloads_every_track_and_counts_one_zero_charge()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/audio/music/jobs" => Json("""{"id":"job","status":"pending"}""", HttpStatusCode.Accepted),
            "/v1/audio/music/jobs/job" => Json("""{"id":"job","status":"completed","charge":{"currency":"INR","amount":"0"},"outputs":[{"index":0,"content_url":"https://untrusted.invalid"},{"index":1}]}"""),
            "/v1/audio/music/jobs/job/content?outputIndex=0" or "/v1/audio/music/jobs/job/content?outputIndex=1" => Binary("audio/mpeg"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/chat", """{"model":"cicora/song","messages":[{"role":"user","id":"u","parts":[{"type":"text","text":"test"}]}],"providerMetadata":{"cicora":{"instrumental":true}}}""", Cicora);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("\"cost\":0", wire);
        Assert.Contains("INR", wire);
        Assert.Equal(2, host.Requests.Count(r => r.Path.Contains("/content?")));
        Assert.Single(host.Requests, r => r.Method == "POST");
    }
}
