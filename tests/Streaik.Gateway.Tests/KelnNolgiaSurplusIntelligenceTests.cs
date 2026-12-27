using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Keln;
using Streaik.Providers.Nolgia;
using Streaik.Providers.SurplusIntelligence;

namespace Streaik.Gateway.Tests;

public sealed class KelnNolgiaSurplusIntelligenceTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Web = "/api/chat";
    private const string Surplus = "surplusintelligence";
    private static readonly (string, string) KelnKey = ("X-Keln-Key", "fixture-keln");
    private static readonly (string, string) NolgiaKey = ("X-Nolgia-Key", "fixture-nolgia");
    private static readonly (string, string) SurplusKey = ("X-SurplusIntelligence-Key", "fixture-surplus");

    [Fact]
    public async Task Discovery_keeps_catalog_capabilities_and_provider_auth()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.keln.ai" when request.Headers["Authorization"] == "Bearer fixture-keln" => FixtureHost.Json("""
                {"data":[{"id":"System-One","output_modalities":["decisions"],"input_modalities":["text","image"],"context_length":4096}]}
                """),
            "api.surplusintelligence.ai" when !request.Headers.ContainsKey("Authorization") => FixtureHost.Json("""
                {"data":[{"id":"typesafe/jev","type":"language"},{"id":"sora-2","top_provider":{"max_completion_tokens":123},"pricing":{"prompt":"0.000012","completion":0.00003}}]}
                """),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var response = await host.GetAsync("/v1/models", KelnKey, NolgiaKey, SurplusKey);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("decision", (string?)models["keln/System-One"]!["type"]);
        Assert.Equal(4096, (int?)models["keln/System-One"]!["context_window"]);
        Assert.Equal("language", (string?)models["nolgia/agent"]!["type"]);
        Assert.Equal("decision", (string?)models[Surplus + "/typesafe/jev"]!["type"]);
        Assert.Equal("video", (string?)models[Surplus + "/sora-2"]!["type"]);
        Assert.Equal(123, (int?)models[Surplus + "/sora-2"]!["max_tokens"]);
        Assert.Equal(0.000012m, (decimal?)models[Surplus + "/sora-2"]!["pricing"]!["input"]);
    }

    [Theory]
    [InlineData("keln", Chat, false)]
    [InlineData("keln", Responses, true)]
    [InlineData("keln", Messages, true)]
    [InlineData(Surplus, Chat, true)]
    [InlineData(Surplus, Responses, false)]
    [InlineData(Surplus, Messages, false)]
    public async Task Native_text_preserves_protocol_and_extensions(string provider, string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var request = GatewayTests.Request(route, provider + "/vendor/Model", stream);
        request[provider] = JsonNode.Parse("""{"native":{"args":[false,null,9007199254740993]},"model":"ignored","stream":null,"authorization":"ignored"}""");
        using var response = await host.PostAsync(route, request.ToJsonString(), provider == "keln" ? KelnKey : SurplusKey,
            ("anthropic-version", "2024-01-01"), ("anthropic-beta", "fixture-beta"), NolgiaKey);
        var wire = await GatewayTests.Success(response);
        var upstream = Assert.Single(host.Requests, next => next.Method == "POST");
        Assert.Equal(route, upstream.Path);
        Assert.Equal("vendor/Model", (string?)upstream.Body!["model"]);
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal(9007199254740993L, (long?)upstream.Body["native"]!["args"]![2]);
        Assert.Null(upstream.Body["authorization"]);
        Assert.False(upstream.Headers.ContainsKey(NolgiaKey.Item1));
        Assert.Contains("hello", wire);
        Assert.Contains(route == Messages && stream ? "future_content" : "future_response", wire);
        if (provider == "keln" && route == Messages)
        {
            Assert.Equal("anthropic.keln.ai", upstream.Host);
            Assert.Equal("fixture-keln", upstream.Headers["x-api-key"]);
            Assert.Equal("2023-06-01", upstream.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", upstream.Headers["anthropic-beta"]);
            Assert.False(upstream.Headers.ContainsKey("Authorization"));
        }
        else
        {
            Assert.Equal($"api.{provider}.ai", upstream.Host);
            Assert.Equal(provider == "keln" ? "Bearer fixture-keln" : "Bearer fixture-surplus", upstream.Headers["Authorization"]);
        }
    }

    [Fact]
    public async Task Keln_rejects_stateful_Responses_without_calling_upstream()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(Responses, """
            {"model":"keln/chat","input":"hello","store":true}
            """, KelnKey);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("keln", Responses)]
    [InlineData(Surplus, Chat)]
    public async Task Web_text_uses_the_existing_native_bridge_and_keeps_scoped_metadata(string provider, string upstreamPath)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(Web, $$"""
            {"id":"t","model":"{{provider}}/vendor/Model","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"go"}]}],
             "providerMetadata":{"{{provider}}":{"native_extension":{"future":[true,null]} } } }
            """, provider == "keln" ? KelnKey : SurplusKey);
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(upstreamPath, sent.Path);
        Assert.True((bool?)sent.Body!["native_extension"]!["future"]![0]);
    }

    [Fact]
    public async Task Keln_maps_System_One_without_losing_typed_choices_or_raw_metadata()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/decisions", r.Path);
            Assert.Equal("evidence", (string?)r.Body!["state"]);
            Assert.Equal("choice", (string?)r.Body["questions"]!["0"]!["type"]);
            return FixtureHost.Json("""
                {"model":"system-one","answers":{"0":{"type":"choice","choice":"1","probabilities":{"0":0.1,"1":0.9}}},
                 "usage":{"input_tokens":3,"output_tokens":2},"trace":{"v":[0,null]}}
                """);
        });
        using var response = await host.PostAsync("/v1/decisions", """
            {"model":"keln/system-one","input":"evidence","questions":[{"type":"choice","name":"flag","instructions":"Flag?",
              "choices":[{"value":"true"},{"value":true}]}]}
            """, KelnKey);
        var result = await Body(response);
        Assert.Equal("flag", (string?)result["answers"]![0]!["name"]);
        Assert.True((bool?)result["answers"]![0]!["choice"]);
        Assert.Equal(5, (int?)result["usage"]!["total_tokens"]);
        Assert.Equal(0, (int?)result["providerMetadata"]!["keln"]!["trace"]!["v"]![0]);
    }

    [Fact]
    public async Task Nolgia_replays_received_session_in_a_new_turn_and_accepts_steering_receipts()
    {
        var poll = 0;
        await using var host = await Start(r =>
        {
            Assert.Equal("Bearer fixture-nolgia", r.Headers["Authorization"]);
            switch (r.Path)
            {
                case "/v1/agent/messages" when (r.Body?["session_id"] is null):
                    Assert.Equal("begin", (string?)r.Body!["content"]);
                    Assert.True((bool?)r.Body["new_session"]!["future"]![0]);
                    Assert.Null(r.Body["pollIntervalMs"]);
                    return FixtureHost.Json("""{"session_id":"session-1","agent_message_id":"message-1","api_key":"fixture-nolgia"}""");
                case "/v1/agent/messages":
                    Assert.Equal("session-1", (string?)r.Body!["session_id"]);
                    Assert.Equal("steer", (string?)r.Body["content"]);
                    Assert.True((bool?)r.Body["steering"]);
                    Assert.Null(r.Body["new_session"]);
                    return FixtureHost.Json("""{"session_id":"session-1","user_message_id":"user-2","native":17}""");
                case "/v1/agent/messages/message-1":
                    return FixtureHost.Json(++poll == 1 ? """{"status":"pending","progress":{"percent":75}}"""
                        : """{"status":"complete","content":"ready","native_trace":[true,null]}""");
                case "/v1/agent/sessions/session-1/assets":
                    return FixtureHost.Json("""{"items":[{"id":"asset-1","future":{"shape":[0]}}]}""");
                default: throw new InvalidOperationException(r.Path);
            }
        });
        using var first = await host.PostAsync(Responses, """
            {"model":"nolgia/agent","input":"begin","nolgia":{"pollIntervalMs":1,"body":{"new_session":{"future":[true,null]}}}}
            """, NolgiaKey);
        var result = await Body(first);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.DoesNotContain("fixture-nolgia", result.ToJsonString());
        Assert.Equal("asset-1", (string?)result["providerMetadata"]!["nolgia"]!["assets"]!["items"]![0]!["id"]);
        var receipt = result["output"]!.AsArray().Single(item => (string?)item!["type"] == "mcp_call");
        var followup = JsonNode.Parse("""{"model":"nolgia/agent","input":[{"role":"user","content":"steer"}],"nolgia":{"steering":true}}""")!;
        followup["input"]!.AsArray().Insert(0, receipt!.DeepClone());
        using var second = await host.PostAsync(Responses, followup.ToJsonString(), NolgiaKey);
        var steered = await Body(second);
        Assert.Equal("incomplete", (string?)steered["status"]);
        Assert.Equal(17, (int?)steered["providerMetadata"]!["nolgia"]!["submit"]!["native"]);
        Assert.Equal(5, host.Requests.Count);
    }

    [Fact]
    public async Task Nolgia_streams_native_progress_and_receipts_on_the_web_route()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/agent/messages" => FixtureHost.Json("""{"session_id":"thread","agent_message_id":"m"}"""),
            "/v1/agent/messages/m" => FixtureHost.Json("""{"status":"complete","content":"text output","trace":[9007199254740993]}"""),
            "/v1/agent/sessions/thread/assets" => FixtureHost.Json("""{"assets":[]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync(Web, """
            {"id":"test","model":"nolgia/agent","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"go"}]}]}
            """, NolgiaKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(GatewayTests.ProviderProgress(wire, "nolgia"), part => (string?)part["message"]?["content"] == "text output"
            && part["message"]?["trace"]?[0]?.ToJsonString() == "9007199254740993");
        Assert.Contains("nolgia_session", wire);
        Assert.Contains("9007199254740993", wire);
        Assert.Contains("text output", wire);
    }

    [Fact]
    public async Task Surplus_keeps_OpenAI_and_JEV_decision_shapes()
    {
        await using var host = await Start(r =>
        {
            Assert.Equal("/v1/decisions", r.Path);
            if ((string?)r.Body!["model"] == "typesafe/jev")
            {
                Assert.True((bool?)r.Body["state"]!["sample"]![0]);
                Assert.Equal("noul", (string?)r.Body["questions"]!["flag"]!["type"]);
                Assert.Equal("native", (string?)r.Body["provider_order"]![0]);
                return FixtureHost.Json("""{"model":"typesafe/jev","answers":{"flag":{"type":"noul","noul":0.75}},"usage":{"input_tokens":2},"trace":[0,null]}""");
            }
            Assert.Equal("evidence", (string?)r.Body["input"]);
            return FixtureHost.Json("""
                {"model":"gpt-6-luna","answers":[{"name":"flag","type":"predicate","probability":0.8}],
                 "usage":{"input_tokens":3,"output_tokens":1,"total_tokens":4},"trace":[0,null]}
                """);
        });
        using var v1 = await host.PostAsync("/v1/decisions", """
            {"model":"surplusintelligence/gpt-6-luna","input":"evidence","questions":[{"type":"predicate","name":"flag","instructions":"Flag?"}]}
            """, SurplusKey);
        Assert.Equal(0, (int?)(await Body(v1))["trace"]![0]);
        using var sdk = await host.PostAsync("/api/decisions", """
            {"model":"surplusintelligence/typesafe/jev","state":[{"type":"json","value":{"sample":[true,null]}}],"questions":{"flag":{"type":"boolean","instructions":"Flag?"}},
             "providerOptions":{"surplusintelligence":{"provider_order":["native"]}}}
            """, SurplusKey);
        var result = await Body(sdk);
        Assert.Equal(0.75, (double?)result["answers"]!["flag"]!["probability"]);
        Assert.Equal(0, (int?)result["providerMetadata"]![Surplus]!["trace"]![0]);
    }

    [Fact]
    public async Task Surplus_preserves_embeddings_transcripts_and_native_speech_streams()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/embeddings" => FixtureHost.Json("""
                {"object":"list","model":"embed","data":[{"object":"embedding","embedding":[0.2,0.3],"index":0}],"usage":{"prompt_tokens":2,"total_tokens":2},"trace":[5]}
                """),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"hello","duration":1,"segments":[{"text":"hello","start":0,"end":1}],"trace":[6]}"""),
            "/v1/audio/speech" => FixtureHost.Sse("""{"type":"speech.audio.delta","audio":"AQID","trace":[7]}""", """{"type":"speech.audio.done"}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var embedding = await host.PostAsync("/api/embeddings", """
            {"model":"surplusintelligence/embed","values":["hello"],"providerOptions":{"surplusintelligence":{"native":{"mode":[true]}}}}
            """, SurplusKey);
        Assert.Equal(5, (int?)(await Body(embedding))["response"]!["body"]!["trace"]![0]);
        var native = host.Requests.Single(request => request.Path == "/v1/embeddings");
        Assert.True((bool?)native.Body?["native"]?["mode"]?[0], native.Body?.ToJsonString());
        using var transcript = await host.PostAsync("/api/transcriptions", """
            {"model":"surplusintelligence/whisper","audio":"AQID","mediaType":"audio/wav"}
            """, SurplusKey);
        Assert.Equal(6, (int?)(await Body(transcript))["providerMetadata"]![Surplus]!["trace"]![0]);
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"surplusintelligence/tts","input":"hello","stream_format":"sse"}
            """, SurplusKey);
        Assert.Contains("\"trace\":[7]", await GatewayTests.Success(speech));
        Assert.Equal("sse", (string?)host.Requests.Last().Body!["stream_format"]);
    }

    [Fact]
    public async Task Surplus_returns_inline_images_and_video_from_native_routes()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/images/generations" => FixtureHost.Json("""{"created":1,"data":[{"url":"https://assets.example.com/fixture.png","seed":42}],"trace":[3]}"""),
            "/fixture.png" when !r.Headers.ContainsKey("Authorization") => Media("image/png"),
            "/v1/videos" => FixtureHost.Json("""{"id":"video-1","status":"queued","trace":[4]}"""),
            "/v1/videos/video-1" => FixtureHost.Json("""{"id":"video-1","model":"sora-2","status":"completed","trace":[5]}"""),
            "/v1/videos/video-1/content" when r.Headers["Authorization"] == "Bearer fixture-surplus" => Media("video/mp4"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var image = await host.PostAsync("/v1/images/generations", """
            {"model":"surplusintelligence/flux","prompt":"draw","surplusintelligence":{"native":{"x":true}}}
            """, SurplusKey);
        var generated = await Body(image);
        Assert.Equal("AQID", (string?)generated["data"]![0]!["b64_json"]);
        Assert.Equal(42, (int?)generated["providerMetadata"]![Surplus]!["data"]![0]!["seed"]);
        using var video = await host.PostAsync("/api/videos", """
            {"model":"surplusintelligence/sora-2","prompt":"move","duration":5,"resolution":"720x1280", "image":{"type":"url","url":"https://input.example/video-source.png"},
             "providerOptions":{"surplusintelligence":{"seconds":999,"custom":[true,0]}}}
            """, SurplusKey);
        var job = await Body(video);
        var sent = host.Requests.Single(r => r.Path == "/v1/videos");
        Assert.Equal("5", (string?)sent.Body!["seconds"]);
        Assert.Equal("720x1280", (string?)sent.Body["size"]);
        Assert.Equal("https://input.example/video-source.png", (string?)sent.Body["input_reference"]!["image_url"]);
        Assert.True((bool?)sent.Body["custom"]![0]);
        using var status = await host.GetAsync("/api/videos/" + (string?)job["operation"], SurplusKey);
        var completed = await Body(status);
        Assert.Equal("AQID", (string?)completed["videos"]![0]!["data"]);
        Assert.Equal(5, (int?)completed["providerMetadata"]![Surplus]!["trace"]![0]);
    }

    [Fact]
    public async Task Surplus_routes_a_catalog_typed_model_to_images_from_Responses()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"provider/creative","type":"image"}]}"""),
            "/v1/images/generations" => FixtureHost.Json("""{"created":1,"data":[{"b64_json":"AQID"}],"trace":[3]}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        for (var i = 0; i < 2; i++)
        {
            using var response = await host.PostAsync(Responses, """
                {"model":"surplusintelligence/provider/creative","input":"draw"}
                """, SurplusKey);
            Assert.Contains("AQID", await GatewayTests.Success(response));
        }
        Assert.Single(host.Requests, request => request.Path == "/v1/models");
        Assert.Equal(2, host.Requests.Count(request => request.Path == "/v1/images/generations"));
    }

    private static HttpResponseMessage Media(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddKeln().AddNolgia().AddSurplusIntelligence().AddStreaikReferences(),
            additionalHttpClients: ["keln", "keln-messages", "nolgia", Surplus, "surplusintelligence-assets"]);
}
