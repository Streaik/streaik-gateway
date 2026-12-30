using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using static Streaik.Gateway.Tests.FixtureHost;

namespace Streaik.Gateway.Tests;

public sealed class LinkeAIProtoHindsightTests
{
    private static readonly (string, string) Linke = ("X-LinkeAI-Key", "linke-fixture");
    private static readonly (string, string) Proto = ("X-Proto-Key", "team-42:proto-secret");
    private static readonly (string, string) Hindsight = ("X-Hindsight-Key", "hs-fixture");
    private const string Models = """
        {"object":"list","data":[
          {"id":"Vendor/E","group":"embedding","endpoint":"/v1/embeddings","pricing":{"input_per_million":"0.005"}},
          {"id":"D","group":"rerank","endpoint":"/v1/rerank","pricing":{"input_per_million":"0.015"}},
          {"id":"D","group":"decision","model_class":"rerank","endpoint":"/v1/systemone","pricing":{"input_per_million":"0.02"}},
          {"id":"internal","group":"chat","endpoint":"/v1/chat/completions"}]}
        """;
    private const string Gemini = """
        {"candidates":[{"content":{"role":"model","parts":[{"text":"hello","thoughtSignature":"sig-42"}]},"finishReason":"STOP"}],
         "usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":3,"totalTokenCount":15,"extra":11}}
        """;

