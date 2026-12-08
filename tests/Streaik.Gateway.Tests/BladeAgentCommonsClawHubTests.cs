using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.AgentCommons;
using Streaik.Providers.Blade;
using Streaik.Providers.ClawHub;

namespace Streaik.Gateway.Tests;

public sealed class BladeAgentCommonsClawHubTests
{
    private static readonly (string, string) Blade = ("X-Blade-Key", "blade-fixture-secret");
    private static readonly (string, string) Commons = ("X-AgentCommons-Key", "commons-fixture-secret");
    private static readonly (string, string) ClawHub = ("X-ClawHub-Key", "clawhub-access");
    private const string BladeHost = "api.models.blade.sh";
    private const string CommonsHost = "api.agentcommons.io";

    [Fact]
    public async Task Catalog_discovery_uses_scoped_credentials_and_maps_model_types()
    {
        await using var host = await Start(request => request.Host switch
        {
            BladeHost when request.Path == "/v1/models" => Auth(request, Blade, """
                {"data":[{"id":"vendor/chat","context_length":32768,"max_output_tokens":2048,"supported_parameters":["tools"],
                "pricing":{"prompt":"0.000001","completion":0.000002,"input_cache_read":"0.0000005"}},
                {"id":"recognize","input_modalities":["audio"],"output_modalities":["text"]},{"id":"speaker","type":"speech"},
                {"id":"video","type":"video"}]}
                """),
            CommonsHost when request.Path == "/v1/agents" => Auth(request, Commons, """
                {"data":[{"id":"agent_1","name":"Analyst","description":"Reads reports."}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Blade, Commons, ClawHub);
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(x => (string)x!["id"]!);
        Assert.Equal(32768, (int?)models["blade/vendor/chat"]!["context_window"]);
        Assert.Equal("transcription", (string?)models["blade/recognize"]!["type"]);
        Assert.Equal("speech", (string?)models["blade/speaker"]!["type"]);
        Assert.Equal("video", (string?)models["blade/video"]!["type"]);
        Assert.Equal("Analyst", (string?)models["agentcommons/agent_1"]!["name"]);
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData("/v1/chat/completions", "/v1/chat/completions")]
    [InlineData("/v1/responses", "/v1/responses")]
    [InlineData("/v1/messages", "/v1/responses")]
    [InlineData("/api/chat", "/v1/responses")]
    public async Task Blade_text_routes_use_native_protocols_and_keep_extensions(string route, string upstreamPath)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(BladeHost, request.Host);
            Assert.Equal(upstreamPath, request.Path);
            AssertBearer(request, Blade);
            Assert.Equal("vendor/chat", (string?)request.Body!["model"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[null,3,true]"), request.Body["future_request"]!["parts"]));
            Assert.Null(request.Body["blade"]);
            Assert.Null(request.Body["authorization"]);
            return FixtureHost.Reply(request);
        });
        var body = route switch
        {
            "/v1/responses" => JsonNode.Parse("""{"input":"hello"}""")!,
            "/api/chat" => JsonNode.Parse("""{"messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"hello"}]}]}""")!,
            _ => JsonNode.Parse("""{"messages":[{"role":"user","content":"hello"}]}""")!
        };
        if (route == "/v1/messages") body["max_tokens"] = 32;
        body["model"] = "blade/vendor/chat";
        var options = JsonNode.Parse("""{"model":"forged","authorization":"forged","future_request":{"parts":[null,3,true]}}""");
        if (route == "/api/chat") body["providerMetadata"] = new JsonObject { ["blade"] = options };
        else body["blade"] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), Blade, Commons);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        // Fixture responses include native top-level extensions, preserved directly or in the bridge metadata.
        if (route != "/v1/chat/completions") Assert.Contains("future_response", output);
    }

