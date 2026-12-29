using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class SolheimTrueOpenEzoTests
{
    private static readonly (string, string) Solheim = ("x-solheim-key", "slh_fixture");
    private static readonly (string, string) Ezo = ("x-ezolabs-key", "ezo_fixture");
    private static readonly (string, string) TrueOpen = ("x-trueopen-key", "sk-tollm-fixture");
    private const string Models = "/v1/models?modality=all";
    private const string Catalog = """
        {"data":[
          {"id":"huihui-ai/huihui-qwen3.8-27b-abliterated","name":"Huihui","created":1796546778,
           "input_modalities":[{"type":"text","supported_inputs":{"max_context_length":{"value":131072,"unit":"token"}},"pricing":[{"type":"prompt","unit":"token","cost_usd":"0.00000025"},{"type":"cached_prompt","unit":"token","cost_usd":"0.000000125"}]}],
           "output_modalities":[{"type":"text","max_length":{"value":32768,"unit":"token"},"pricing":[{"type":"completion","unit":"token","cost_usd":"0.000002"}]}]},
          {"id":"onomaai/illustrious-xl-2.0","modality":"image","billing_unit":"image","unit_price_usd":"0.0025","unit_price_scale":1,"edits":false},
          {"id":"qwen/qwen3-tts-1.7b","modality":"audio_tts","billing_unit":"byte","unit_price_usd":"8.00","unit_price_scale":1000000},
          {"id":"wan-ai/wan2.2-animate-14b","modality":"video","requires_reference_video":true,"billing_unit":"second","unit_price_usd":"0.0424","unit_price_scale":1},
          {"id":"wan-ai/wan2.2-s2v-14b","modality":"video","requires_audio":true},
          {"id":"wan-ai/wan2.2-i2v-a14b","modality":"video"},{"id":"wan-ai/wan2.2-i2v-a14b-720p","modality":"video"},
          {"id":"wan-ai/wan2.2-ti2v-5b","modality":"video"},{"id":"minimax/minimax-h3","modality":"video"}]}
        """;
    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> respond, string catalog = Catalog)
        => StartAsync(request => request.Path == Models ? Json(catalog) : respond(request),
            configure: services => services.AddSolheim().AddTrueOpen().AddEZOLabs(), additionalHttpClients: ["solheim", "ezolabs", "trueopen"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    [Fact]
    public async Task Discovery_only_contacts_TrueOpen_and_keeps_model_namespaces_and_units()
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        using var response = await host.GetAsync("/v1/models", Solheim, Ezo, TrueOpen);
        var models = (await Body(response))["data"]!.AsArray();
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("llm.trueopen.ai", Models, "Bearer sk-tollm-fixture"), (sent.Host, sent.Path, sent.Headers["Authorization"]));
        var byId = models.ToDictionary(m => (string)m!["id"]!, m => m!);
        Assert.Equal(new[] { "solheim/deepseek-v4.1-flash-1017", "solheim/qwen3.8-27b", "solheim/qwen4-35b-a3b" },
            byId.Keys.Where(k => k.StartsWith("solheim/")).Order());
        Assert.Null(byId["solheim/deepseek-v4.1-flash-1017"]["pricing"]);
        var ezo = byId["ezolabs/deepseek-v4.1-flash-1017"];
        Assert.Equal(262144, (int?)ezo["context_window"]);
        Assert.Equal(131072, (int?)ezo["max_tokens"]);
        Assert.Equal(9, byId.Keys.Count(k => k.StartsWith("trueopen/")));
        var text = byId["trueopen/huihui-ai/huihui-qwen3.8-27b-abliterated"];
        Assert.Equal(131072, (int?)text["context_window"]);
        Assert.Equal(32768, (int?)text["max_tokens"]);
        Assert.Equal(.000000125m, (decimal?)text["pricing"]!["input_cache_read"]);
        Assert.Equal("speech", (string?)byId["trueopen/qwen/qwen3-tts-1.7b"]["type"]);
        Assert.Equal("image", (string?)byId["trueopen/onomaai/illustrious-xl-2.0"]["type"]);
        Assert.Equal(6, models.Count(m => (string?)m!["type"] == "video" && ((string)m["id"]!).StartsWith("trueopen/")));
    }

    [Theory]
    [InlineData("/api/chat", """{"model":"solheim/qwen4-35b-a3b","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hi"}]}]}""")]
    [InlineData("/v1/responses", """{"model":"solheim/qwen4-35b-a3b","input":"Hi","store":false}""")]
    [InlineData("/v1/messages", """{"model":"solheim/qwen4-35b-a3b","messages":[{"role":"user","content":"Hi"}],"max_tokens":32}""")]
    public async Task Solheim_uses_shared_chat_translation(string path, string body)
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync(path, body, Solheim);
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.solheim.ai", "/v1/chat/completions", "Bearer slh_fixture"), (sent.Host, sent.Path, sent.Headers["Authorization"]));
        Assert.Equal("qwen4-35b-a3b", (string?)sent.Body!["model"]);
    }

    [Theory]
    [InlineData("solheim", 4, 12)]
    [InlineData("ezolabs", 4, 12)]
    [InlineData("ezolabs", null, 12)]
    [InlineData("ezolabs", 4, 11)]
    [InlineData("ezolabs", 11, 12)]
    public async Task Identical_snapshot_does_not_share_prices(string provider, int? cached, int total)
    {
        await using var host = await Start(r =>
        {
            var usage = new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 2, ["total_tokens"] = total };
            if (cached != null) usage["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = cached.Value };
            var reply = Json($$$"""
                {"id":"c","object":"chat.completion","model":"deepseek-v4.1-flash-1017","system_fingerprint":"fp_test","created":1,
                 "choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{{{usage.ToJsonString()}}}}
                """);
            reply.Headers.Add("x-sbr-ignored", "top_k");
            return reply;
        });
        using var response = await host.PostAsync("/v1/chat/completions", $$$"""
            {"model":"{{{provider}}}/deepseek-v4.1-flash-1017","messages":[{"role":"user","content":"Hi"}]}
            """, provider == "ezolabs" ? Ezo : Solheim, ("Idempotency-Key", "once"));
        var result = await Body(response);
        Assert.Equal(total, (int?)result["usage"]!["total_tokens"]);
        Assert.Equal("fp_test", (string?)result["system_fingerprint"]);
        Assert.Equal(provider == "ezolabs" && cached == 4 && total == 12 ? .000002112m : (decimal?)null, (decimal?)result["metadata"]?["gateway"]?["cost"]);
        var sent = Assert.Single(host.Requests);
        if (provider == "ezolabs")
        {
            Assert.Equal("router.ezo.dev", sent.Host);
            Assert.Equal("once", sent.Headers["Idempotency-Key"]);
            Assert.Equal("top_k", response.Headers.GetValues("x-sbr-ignored").Single());
        }
    }

    [Fact]
    public async Task Ezo_forwards_inline_vision_and_tool_replay_without_fetching_assets()
    {
        await using var host = await Start(Reply);
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"ezolabs/deepseek-v4.1-flash-1017","response_format":{"type":"json_object"},"seed":17,"ezolabs":{"top_k":5},
             "messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]},
              {"role":"assistant","tool_calls":[{"id":"c1","type":"function","function":{"name":"check","arguments":"{}"}}]},
              {"role":"tool","tool_call_id":"c1","content":"yes"}]}
            """, Ezo);
        _ = await GatewayTests.Success(response);
        var body = Assert.Single(host.Requests).Body!;
        Assert.Equal("data:image/png;base64,AQID", (string?)body["messages"]![0]!["content"]![0]!["image_url"]!["url"]);
        Assert.Equal("c1", (string?)body["messages"]![2]!["tool_call_id"]);
        Assert.Equal("json_object", (string?)body["response_format"]!["type"]);
        Assert.Equal(5, (int?)body["top_k"]);
    }

    [Fact]
    public async Task TrueOpen_stream_uses_live_rates_ignores_keepalives_and_prices_terminal_usage_once()
    {
        await using var host = await Start(r => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
            : keep-alive

            data: {"id":"c","object":"chat.completion.chunk","created":1,"model":"huihui-ai/huihui-qwen3.8-27b-abliterated","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}

            data: {"id":"c","object":"chat.completion.chunk","created":1,"model":"huihui-ai/huihui-qwen3.8-27b-abliterated","choices":[],"usage":{"prompt_tokens":10,"prompt_tokens_details":{"cached_tokens":4},"completion_tokens":2,"total_tokens":12}}

            data: [DONE]

            """, Encoding.UTF8, "text/event-stream") }, Catalog.Replace("0.000002\"", "0.000003\""));
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"trueopen/huihui-ai/huihui-qwen3.8-27b-abliterated","stream":true,"stream_options":{"include_usage":true},
             "messages":[{"role":"user","content":"test"}],"trueopen":{"thinking_token_budget":-1},"prompt_cache_key":"prefix"}
            """, TrueOpen);
        var wire = await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/chat/completions");
        Assert.Equal(-1, (int?)sent.Body!["thinking_token_budget"]);
        Assert.Equal("prefix", (string?)sent.Body["prompt_cache_key"]);
        var tail = JsonNode.Parse(Assert.Single(wire.Split('\n'), line => line.Contains("\"cost\":"))[6..])!;
        Assert.Equal(.000008m, (decimal?)tail["metadata"]!["gateway"]!["cost"]);
        Assert.Equal(12, (int?)tail["usage"]!["total_tokens"]);
    }

    [Fact]
    public async Task Image_price_uses_returned_count_and_editing_requires_model_support()
    {
        await using var host = await Start(r => Json("""{"data":[{"b64_json":"AQID"}]}"""));
        using var response = await host.PostAsync("/api/images", """
            {"model":"trueopen/onomaai/illustrious-xl-2.0","prompt":"Mountain","size":"1024x1024","n":1,"providerOptions":{"trueopen":{"steps":20}}}
            """, TrueOpen);
        Assert.Equal(.0025m, (decimal?)(await Body(response))["providerMetadata"]!["gateway"]!["cost"]);
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/images/generations");
        Assert.Equal("b64_json", (string?)sent.Body!["response_format"]);
        Assert.Equal(20, (int?)sent.Body["steps"]);
        using var rejected = await host.PostAsync("/v1/images/edits", EditRequest, TrueOpen);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.DoesNotContain(host.Requests, r => r.Path == "/v1/images/edits");
    }

    private const string EditRequest = """
        {"model":"trueopen/onomaai/illustrious-xl-2.0","prompt":"Edit","images":[{"image_url":"data:image/png;base64,AQID"}],
         "mask":{"image_url":"data:image/png;base64,BAUG"},"trueopen":{"strength":0.6,"face_detailer":false,"loras":[]}}
        """;

    [Fact]
    public async Task Editable_model_sends_multipart_image_and_mask()
    {
        await using var host = await Start(r => Json("""{"data":[{"b64_json":"AQID"}]}"""), Catalog.Replace("\"edits\":false", "\"edits\":true"));
        using var response = await host.PostAsync("/v1/images/edits", EditRequest, TrueOpen);
        _ = await GatewayTests.Success(response);
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/images/edits");
        Assert.StartsWith("multipart/form-data", sent.ContentType);
        foreach (var field in new[] { "image.png", "mask.png", "strength", "face_detailer", "loras", "b64_json" }) Assert.Contains(field, sent.RawBody);
    }

    [Fact]
    public async Task Speech_charges_bytes_not_characters_and_does_not_split_long_text()
    {
        await using var host = await Start(r => Binary("audio/wav"));
        using var response = await host.PostAsync("/api/speech", """
            {"model":"trueopen/qwen/qwen3-tts-1.7b","text":"é🎤","voice":"nova","outputFormat":"wav","speed":1.1}
            """, TrueOpen);
        var metadata = (await Body(response))["providerMetadata"]!;
        Assert.Equal(.000048m, (decimal?)metadata["gateway"]!["cost"]);
        Assert.Equal(6, (int?)metadata["trueopen"]!["usage"]!["input_bytes"]);
        foreach (var text in new[] { new string('a', 201), string.Concat(Enumerable.Repeat("🎤", 151)) })
        {
            using var invalid = await host.PostAsync("/v1/audio/speech", $$$"""{"model":"trueopen/qwen/qwen3-tts-1.7b","input":"{{{text}}}"}""", TrueOpen);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        }
        var sent = Assert.Single(host.Requests, r => r.Path == "/v1/audio/speech");
        Assert.Equal("nova", (string?)sent.Body!["voice"]);
        Assert.Equal("wav", (string?)sent.Body["response_format"]);
        Assert.Equal(1.1, (double?)sent.Body["speed"]);
    }

    [Theory]
    [InlineData("animate", "video/mp4", "reference_video", "completed")]
    [InlineData("s2v", "audio/wav", "audio", "completed")]
    [InlineData("s2v", "audio/wav", "audio", "failed")]
    [InlineData("s2v", "audio/wav", "audio", "expired")]
    [InlineData("s2v", "audio/wav", "audio", "cancelled")]
    public async Task Video_polls_then_downloads_only_successful_jobs(string kind, string mime, string field, string terminal)
    {
        var polls = 0;
        await using var host = await Start(r => r.Path switch
        {
            "/v1/videos" => Json("""{"id":"job_1"}"""),
            "/v1/videos/job_1" when ++polls == 1 => Json("""{"status":"queued"}"""),
            "/v1/videos/job_1" => Json($$$"""{"status":"{{{terminal}}}"}"""),
            "/v1/videos/job_1/content" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var start = await host.PostAsync("/api/videos", $$$"""
            {"model":"trueopen/wan-ai/wan2.2-{{{kind}}}-14b","prompt":"Landscape","duration":5,
             "image":{"type":"file","mediaType":"image/png","data":"AQID"},
             "inputReferences":[{"type":"file","mediaType":"{{{mime}}}","data":"BAUG"}],
             "providerOptions":{"trueopen":{"loras":[{"lora_id":"fixture","weight":0.8}]}}
            }
            """, TrueOpen);
        var path = "/api/videos/" + (string?)(await Body(start))["operation"];
        var submit = Assert.Single(host.Requests, r => r.Path == "/v1/videos");
        foreach (var part in new[] { "image.png", field, "duration_seconds", "lora_id" }) Assert.Contains(part, submit.RawBody);
        using var first = await host.GetAsync(path, TrueOpen);
        Assert.Equal("pending", (string?)(await Body(first))["status"]);
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/content"));
        using var final = await host.GetAsync(path, TrueOpen);
        var result = await Body(final);
        Assert.Null(result["providerMetadata"]?["gateway"]?["cost"]);
        if (terminal == "completed")
        {
            Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
            var download = Assert.Single(host.Requests, r => r.Path.EndsWith("/content"));
            Assert.Equal("GET", download.Method);
            Assert.False(download.Headers.ContainsKey("Range"));
            Assert.Equal("Bearer sk-tollm-fixture", download.Headers["Authorization"]);
        }
        else
        {
            Assert.Equal("error", (string?)result["status"]);
            Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/content"));
        }
    }

    [Theory]
    [InlineData("qwen/qwen3-tts-1.7b", "/v1/audio/speech")]
    [InlineData("onomaai/illustrious-xl-2.0", "/v1/images/generations")]
    [InlineData("wan-ai/wan2.2-ti2v-5b", "/v1/videos")]
    public async Task Chat_uses_discovery_for_media_and_returns_executed_tools(string model, string endpoint)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/audio/speech" => Binary("audio/wav"),
            "/v1/images/generations" => Json("""{"data":[{"b64_json":"AQID"}]}"""),
            "/v1/videos" => Json("""{"id":"job_1"}"""),
            "/v1/videos/job_1" => Json("""{"status":"completed"}"""),
            "/v1/videos/job_1/content" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        var options = endpoint == "/v1/audio/speech" ? """{"voice":"echo","response_format":"wav"}""" : "{}";
        using var response = await host.PostAsync("/api/chat", $$$"""
            {"model":"trueopen/{{{model}}}","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"trueopen":{{{options}}}}}
            """, TrueOpen);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("tool-output-available", wire);
        Assert.Contains("AQID", wire);
        Assert.Single(host.Requests, r => r.Path == Models);
        var sent = Assert.Single(host.Requests, r => r.Path == endpoint);
        if (endpoint == "/v1/audio/speech")
        {
            Assert.Equal("echo", (string?)sent.Body!["voice"]);
            Assert.Equal("wav", (string?)sent.Body["response_format"]);
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"type":"url","url":"https://example.org/input.wav"}]""")]
    [InlineData("""[{"type":"file","mediaType":"video/mp4","data":"AQID"}]""")]
    public async Task Speech_video_requires_inline_audio_before_submission(string references)
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        using var response = await host.PostAsync("/api/videos", $$$"""
            {"model":"trueopen/wan-ai/wan2.2-s2v-14b","prompt":"Scene","image":{"type":"file","mediaType":"image/png","data":"AQID"},"inputReferences":{{{references}}}}
            """, TrueOpen);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.DoesNotContain(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Cancelling_a_pending_chat_video_does_not_consume_content()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/videos") return Json("""{"id":"job_1"}""");
            Assert.Equal("/v1/videos/job_1", r.Path);
            polled.TrySetResult();
            return Json("""{"status":"queued"}""");
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
        {
            Content = new StringContent("""
                {"model":"trueopen/wan-ai/wan2.2-ti2v-5b","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}]}
                """, Encoding.UTF8, "application/json")
        };
        request.Headers.Add(TrueOpen.Item1, TrueOpen.Item2);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending = host.Client.SendAsync(request, cancel.Token);
        await polled.Task.WaitAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.DoesNotContain(host.Requests, r => r.Path.EndsWith("/content"));
    }

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
}