    private sealed class Clock(bool expire) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromSeconds(3) || dueTime == TimeSpan.FromSeconds(5))
                dueTime = expire ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(1);
            else if (expire && (dueTime == TimeSpan.FromHours(2) || dueTime == TimeSpan.FromMinutes(30)))
                dueTime = TimeSpan.FromMilliseconds(10);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private static Task<FixtureHost> Start(Func<UpstreamRequest, HttpResponseMessage> upstream, bool expire = false)
        => StartAsync(upstream, configure: services => services.AddLinkeAI().AddProto().AddHindsight().AddStreaikReferences()
            .AddSingleton<TimeProvider>(new Clock(expire)), additionalHttpClients: ["linkeai", "linkeai-assets", "proto", "hindsight"], fixtureProviderSettings: false);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };

    [Fact]
    public async Task Chat_replays_Gemini_parts_and_preserves_task_and_usage_without_settlement_calls()
    {
        await using var host = await Start(r =>
        {
            if (r.Method == "GET")
            {
                Assert.Equal("/v1/skills/models/G", r.Path);
                return Json("""{"name":"G","type":"chat","api_endpoints":[{"endpoint":"/v1beta/models/{model}:generateContent"}]}""");
            }
            Assert.Equal("/v1beta/models/G:streamGenerateContent", r.Path);
            Assert.Contains("first-signature", r.Body!.ToJsonString());
            var response = Sse(JsonNode.Parse(Gemini)!.ToJsonString());
            response.Headers.Add("X-Task-Id", "linke-chat-id");
            return response;
        });
        using var response = await host.PostAsync("/api/chat", """
            {"id":"turn","model":"linkeai/G","messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"hi"}]},
             {"id":"a1","role":"assistant","parts":[{"type":"text","text":"one"},{"type":"reasoning","text":"","providerMetadata":{"linkeai":{"googleInteractionsReplay":
             {"api":"generate-content","model":"G","parts":[{"text":"one","thoughtSignature":"first-signature"}],"calls":[]}}}}]},
             {"id":"u2","role":"user","parts":[{"type":"text","text":"again"}]}]}
            """, Linke);
        var wire = await GatewayTests.Success(response);
        foreach (var expected in new[] { "sig-42", "linke-chat-id", "googleInteractionsReplay", "promptTokenCount" })
            Assert.True(wire.Contains(expected, StringComparison.Ordinal), wire);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Caller_cancellation_interrupts_pending_media_without_a_second_submission()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/skills/models/i") return Json("""{"name":"i","type":"image"}""");
            if (r.Path == "/v1/media/generate") return Json("""{"code":200,"data":{"task_id":1}}""");
            polled.TrySetResult();
            return Json("""{"task_id":1,"is_final":false}""");
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/images/generations")
            { Content = new StringContent("""{"model":"linkeai/i","prompt":"draw"}""", System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Add(Linke.Item1, Linke.Item2);
        var operation = host.Client.SendAsync(request, cts.Token);
        await polled.Task.WaitAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Proto_chat_transcription_uses_scoped_options_and_rejects_non_audio_before_upload()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/api/platform/v1/voice/team-42/asr", r.Path);
            Assert.Contains("sw", r.RawBody);
            return Json("""{"lang":"sw","transcription":{"transcription":"sauti"}}""");
        });
        using var invalid = await host.PostAsync("/api/transcriptions", """
            {"model":"proto/asr","audio":"AQID","mediaType":"application/octet-stream","providerOptions":{"proto":{"lang":"en"}}}
            """, Proto);
        Assert.False(invalid.IsSuccessStatusCode);
        using var response = await host.PostAsync("/v1/chat/completions", """
            {"model":"proto/asr","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"format":"wav","data":"AQID"}}]}],"proto":{"lang":"sw"}}
            """, Proto);
        Assert.Contains("sauti", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Discovery_respects_key_model_case_roles_and_native_voice_applicability()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" when r.Headers["Authorization"] == "Bearer hs-fixture" => Json(Models),
            "/v1/skills/models" when r.Headers["Authorization"] == "Bearer linke-fixture" => Json("""
                {"models":[{"name":"Mixed/ID","type":"chat","api_endpoints":[{"endpoint":"/v1/messages"}]},
                {"name":"audio1","type":"tts"},{"name":"hidden","type":"image","available_for_this_key":false}]}
                """),
            "/v1/skills/models" => Json("""{"models":[]}"""),
            "/v1/skills/voices" => Json("""{"voices":[{"voice_id":"voice-A","name":"A","model":"other","applicable_models":["audio1"],"status":"active","language":"fr","demo_audio":"https://media.example.com/test.mp3"}]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.GetAsync("/v1/models", Linke, Proto, Hindsight);
        var rows = (await Body(response))["data"]!.AsArray();
        var types = rows.Where(m => (string?)m?["id"] == "hindsight/D").Select(m => m!["type"]!.GetValue<string>()).Order().ToArray();
        Assert.Equal(["decision", "reranking"], types);
        Assert.Contains(rows, m => (string?)m?["id"] == "linkeai/Mixed/ID");
        Assert.Contains(rows, m => (string?)m?["id"] == "linkeai/voice-A" && m?["description"]?.ToString().Contains("audio1") == true);
        Assert.Contains(rows, m => (string?)m?["id"] == "proto/asr-async");
        Assert.DoesNotContain(rows, m => (string?)m?["id"] is "linkeai/hidden" or "hindsight/internal");
        using var other = await host.GetAsync("/v1/models", (Linke.Item1, "another-fixture"));
        Assert.DoesNotContain("linkeai/Mixed/ID", await GatewayTests.Success(other));
    }

    [Theory]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/messages")]
    [InlineData("/v1/responses")]
    public async Task Native_language_uses_advertised_endpoint_and_returns_task_id(string path)
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer linke-fixture", r.Headers["Authorization"]);
            if (r.Path == "/v1/skills/models/Mixed") return Json($$$"""{"name":"Mixed","type":"chat","api_endpoints":[{"endpoint":"{{{path}}}"}]}""");
            Assert.Equal(path, r.Path);
            if (path == "/v1/messages") Assert.Equal("2023-06-01", r.Headers["anthropic-version"]);
            var reply = Reply(r);
            reply.Headers.Add("X-Task-Id", "native-task-2");
            return reply;
        });
        using var response = await host.PostAsync(path, path == "/v1/responses" ? """{"model":"linkeai/Mixed","input":"Hi"}"""
            : """{"model":"linkeai/Mixed","max_tokens":32,"messages":[{"role":"user","content":"Hi"}]}""", Linke);
        var body = await GatewayTests.Success(response);
        Assert.Contains("native-task-2", body);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gemini_uses_path_model_and_preserves_usage_finish_and_replay(bool stream)
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/skills/models/G") return Json("""{"name":"G","type":"chat","api_endpoints":[{"format":"gemini","endpoint":"/v1beta/models/{model}:generateContent"}]}""");
            Assert.Equal("/v1beta/models/G:" + (stream ? "streamGenerateContent" : "generateContent"), r.Path);
            Assert.Equal("hi", (string?)r.Body?["contents"]?[0]?["parts"]?[0]?["text"]);
            Assert.Null(r.Body?["model"]);
            Assert.Equal("image/png", (string?)r.Body?["contents"]?[0]?["parts"]?[1]?["inline_data"]?["mime_type"]);
            Assert.Equal("application/json", (string?)r.Body?["generationConfig"]?["responseMimeType"]);
            var response = stream ? Sse(JsonNode.Parse(Gemini)!.ToJsonString()) : Json(Gemini);
            response.Headers.Add("X-Task-Id", "gemini-task");
            return response;
        });
        using var response = await host.PostAsync("/v1/chat/completions", $$$"""
            {"model":"linkeai/G","stream":{{{(stream ? "true" : "false")}}},"response_format":{"type":"json_object"},"messages":[{"role":"user","content":[
             {"type":"text","text":"hi"},{"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}}]}]}
            """, Linke);
        var body = await GatewayTests.Success(response);
        foreach (var value in new[] { "gemini-task", "STOP", "sig-42", "promptTokenCount", "hello" }) Assert.Contains(value, body);
    }

    [Fact]
    public async Task Batch_polls_only_unfinished_ids_and_delivers_all_files_without_credentials()
    {
        var polls = 0;
        await using var host = await Start(r =>
        {
            if (r.Host == "media.example.com")
            {
                Assert.False(r.Headers.ContainsKey("Authorization"));
                return Binary("image/png");
            }
            Assert.Equal("Bearer linke-fixture", r.Headers["Authorization"]);
            switch (r.Path)
            {
                case "/v1/skills/models/i": return Json("""{"name":"i","type":"image","params":[{"name":"resolution","required":true,"options":[{"value":"HD"}]}],"channel_constraints":[{"group_id":42}]}""");
                case "/v1/media/generate":
                    Assert.Equal(2, (int?)r.Body?["params"]?["n"]);
                    Assert.Null(r.Body?["notify_url"]);
                    return Json("""{"code":200,"data":{"task_id":7000000001,"task_ids":[7000000001,7000000002]}}""");
                case "/v1/skills/task-status?task_id=7000000001": return Json("""{"task_id":7000000001,"state":"success","is_final":true,"cost":2,"result_urls":["https://media.example.com/1","https://media.example.com/2"]}""");
                case "/v1/skills/task-status?task_id=7000000002": return Json(++polls == 1 ? """{"task_id":7000000002,"is_final":false,"cost":999}"""
                    : """{"task_id":7000000002,"state":"success","is_final":true,"cost":3,"result_url":"https://media.example.com/3"}""");
                default: throw new InvalidOperationException(r.Path);
            }
        });
        foreach (var invalid in new[] { "{}", "{\"resolution\":\"invalid\"}" })
        {
            using var rejected = await host.PostAsync("/v1/images/generations", $$$"""{"model":"linkeai/i","prompt":"draw","params":{{{invalid}}}}""", Linke);
            Assert.False(rejected.IsSuccessStatusCode);
        }
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"linkeai/i","prompt":"draw","n":2,"params":{"resolution":"HD"}}""", Linke);
        var body = await Body(response);
        Assert.Equal(3, body["data"]!.AsArray().Count);
        Assert.Null(body["usage"]);
        Assert.Null(body["providerMetadata"]?["gateway"]?["cost"]);
        Assert.Equal(3, (int?)body["providerMetadata"]?["linkeai"]?["tasks"]?[1]?["cost"]);
        Assert.Equal(42, (int?)body["providerMetadata"]?["linkeai"]?["channel_constraints"]?[0]?["group_id"]);
        Assert.Single(host.Requests, r => r.Path == "/v1/media/generate");
        Assert.Single(host.Requests, r => r.Path.EndsWith("=7000000001"));
    }

    [Fact]
    public async Task Linke_video_and_voice_use_live_params_and_final_assets()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/skills/models/v" => Json("""{"name":"v","type":"video","params":[{"name":"duration","options":[{"value":"5"}]}]}"""),
            "/v1/skills/models/a" => Json("""{"name":"a","type":"tts","params":[{"name":"voice_id"}]}"""),
            "/v1/media/generate" when (string?)r.Body?["params"]?["voice_id"] == "shared" => Json("""{"code":200,"data":{"task_id":1}}"""),
            "/v1/media/generate" when (string?)r.Body?["params"]?["duration"] == "5" => Json("""{"code":200,"data":{"task_id":2}}"""),
            "/v1/skills/task-status?task_id=1" => Json("""{"task_id":1,"is_final":true,"state":"success","result_url":"https://media.example.com/a.mp3"}"""),
            "/v1/skills/task-status?task_id=2" => Json("""{"task_id":2,"model":"v","is_final":true,"state":"success","result_url":"https://media.example.com/v.mp4"}"""),
            "/a.mp3" when !r.Headers.ContainsKey("Authorization") => Binary("audio/mpeg"),
            "/v.mp4" when !r.Headers.ContainsKey("Authorization") => Binary("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var speech = await host.PostAsync("/api/speech", """{"model":"linkeai/a","text":"test","voice":"shared"}""", Linke);
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        using var start = await host.PostAsync("/api/videos", """{"model":"linkeai/v","prompt":"movie","duration":5}""", Linke);
        using var done = await host.GetAsync("/api/videos/" + (string?)(await Body(start))["operation"], Linke);
        Assert.Equal("AQID", (string?)(await Body(done))["videos"]?[0]?["data"]);
    }

    [Theory]
    [InlineData("submit")]
    [InlineData("terminal")]
    [InlineData("timeout")]
    public async Task Failed_media_never_resubmits(string mode)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/skills/models/i" => Json("""{"name":"i","type":"image"}"""),
            "/v1/media/generate" => Json(mode == "submit" ? """{"code":403,"msg":"denied"}""" : """{"code":200,"data":{"task_id":1}}"""),
            _ => Json(mode == "timeout" ? """{"task_id":1,"is_final":false}""" : """{"task_id":1,"is_final":true,"state":"failed","error":"invalid image"}""")
        }, expire: mode == "timeout");
        using var response = await host.PostAsync("/v1/images/generations", """{"model":"linkeai/i","prompt":"go"}""", Linke);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(host.Requests, r => r.Method == "POST");
        if (mode == "timeout") Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        else Assert.Contains(mode == "submit" ? "denied" : "invalid image", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Proto_uses_only_configured_team_and_secret_and_returns_binary_audio()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("v3-api.proto.cx", r.Host);
            Assert.Equal("/api/platform/v1/voice/team-42/tts", r.Path);
            Assert.Equal("Bearer proto-secret", r.Headers["Authorization"]);
            Assert.Equal("fr", (string?)r.Body?["lang"]);
            Assert.Equal("female", (string?)r.Body?["gender"]);
            Assert.Equal("bonjour", (string?)r.Body?["text"]);
            Assert.Equal("mp3", (string?)r.Body?["response_format"]);
            Assert.Null(r.Body?["voice"]);
            Assert.Null(r.Body?["teamspace_id"]);
            return Binary("audio/mp3");
        });
        const string speech = """{"model":"proto/tts","text":"bonjour","language":"fr","outputFormat":"mp3","providerOptions":{"proto":{"gender":"female","teamspace_id":"other"}}}""";
        using var bad = await host.PostAsync("/api/speech", speech, (Proto.Item1, "invalid"));
        Assert.False(bad.IsSuccessStatusCode);
        using var good = await host.PostAsync("/api/speech", speech, Proto);
        var result = await Body(good);
        Assert.Contains("AQID", result.ToJsonString());
        Assert.Equal(1, (int?)result["providerMetadata"]?["proto"]?["voice_credits"]);
        Assert.Null(result["providerMetadata"]?["gateway"]?["cost"]);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("asr", "completed")]
    [InlineData("asr-async", "completed")]
    [InlineData("asr-async", "failed")]
    [InlineData("asr-async", "timeout")]
    public async Task Proto_transcription_waits_for_terminal_result_and_never_resubmits(string model, string outcome)
    {
        var polls = 0;
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer proto-secret", r.Headers["Authorization"]);
            var path = "/api/platform/v1/voice/team-42/" + model;
            if (r.Method == "GET")
            {
                Assert.Equal(path + "/job-1", r.Path);
                if (++polls == 1) return Json("""{"status":"pending","job_id":"job-1"}""");
                return Json(outcome == "failed" ? """{"status":"failed","job_id":"job-1","error":"bad recording"}"""
                    : """{"status":"completed","job_id":"job-1","transcription":"hello","audio_length":4.82,"lang":"en"}""");
            }
            Assert.Equal(path, r.Path);
            Assert.StartsWith("multipart/form-data", r.ContentType);
            Assert.Contains("audio/wav", r.RawBody);
            Assert.Contains("name=lang", r.RawBody!.Replace("\"", ""));
            Assert.DoesNotContain("callback_url", r.RawBody);
            return model == "asr" ? Json("""{"transcription":{"transcription":"hello","read_time":0.03,"audio_length":4.82},"lang":"en","file_size":3}""")
                : Json("""{"job_id":"job-1","status":"pending"}""", HttpStatusCode.Accepted);
        }, expire: outcome == "timeout");
        using var response = await host.PostAsync("/api/transcriptions", $$$$"""
            {"model":"proto/{{{{model}}}}","audio":"AQID","mediaType":"audio/wav","providerOptions":{"proto":{"lang":"en"}}}
            """, Proto);
        if (outcome == "failed") Assert.Contains("bad recording", await response.Content.ReadAsStringAsync());
        else if (outcome == "timeout") Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        else
        {
            var result = await Body(response);
            Assert.Equal("hello", (string?)result["text"]);
            Assert.Equal(4.82, (double?)result["durationInSeconds"]);
            Assert.Equal(1, (int?)result["usage"]?["voice_credits"]);
            Assert.Null(result["providerMetadata"]?["gateway"]?["cost"]);
            Assert.Equal(model == "asr" ? 0 : 2, polls);
        }
        Assert.Single(host.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Embeddings_keep_native_encoding_and_only_bill_reported_prompt_tokens()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("inference.hindsight.ai", r.Host);
            Assert.Equal("Bearer hs-fixture", r.Headers["Authorization"]);
            if (r.Path == "/v1/models") return Json(Models);
            Assert.Equal("/v1/embeddings", r.Path);
            Assert.Equal("Vendor/E", (string?)r.Body?["model"]);
            Assert.True(r.ContentLength > 0);
            if ((string?)r.Body?["encoding_format"] == "base64")
                return Json("""{"model":"Vendor/E","data":[{"index":0,"embedding":"AACAPw=="}],"usage":{"total_tokens":100,"future":9}}""");
            return Json("""{"model":"Vendor/E","data":[{"index":0,"embedding":[1.25]}],"usage":{"prompt_tokens":12,"total_tokens":100}}""");
        });
        using var response = await host.PostAsync("/api/embeddings", """{"model":"hindsight/Vendor/E","values":["text"]}""", Hindsight);
        var result = await Body(response);
        Assert.Equal(0.00000006m, (decimal?)result["providerMetadata"]?["gateway"]?["cost"]);
        using var encoded = await host.PostAsync("/v1/embeddings", """{"model":"hindsight/Vendor/E","input":"text","encoding_format":"base64"}""", Hindsight);
        var native = await Body(encoded);
        Assert.Equal("AACAPw==", (string?)native["data"]?[0]?["embedding"]);
        Assert.Equal(9, (int?)native["usage"]?["future"]);
        Assert.Null(native["usage"]?["prompt_tokens"]);
        Assert.Single(host.Requests, r => r.Path == "/v1/models");
    }

    [Theory]
    [InlineData("billed")]
    [InlineData("missing")]
    [InlineData("no-price")]
    [InlineData("unavailable")]
    public async Task Reranking_preserves_documents_and_never_bills_search_units(string mode)
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return mode switch
            {
                "unavailable" => Json("""{"detail":"billing unavailable"}""", HttpStatusCode.ServiceUnavailable),
                "no-price" => Json(Models.Replace("{\"input_per_million\":\"0.015\"}", "null")),
                _ => Json(Models)
            };
            Assert.Equal("/v1/rerank", r.Path);
            Assert.Equal("AQID", (string?)r.Body?["documents"]?[1]?["b64"]);
            Assert.True((bool?)r.Body?["prune"]);
            Assert.Equal("today", (string?)r.Body?["context"]);
            Assert.Equal(1, (int?)r.Body?["top_n"]);
            var raw = """{"id":"rank-1","results":[{"index":1,"relevance_score":0.7,"document":{"type":"image","b64":"AQID"}}],"meta":{"billed_units":{"search_units":900,"input_tokens":20}}}""";
            return Json(mode == "missing" ? raw.Replace(",\"input_tokens\":20", "") : raw);
        });
        using var response = await host.PostAsync("/api/rerank", """
            {"model":"hindsight/D","query":"q","documents":{"type":"object","values":[{"text":"A"},{"type":"image","b64":"AQID"}]},"topN":1,
             "providerOptions":{"hindsight":{"context":"today","return_documents":true,"prune":true}}}
            """, Hindsight);
        var result = await Body(response);
        Assert.Equal(0.7, (double?)result["ranking"]?[0]?["relevanceScore"]);
        Assert.Equal("AQID", (string?)result["response"]?["body"]?["results"]?[0]?["document"]?["b64"]);
        Assert.Equal(mode == "billed" ? 0.0000003m : (decimal?)null, (decimal?)result["providerMetadata"]?["gateway"]?["cost"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_decision_contracts_keep_native_answers_and_only_bill_input(bool vercel)
    {
        await using var host = await Start(r =>
        {
            if (r.Path == "/v1/models") return Json(Models);
            Assert.Equal("/v1/systemone", r.Path);
            Assert.True(r.ContentLength > 0);
            Assert.Equal("page", (string?)r.Body?["state"]);
            Assert.Equal("noul", (string?)r.Body?["questions"]?["check"]?["type"]);
            if (!vercel) return Json("""{"model":"D","answers":{"check":{"type":"noul","noul":0.9}},"usage":{"input_tokens":5,"output_tokens":999}}""");
            Assert.Equal("AQID", (string?)r.Body?["assets"]?["page"]?["data_base64"]);
            Assert.Equal("color", (string?)r.Body?["questions"]?["pick"]?["instructions"]?["field"]);
            return Json("""
                {"model":"D","answers":{"check":{"type":"noul","noul":0.9},"pick":{"type":"choice","choice":"red","probabilities":{"red":0.8,"blue":0.2},"confidence":0.6},
                "rank":{"type":"score","score":0.25,"probabilities":{"0":0.75,"1":0.25},"legend":{"0":"low","1":"high"}}},"usage":{"input_tokens":5,"output_tokens":999,"extra":true}}
                """);
        });
        using var response = await host.PostAsync(vercel ? "/api/decisions" : "/v1/decisions", vercel ? """
            {"model":"hindsight/D","state":[{"type":"text","text":"page"}],"questions":{"check":{"type":"boolean","instructions":"ok?"},
            "pick":{"type":"choice","instructions":{"field":"color"},"criteria":{"red":"red","blue":"blue"}},
            "rank":{"type":"score","instructions":"rate","criteria":["low","high"]}},"providerOptions":{"hindsight":{"assets":{"page":{"type":"image","format":"png","data_base64":"AQID"}}}}}
            """ : """{"model":"hindsight/D","input":"page","questions":[{"type":"predicate","name":"check","instructions":"ok?"}]}""", Hindsight);
        var result = await Body(response);
        var meta = result["providerMetadata"]!;
        Assert.Equal(0.0000001m, (decimal?)meta["gateway"]?["cost"]);
        Assert.Equal(999, (int?)meta["hindsight"]?["usage"]?["output_tokens"]);
        Assert.Equal(0.9, (double?)meta["hindsight"]?["answers"]?["check"]?["noul"]);
        if (vercel) Assert.Equal("high", (string?)meta["hindsight"]?["answers"]?["rank"]?["legend"]?["1"]);
    }

    [Fact]
    public async Task Hindsight_preserves_native_errors_and_rejects_unverified_inputs_without_fetching()
    {
        await using var host = await Start(_ => Json("""{"detail":"capacity busy"}""", HttpStatusCode.TooManyRequests));
        using var tokens = await host.PostAsync("/v1/embeddings", """{"model":"hindsight/E","input":[1,2]}""", Hindsight);
        using var url = await host.PostAsync("/api/rerank", """{"model":"hindsight/D","query":"q","documents":{"type":"object","values":[{"type":"image","url":"https://example.com/image.png"}]}}""", Hindsight);
        Assert.False(tokens.IsSuccessStatusCode);
        Assert.False(url.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
        using var busy = await host.PostAsync("/v1/embeddings", """{"model":"hindsight/E","input":"text"}""", Hindsight);
        Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
        Assert.Contains("capacity busy", await busy.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }
}