    [Fact]
    public async Task Blade_speech_transcription_and_video_preserve_media_and_native_metadata()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.example.com")
            {
                Assert.DoesNotContain("Authorization", request.Headers.Keys);
                Assert.Equal("/asset.mp4?sig=private", request.Path);
                return Binary("video/mp4");
            }
            Assert.Equal(BladeHost, request.Host);
            AssertBearer(request, Blade);
            return request.Path switch
            {
                "/v1/audio/speech" => Speech(request),
                "/v1/audio/transcriptions" => Transcript(request),
                "/v1/video/generations" => CreateVideo(request),
                "/v1/video/generations/job-1" when Interlocked.Increment(ref polls) == 1
                    => FixtureHost.Json("""{"status":"processing","progress":{"steps":[2,null]}}"""),
                "/v1/video/generations/job-1" => FixtureHost.Json("""
                    {"status":"completed","data":[{"video_url":"https://cdn.example.com/asset.mp4?sig=private"}],"future":{"frame":[2,null]}}
                    """),
                _ => throw new InvalidOperationException(request.Path)
            };
        });

        using var speech = await host.PostAsync("/api/speech", """
            {"model":"blade/speaker","text":"Read it.","providerOptions":{"blade":{"future":{"flags":[true,null]}}}}
            """, Blade);
        var audio = await Json(speech);
        Assert.Equal("AQID", (string?)audio["audio"]!["base64"]);
        Assert.Equal("audio/wav", (string?)audio["providerMetadata"]!["blade"]!["contentType"]);
        using var sse = await host.PostAsync("/v1/audio/speech", """
            {"model":"blade/speaker","input":"Read it.","stream_format":"sse","blade":{"future":{"flags":[true,null]}}}
            """, Blade);
        Assert.Contains("speech.audio.done", await GatewayTests.Success(sse));

        using var transcript = await host.PostAsync("/api/transcriptions", """
            {"model":"blade/recognize","mediaType":"audio/wav","audio":"AQID","providerOptions":{"blade":{"future":{"parts":[true,null]}}}}
            """, Blade);
        var result = await Json(transcript);
        Assert.Equal("hello", (string?)result["segments"]![0]!["text"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[false,null]"), result["providerMetadata"]!["blade"]!["future"]!["parts"]));

        using var transcriptStream = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"blade/recognize","audio":"AQID","inputAudioFormat":{"type":"wav","rate":16000},"includeRawChunks":true,
             "providerOptions":{"blade":{"future":{"parts":[true,null]}}}}
            """, Blade);
        var transcriptWire = await GatewayTests.Success(transcriptStream);
        Assert.Contains("segment_0", transcriptWire);
        Assert.Contains("inputAudioFormat.rate", transcriptWire);
        Assert.Contains("\"parts\":[false,null]", transcriptWire);

        using var form = new MultipartFormDataContent { { new StringContent("blade/recognize"), "model" }, { new StringContent("true"), "stream" } };
        var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new("audio/wav");
        form.Add(file, "file", "test.wav");
        form.Add(new StringContent("""{"future":{"parts":[true,null]}}"""), "blade");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Blade);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(native));

        using var start = await host.PostAsync("/api/videos", """
            {"model":"blade/video","prompt":"Animate","fps":24,"seed":7,"providerOptions":{"blade":{"prompt":"forged","future":{"flags":[true,null]}}}}
            """, Blade);
        var started = await Json(start);
        Assert.Equal(1, (int?)started["providerMetadata"]!["blade"]!["queued"]![0]);
        var operation = (string)started["operation"]!;
        using var pending = await host.GetAsync("/api/videos/" + operation, Blade);
        Assert.Equal(2, (int?)(await Json(pending))["providerMetadata"]!["blade"]!["progress"]!["steps"]![0]);
        using var complete = await host.GetAsync("/api/videos/" + operation, Blade);
        var video = await Json(complete);
        Assert.Equal("AQID", (string?)video["videos"]![0]!["data"]);
        Assert.Equal(2, (int?)video["providerMetadata"]!["blade"]!["future"]!["frame"]![0]);
        Assert.DoesNotContain("sig=private", video.ToJsonString());

        static HttpResponseMessage Speech(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("speaker", (string?)request.Body!["model"]);
            Assert.Equal("tara", (string?)request.Body["voice"]);
            Assert.True((bool?)request.Body["future"]!["flags"]![0]);
            Assert.Null(request.Body["stream_format"]);
            return Binary("audio/wav");
        }

        static HttpResponseMessage Transcript(FixtureHost.UpstreamRequest request)
        {
            Assert.Contains("recognize", request.RawBody);
            Assert.Contains("{\"parts\":[true,null]}", request.RawBody);
            Assert.DoesNotContain("name=stream", request.RawBody);
            return FixtureHost.Json("""{"text":"hello","language":"en","duration":1.3,"segments":[{"text":"hello","start":0,"end":1.3}],"future":{"parts":[false,null]}}""");
        }

        static HttpResponseMessage CreateVideo(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("video", (string?)request.Body!["model"]);
            Assert.Equal("Animate", (string?)request.Body["prompt"]);
            Assert.Equal(24, (int?)request.Body["fps"]);
            Assert.True((bool?)request.Body["future"]!["flags"]![0]);
            return FixtureHost.Json("""{"id":"job-1","status":"queued","queued":[1,null]}""");
        }
    }

    [Theory]
    [InlineData("/v1/responses")]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/messages")]
    public async Task AgentCommons_sync_keeps_native_options_usage_and_session_receipt(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(CommonsHost, request.Host);
            Assert.Equal("/v1/agents/run", request.Path);
            Assert.Equal("agent_1", (string?)request.Body!["agentId"]);
            Assert.Equal("hello", (string?)request.Body["messages"]![0]!["content"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[null,true]"), request.Body["future"]!["parts"]));
            Assert.Null(request.Body["authorization"]);
            return Auth(request, Commons, """
                {"data":{"sessionId":"session-1","content":"result","usage":{"inputTokens":7,"outputTokens":3},"future":{"values":[null,5]},
                "apiKey":"commons-fixture-secret"}}
                """);
        });
        var body = route == "/v1/responses" ? JsonNode.Parse("""{"input":"hello"}""")!
            : JsonNode.Parse("""{"messages":[{"role":"user","content":"hello"}]}""")!;
        if (route == "/v1/messages") body["max_tokens"] = 32;
        body["model"] = "agentcommons/agent_1";
        body["providerOptions"] = JsonNode.Parse("""{"agentcommons":{"agentId":"forged","future":{"parts":[null,true]},"authorization":"forged"}}""");
        using var response = await host.PostAsync(route, body.ToJsonString(), Commons, Blade);
        var output = await GatewayTests.Success(response);
        Assert.Contains("result", output);
        Assert.Contains("session-1", output);
        Assert.Contains("values", output);
        Assert.DoesNotContain(Commons.Item2, output);
    }

    [Fact]
    public async Task AgentCommons_stream_projects_tools_and_replays_only_the_latest_user_turn()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(CommonsHost, request.Host);
            AssertBearer(request, Commons);
            if (request.Path == "/v1/agents/run/stream")
            {
                Assert.Equal(8, (int?)request.Body!["future"]!["priority"]);
                return FixtureHost.Sse(
                    """{"data":{"type":"token","phase":"commentary","content":"Reading","native":{"opaque":[1,null]}}}""",
                    """{"data":{"type":"toolStart","toolName":"get_report","callId":"tool-1","args":{"name":"report"}}}""",
                    """{"data":{"type":"toolEnd","toolName":"get_report","callId":"tool-1","result":{"number":7}}}""",
                    """{"data":{"type":"future_event","sequence":4,"payload":[null,true]}}""",
                    """{"data":{"type":"token","content":"Found it."}}""",
                    """{"data":{"type":"final","sessionId":"session-1","content":"Found it.","usage":{"inputTokens":7,"outputTokens":3},"future":[1,null]}}""");
            }
            Assert.Equal("/v1/agents/run", request.Path);
            Assert.Equal("session-1", (string?)request.Body!["sessionId"]);
            var message = Assert.Single(request.Body["messages"]!.AsArray());
            Assert.Equal("next", (string?)message!["content"]);
            return FixtureHost.Json("""{"data":{"sessionId":"session-1","content":"next result"}}""");
        });
        using var streamed = await host.PostAsync("/api/chat", """
            {"model":"agentcommons/agent_1","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"hello"}]}],
            "providerMetadata":{"agentcommons":{"future":{"priority":8}}}}
            """, Commons);
        var wire = await GatewayTests.Success(streamed);
        Assert.Contains("Reading", wire);
        Assert.Contains("get_report", wire);
        Assert.Contains("Found it.", wire);
        Assert.Contains("tool-output-available", wire);
        Assert.Contains("future_event", wire);
        var receipt = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal))
            .Select(line => JsonNode.Parse(line[6..])!).Where(part => (string?)part["type"] == "tool-output-available")
            .Single(part => ((string)part["toolCallId"]!).StartsWith("agentcommons-session-", StringComparison.Ordinal));
        var receiptId = (string)receipt["toolCallId"]!;
        using var continued = await host.PostAsync("/v1/responses", $$$"""
            {"model":"agentcommons/agent_1","input":[{"role":"user","content":"old"},
              {"type":"mcp_call","id":"{{{receiptId}}}","name":"agentcommons_session","server_label":"agentcommons","arguments":"{}",
               "output":{"agentId":"agent_1","sessionId":"session-1"}}, {"role":"user","content":"next"}]}
            """, Commons);
        Assert.Contains("next result", await GatewayTests.Success(continued));
    }

    [Fact]
    public async Task ClawHub_reads_curated_skills_and_versions_without_sending_gateway_credentials()
    {
        await using var host = await Start(request =>
        {
            Assert.DoesNotContain("Authorization", request.Headers.Keys);
            Assert.DoesNotContain(ClawHub.Item1, request.Headers.Keys);
            if (request.Host == "assets.example.com") return Binary("application/zip");
            Assert.Equal("clawhub.ai", request.Host);
            return request.Path switch
            {
                "/api/v1/skills?limit=100&sort=trending&nonSuspiciousOnly=true" => FixtureHost.Json("""
                    {"items":[{"slug":"notes","displayName":"Daily notes","summary":"Summarize notes","createdAt":1700000000000,"tags":{"latest":"2.0.0"}},
                    {"slug":"untrusted","isSuspicious":true}]}
                    """),
                "/api/v1/skills?limit=100&sort=stars&nonSuspiciousOnly=true" => FixtureHost.Json("""{"items":[{"slug":"notes"}]}"""),
                "/api/v1/skills?limit=100&sort=downloads&nonSuspiciousOnly=true" => FixtureHost.Json("""{"items":[]}"""),
                "/api/v1/skills/notes/versions?limit=100" => FixtureHost.Json("""
                    {"items":[{"version":"2.0.0","changelog":"New version","createdAt":1700000001000}],"nextCursor":"more/2"}
                    """),
                "/api/v1/skills/notes/versions?limit=100&cursor=more%2F2" => FixtureHost.Json("""{"items":[{"version":"1.0.0","createdAt":1700000000000}]}"""),
                "/api/v1/download?slug=notes&version=2.0.0" => new(HttpStatusCode.Redirect)
                    { Headers = { Location = new Uri("https://assets.example.com/notes.zip") } },
                "/api/v1/download?slug=notes&version=1.0.0" => Binary("application/zip"),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var anonymous = await host.GetAsync("/v1/skills");
        Assert.Empty(host.Requests);
        using var catalog = await host.GetAsync("/v1/skills", ClawHub);
        var row = Assert.Single((await Json(catalog))["data"]!.AsArray(), skill => ((string)skill!["id"]!).StartsWith("clawhub/", StringComparison.Ordinal));
        Assert.Equal("clawhub/notes", (string?)row!["id"]);
        Assert.Equal("Daily notes", (string?)row["name"]);
        Assert.Equal(1700000000, (long?)row["created_at"]);
        using var versions = await host.GetAsync("/v1/skills/clawhub/notes/versions", ClawHub);
        Assert.Equal(2, (await Json(versions))["data"]!.AsArray().Count);
        using var download = await host.GetAsync("/v1/skills/clawhub/notes/content", ClawHub);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await download.Content.ReadAsByteArrayAsync());
        using var older = await host.GetAsync("/v1/skills/clawhub/notes/versions/1.0.0/content", ClawHub);
        Assert.Equal(HttpStatusCode.OK, older.StatusCode);
        var calls = host.Requests.Count;
        using var untrusted = await host.GetAsync("/v1/skills/clawhub/untrusted/content", ClawHub);
        Assert.Equal(HttpStatusCode.NotFound, untrusted.StatusCode);
        Assert.Equal(calls, host.Requests.Count);
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddBlade().AddAgentCommons().AddClawHub().AddStreaikReferences(),
            additionalHttpClients: ["blade", "blade-delivery", "agentcommons", "clawhub", "clawhub-delivery"]);

    private static void AssertBearer(FixtureHost.UpstreamRequest request, (string Header, string Key) credential)
    {
        Assert.Equal($"Bearer {credential.Key}", request.Headers["Authorization"]);
        Assert.DoesNotContain(Blade.Item1, request.Headers.Keys);
        Assert.DoesNotContain(Commons.Item1, request.Headers.Keys);
    }

    private static HttpResponseMessage Auth(FixtureHost.UpstreamRequest request, (string, string) credential, string json)
    {
        AssertBearer(request, credential);
        return FixtureHost.Json(json);
    }

    private static HttpResponseMessage Binary(string type)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(type) } } };

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
