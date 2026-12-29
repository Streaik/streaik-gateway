using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Xunit;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class TextRouterTests
{
    private static readonly (string, string) Power = ("X-Powerspring-Key", "power-secret");
    private static readonly (string, string) Hop = ("X-HopscotchLabs-Key", "hop-secret");
    private static readonly (string, string) Hack = ("X-Hackrouter-Key", "hack-secret");
    private const string Chat = "/v1/chat/completions";
    private const string HopModels = """
        {"data":[{"id":"vendor/v/model","uniblock":{"model_id":"v/model","display_name":"Multi","endpoint_families":["chat_completions","image_generations","image_edits"],"currency_code":"USD","input_rate_thousandths":150,"output_rate_thousandths":600,"context_window_tokens":128000}},
        {"id":"vendor/dual","uniblock":{"endpoint_families":["chat_completions","completions"]}},
        {"id":"vendor/legacy","uniblock":{"endpoint_families":["completions"]}},{"id":"vendor/asr","uniblock":{"endpoint_families":["audio_transcriptions","audio_translations"]}},
        {"id":"vendor/voice","uniblock":{"endpoint_families":["audio_speech"]}},{"id":"eachlabs/jev","uniblock":{"endpoint_families":["decisions"]}},
        {"id":"vendor/resp","uniblock":{"endpoint_families":["responses"]}},{"id":"vendor/gone","shutdown_date":1,"uniblock":{"endpoint_families":["messages"]}}]}
        """;
    private const string HackModels = """
        {"data":[{"id":"model","context_length":8192,"max_output_tokens":2048,"endpoints":["openai_chat","openai_responses","anthropic_messages"],
        "prices":{"input_tokens":"1.32","output_tokens":"3.96","cache_read_tokens":"0.20","cache_write_5m_tokens":"2","cache_write_1h_tokens":"3"}},
        {"id":"messages","endpoints":["anthropic_messages"]}]}
        """;

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond)
        => StartAsync(r =>
        {
            if (r.Host == "api.hackrouter.ai" && r.Path == "/v1/models")
            {
                Assert.False(r.Headers.ContainsKey("Authorization"));
                return Json(HackModels);
            }
            var key = r.Host switch
            {
                "api.powerspring.eu" => Power, "api.hopscotchlabs.ai" => Hop, "api.hackrouter.ai" => Hack,
                _ => throw new InvalidOperationException(r.Host)
            };
            Assert.Equal("Bearer " + key.Item2, r.Headers["Authorization"]);
            if (r.Path == "/v1/models") return Json(key == Hop ? HopModels : """
                {"data":[{"id":"live","status":"degraded","capabilities":{"tools":true},"pricing":{"currency":"EUR","input_per_million":"0.2","input_per_million_max":"0.5"}},{"id":"off","status":"paused"}]}
                """);
            return respond(r);
        }, configure: s => s.AddPowerspring().AddHopscotchLabs().AddHackrouter().AddStreaikReferences(),
            fixtureProviderSettings: false, additionalHttpClients: ["powerspring", "hackrouter", "hopscotchlabs", "hopscotchlabs-assets"]);

    private static HttpResponseMessage With(HttpResponseMessage response, string name = "x-hopscotch-request-id", string value = "req")
    {
        response.Headers.Add(name, value);
        return response;
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonNode.Parse(text)!;
    }

    [Fact]
    public async Task Discovery_keeps_nested_ids_types_and_native_rate_units()
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        using var response = await host.GetAsync("/v1/models", Power, Hack, Hop);
        var rows = (await Read(response))["data"]!.AsArray().OfType<JsonObject>().ToList();
        JsonObject One(string model) => Assert.Single(rows, r => (string?)r["id"] == model);
        Assert.Null(One("powerspring/live")["pricing"]);
        Assert.Contains("€0.2–0.5", (string?)One("powerspring/live")["description"]);
        Assert.DoesNotContain(rows, r => (string?)r["id"] is "powerspring/off" or "hopscotchlabs/vendor/gone");
        Assert.Equal(0.00000132m, (decimal?)One("hackrouter/model")["pricing"]?["input"]);
        Assert.Null(One("hackrouter/model")["pricing"]?["input_cache_write"]);
        var multi = rows.Where(r => (string?)r["id"] == "hopscotchlabs/vendor/v/model").ToList();
        Assert.Equal(2, multi.Count);
        Assert.Equal(0.00000015m, (decimal?)multi.First()["pricing"]?["input"]);
        Assert.Equal("translate", (string?)One("hopscotchlabs/vendor/asr")["tags"]?[0]);
        Assert.Equal("decision", (string?)One("hopscotchlabs/eachlabs/jev")["type"]);
    }

    [Fact]
    public async Task Powerspring_retains_EUR_and_scoped_options_without_overriding_routing()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("live", (string?)r.Body?["model"]);
            Assert.Equal(7, (int?)r.Body?["top_k"]);
            Assert.Null(r.Body?["providerOptions"]);
            return With(Reply(r), "x-powerspring-cost-eur", "0.000321");
        });
        using var reply = await host.PostAsync(Chat, """
            {"model":"powerspring/live","messages":[{"role":"user","content":"hi"}],"providerOptions":{"powerspring":{"model":"wrong","top_k":7,"chat_template_kwargs":{"enable_thinking":false}}}}
            """, Power);
        var body = await Read(reply);
        Assert.Equal("0.000321", (string?)body["metadata"]?["powerspring"]?["cost"]);
        Assert.Null(body["metadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hackrouter_looks_up_original_request_once_and_tolerates_unsettled_cost(bool settled)
    {
        await using var host = await Start(r => r.Path switch
        {
            Chat => With(Reply(r), "x-request-id"),
            "/v1/requests/req" => settled ? Json("""
                {"id":"req","charge":"0.004034","is_estimated":false,"usage":{"input_tokens":1,"output_tokens":2,"cache_read_tokens":3,"cache_write_5m_tokens":4,"cache_write_1h_tokens":5}}
                """) : Json("{}", HttpStatusCode.NotFound),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var reply = await host.PostAsync(Chat, """{"model":"hackrouter/model","messages":[{"role":"user","content":"hi"}]}""", Hack);
        var body = await Read(reply);
        Assert.Single(host.Requests, r => r.Path == "/v1/requests/req");
        Assert.Equal("req", (string?)body["metadata"]?["hackrouter"]?["request_id"]);
        if (settled)
        {
            Assert.Equal(15, (int?)body["usage"]?["total_tokens"]);
            Assert.Equal(0.004034m, (decimal?)body["metadata"]?["gateway"]?["cost"]);
        }
        else Assert.Null(body["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Hopscotch_chat_keeps_image_only_deltas_and_retries_early_receipt()
    {
        var reads = 0;
        await using var host = await Start(r => r.Path switch
        {
            Chat when (string?)r.Body?["model"] == "vendor/v/model" && (bool?)r.Body?["stream_options"]?["include_usage"] == true
                && (int?)r.Body?["reasoning_effort"] == 42 && (string?)r.Body?["modalities"]?[1] == "image" => With(Sse(
                """{"id":"c","model":"vendor/v/model","choices":[{"index":0,"delta":{"images":[{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]},"finish_reason":"stop"}]}""",
                """{"id":"c","choices":[],"usage":{"prompt_tokens":2,"completion_tokens":8,"total_tokens":11,"completion_tokens_details":{"image_tokens":8,"reasoning_tokens":1}}}""", "[DONE]")),
            "/v1/usage/req" when ++reads == 1 => Json("{}", HttpStatusCode.NotFound),
            "/v1/usage/req" => Json("""{"request_id":"req","charge":{"currency":"USD","amount_micros":31200},"usage":{"total_tokens":11}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var reply = await host.PostAsync("/api/chat", """
            {"model":"hopscotchlabs/vendor/v/model","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"draw"}]}],"providerMetadata":{"hopscotchlabs":{"modalities":["text","image"],"reasoning_effort":42}}}
            """, Hop);
        var output = await reply.Content.ReadAsStringAsync();
        Assert.Contains("AQID", output);
        Assert.Contains("\"cost\":0.0312", output);
        Assert.Contains("image_tokens", output);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Native_completion_prompt_arrays_and_upstream_errors_are_preserved()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/completions" when (int?)r.Body?["prompt"]?[0]?[1] == 23 => Json("""{"id":"c","model":"vendor/dual","choices":[{"index":0,"text":"result","finish_reason":"stop"}]}"""),
            Chat => Json("""{"error":{"type":"invalid_request_error","message":"A limit was reached.","code":"invalid_value","param":"top_p"}}""", HttpStatusCode.BadRequest),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var native = await host.PostAsync(Chat, """{"model":"hopscotchlabs/vendor/dual","messages":[],"prompt":[[1,23]]}""", Hop);
        Assert.Equal("result", (string?)(await Read(native))["choices"]?[0]?["message"]?["content"]);
        using var invalid = await host.PostAsync(Chat, """{"model":"hopscotchlabs/vendor/dual","messages":[{"role":"user","content":"hi"}]}""", Hop);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("A limit was reached", await invalid.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Cancelled_video_never_downloads_or_bills_a_poll()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/videos" => With(Json("""{"id":"job","model":"vendor/clip","status":"queued"}""")),
            "/v1/videos/job" => With(Json("""{"id":"job","model":"vendor/clip","status":"cancelled"}""")),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync("/api/videos", """{"model":"hopscotchlabs/vendor/clip","prompt":"wave","resolution":"1280x720"}""", Hop);
        using var status = await host.GetAsync("/api/videos/" + (string?)(await Read(start))["operation"], Hop);
        Assert.Equal("error", (string?)(await Read(status))["status"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Legacy_text_models_stream_through_chat_without_discarding_history()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/completions", r.Path);
            Assert.Equal("continue", (string?)r.Body?["prompt"]);
            Assert.Null(r.Body?["messages"]);
            return Sse("""{"id":"c","model":"vendor/legacy","choices":[{"index":0,"text":"result","finish_reason":"stop"}]}""", "[DONE]");
        });
        using var response = await host.PostAsync(Chat, """{"model":"hopscotchlabs/vendor/legacy","messages":[{"role":"user","content":"continue"}],"stream":true}""", Hop);
        Assert.Contains("\"content\":\"result\"", await response.Content.ReadAsStringAsync());
        using var invalid = await host.PostAsync(Chat, """{"model":"hopscotchlabs/vendor/legacy","messages":[{"role":"system","content":"hello"},{"role":"user","content":"continue"}]}""", Hop);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [Theory]
    [InlineData("{\"currency\":\"USD\",\"amount_micros\":0}", true)]
    [InlineData("{\"currency\":\"USD\",\"amount_micros\":null}", false)]
    [InlineData("null", false)]
    public async Task Hopscotch_zero_is_not_missing_and_profiles_skip_catalog(string charge, bool hasCost)
    {
        await using var host = await Start(r => r.Path switch
        {
            Chat => With(Sse("""{"id":"c","model":"vendor/served","choices":[{"index":0,"delta":{"content":"hi"},"finish_reason":"stop"}]}""",
                """{"id":"c","choices":[],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""", "[DONE]")),
            "/v1/usage/req" => Json("{\"request_id\":\"req\",\"charge\":" + charge + "}"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var reply = await host.PostAsync("/api/chat", """{"model":"hopscotchlabs/profile/route","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", Hop);
        var output = await reply.Content.ReadAsStringAsync();
        Assert.Contains("[DONE]", output);
        Assert.Equal(hasCost, output.Contains("\"cost\":0", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Requests, r => r.Path == "/v1/models");
        Assert.Single(host.Requests, r => r.Path == "/v1/usage/req");
    }

    [Fact]
    public async Task Messages_only_uses_native_stream_and_keeps_billing_evidence()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/messages" => With(Reply(r), "x-request-id"),
            "/v1/requests/req" => Json("""{"id":"req","charge":"0.012345","is_estimated":true,"usage":{"input_tokens":4,"output_tokens":2}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var reply = await host.PostAsync("/api/chat", """{"model":"hackrouter/messages","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hi"}]}]}""", Hack);
        var output = await reply.Content.ReadAsStringAsync();
        Assert.Contains("\"cost\":0.012345", output);
        Assert.Contains("\"is_estimated\":true", output);
        Assert.Single(host.Requests, r => r.Path == "/v1/messages");
    }

    [Fact]
    public async Task Responses_consumes_trailing_usage_comment_and_preserves_terminal()
    {
        await using var host = await Start(r => new(HttpStatusCode.OK) { Content = new StringContent("""
            data: {"type":"response.completed","sequence_number":1,"response":{"id":"resp_1","model":"vendor/resp","object":"response","status":"completed","output":[]}}

            :x-hopscotch-usage {"v":1,"reported":true,"prompt_tokens":12,"completion_tokens":8,"total_tokens":20,"cache_read_input_tokens":5}

            """, Encoding.UTF8, "text/event-stream") });
        using var reply = await host.PostAsync("/v1/responses", """{"model":"hopscotchlabs/vendor/resp","input":"test","stream":true}""", Hop);
        var output = await reply.Content.ReadAsStringAsync();
        Assert.Contains("response.completed", output);
        Assert.Contains("\"cached_tokens\":5", output);
        Assert.Contains("\"total_tokens\":20", output);
    }

    [Fact]
    public async Task Decisions_preserve_labels_and_caller_identifier()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/decisions", r.Path);
            Assert.Equal("user-1", (string?)r.Body?["safety_identifier"]);
            return Json("""
                {"model":"eachlabs/jev","answers":[{"type":"score","name":"severity","score":"high","confidence":0.9,"probabilities":[{"value":"0","label":"low","probability":0.1},{"value":"1","label":"high","probability":0.9}]}],"usage":{"input_tokens":3,"output_tokens":2,"total_tokens":5}}
                """);
        });
        using var reply = await host.PostAsync("/v1/decisions", """
            {"model":"hopscotchlabs/eachlabs/jev","safety_identifier":"user-1","input":"urgent","questions":[{"type":"score","name":"severity","instructions":"Rate","levels":[{"label":"low"},{"label":"high"}]}]}
            """, Hop);
        Assert.Equal("high", (string?)(await Read(reply))["answers"]?[0]?["score"]);
    }

    [Fact]
    public async Task Powerspring_streams_keep_cost_on_each_native_terminal()
    {
        await using var host = await Start(r => r.Path switch
        {
            Chat => Sse("""{"id":"c","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}""",
                """{"id":"c","choices":[],"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3,"cost":"0.0123"}}""", "[DONE]"),
            "/v1/responses" => Sse("""{"type":"response.incomplete","sequence_number":1,"response":{"id":"resp_1","model":"live","object":"response","status":"incomplete","output":[],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3,"cost":"0.0123"}}}"""),
            "/v1/messages" => Sse("""{"type":"message_start","message":{"id":"m","model":"live","type":"message","role":"assistant","content":[],"usage":{"input_tokens":2,"output_tokens":0}}}""",
                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1,"cost":"0.0123"}}""", """{"type":"message_stop"}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        foreach (var path in new[] { Chat, "/v1/responses", "/v1/messages" })
        {
            var input = path == "/v1/responses" ? "\"input\":\"hi\"" : "\"max_tokens\":4,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]";
            using var reply = await host.PostAsync(path, "{\"model\":\"powerspring/live\",\"stream\":true," + input + "}", Power);
            var stream = await reply.Content.ReadAsStringAsync();
            Assert.Contains("\"cost\":\"0.0123\"", stream);
            Assert.DoesNotContain("\"gateway\":{\"cost\"", stream);
        }
    }

    [Fact]
    public async Task Multipart_edit_and_video_reference_are_uploaded_without_fetching_urls()
    {
        await using var host = await Start(r =>
        {
            Assert.StartsWith("multipart/form-data", r.ContentType);
            Assert.DoesNotContain("hopscotchlabs/", r.RawBody);
            if (r.Path == "/v1/images/edits")
            {
                Assert.Contains("vendor/v/model", r.RawBody);
                Assert.Contains("door.png", r.RawBody);
                return Json("""{"created":1,"data":[{"b64_json":"AQID"}]}""");
            }
            Assert.Equal("/v1/videos", r.Path);
            Assert.Contains("input_reference", r.RawBody);
            Assert.Contains("last_frame", r.RawBody);
            Assert.Contains("asset://final", r.RawBody);
            return Json("""{"model":"vendor/clip","id":"job","status":"queued"}""");
        });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("hopscotchlabs/vendor/v/model"), "model");
        form.Add(new StringContent("blue door"), "prompt");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image", "door.png");
        using var edit = await host.PostFormAsync("/v1/images/edits", form, Hop);
        Assert.Equal("AQID", (string?)(await Read(edit))["data"]?[0]?["b64_json"]);
        using var video = await host.PostAsync("/api/videos", """
            {"model":"hopscotchlabs/vendor/clip","resolution":"1280x720","image":{"type":"file","mediaType":"image/png","data":"AQID"},"providerOptions":{"hopscotchlabs":{"last_frame":"asset://final"}}}
            """, Hop);
        Assert.NotNull((await Read(video))["operation"]);
    }

    [Fact]
    public async Task Translation_speech_image_and_video_use_native_paths()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/audio/translations" when r.RawBody!.Contains("vendor/asr") && !r.RawBody.Contains("/translate") => Json("""{"text":"hello"}"""),
            "/v1/audio/speech" when (string?)r.Body?["voice"] == "Aoede" => Bytes("audio/mpeg"),
            "/v1/images/generations" => Json("""{"created":1,"data":[{"b64_json":"AQID"}],"usage":{"prompt_tokens":1,"completion_tokens":2,"total_tokens":3,"output_tokens_details":{"image_tokens":2}}}"""),
            "/v1/videos" when (bool?)r.Body?["generate_audio"] == false => Json("""{"model":"vendor/clip","id":"job","status":"queued"}"""),
            "/v1/videos/job" => Json("""{"model":"vendor/clip","id":"job","status":"succeeded","seconds":"4"}"""),
            "/v1/videos/job/content" => Bytes("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("hopscotchlabs/vendor/asr/translate"), "model");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "clip.wav");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Hop);
        Assert.Equal("hello", (string?)(await Read(transcript))["text"]);
        using var audio = await host.PostAsync("/v1/audio/speech", """{"model":"hopscotchlabs/vendor/voice","input":"hello","voice":"Aoede"}""", Hop);
        Assert.Equal("audio/mpeg", audio.Content.Headers.ContentType?.MediaType);
        using var image = await host.PostAsync("/v1/images/generations", """{"model":"hopscotchlabs/vendor/v/model","prompt":"draw"}""", Hop);
        Assert.Equal(2, (int?)(await Read(image))["usage"]?["output_tokens_details"]?["image_tokens"]);
        using var start = await host.PostAsync("/api/videos", """{"model":"hopscotchlabs/vendor/clip","prompt":"wave","resolution":"1280x720","generateAudio":false}""", Hop);
        using var completed = await host.GetAsync("/api/videos/" + (string?)(await Read(start))["operation"], Hop);
        Assert.Equal("AQID", (string?)(await Read(completed))["videos"]?[0]?["data"]);

        static HttpResponseMessage Bytes(string type) => new(HttpStatusCode.OK)
            { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(type) } } };
    }
}
