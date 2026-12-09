using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class AmpersandAgentSkyPreAPITests
{
    private static readonly (string, string) Ampersand = ("X-Ampersand-Key", "ampersand-test-secret");
    private static readonly (string, string) AgentSky = ("X-AgentSky-Key", "agentsky-test-secret");
    private static readonly (string, string) PreAPI = ("X-PreAPI-Key", "preapi-test-secret");
    private const string NativeOptions = """{"future":{"values":[1,null,false]}}""";

    [Fact]
    public async Task Catalog_lists_all_three_and_keeps_the_public_catalog_unauthenticated()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("ampersand.humansand.ai", "/v1/models") => FixtureHost.Json("""{"data":[{"id":"agent-model"}]}"""),
            ("agentsky.dev", "/api/v1/agents") => FixtureHost.Json("""{"agents":[{"slug":"work","displayName":"Work"},{"slug":"hidden","archived":true}]}"""),
            ("api.preapi.net", "/v1/models") => FixtureHost.Json("""{"data":[{"slug":"example/image","output_type":"image"},{"slug":"example/audio","output_type":"audio"}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", Ampersand, AgentSky, PreAPI);
        var result = await GatewayTests.Success(response);
        Assert.Contains("ampersand/agent-model", result);
        Assert.Contains("agentsky/work", result);
        Assert.DoesNotContain("agentsky/hidden", result);
        Assert.Contains("preapi/example/image", result);
        Assert.Contains("preapi/example/audio", result);
        Assert.DoesNotContain("Authorization", host.Requests.Single(request => request.Host == "api.preapi.net").Headers.Keys);
    }

    [Theory]
    [InlineData("/v1/responses")]
    [InlineData("/v1/chat/completions")]
    [InlineData("/v1/messages")]
    [InlineData("/api/chat")]
    public async Task Ampersand_translates_existing_text_routes_and_keeps_raw_events(string route)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/agents/sessions" => NewSession(request),
            "/v1/agents/sessions/s1" => FixtureHost.Json("""{"id":"s1","status":"idle","required_actions":[],"usage":{"input_tokens":3,"output_tokens":2,"total_tokens":5},"future":{"something":[null,9]},"api_key":"ampersand-test-secret"}"""),
            "/v1/agents/sessions/s1/turns?limit=1&order=desc" => FixtureHost.Json("""{"data":[{"status":"completed"}]}"""),
            "/v1/agents/sessions/s1/items?limit=100&order=asc" => FixtureHost.Json("""{"data":[{"id":"m1","type":"message","role":"assistant","content":[{"type":"output_text","text":"Final text"}]}],"has_more":false}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = JsonNode.Parse(route switch
        {
            "/v1/responses" => """{"input":"hello"}""",
            "/v1/messages" => """{"messages":[{"role":"user","content":"hello"}],"max_tokens":32}""",
            "/api/chat" => """{"messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!;
        body["model"] = "ampersand/agent-model";
        body[route == "/api/chat" ? "providerMetadata" : "providerOptions"] = new JsonObject { ["ampersand"] = JsonNode.Parse(NativeOptions) };
        using var response = await host.PostAsync(route, body.ToJsonString(), Ampersand);
        var result = await GatewayTests.Success(response);
        Assert.Contains("Final text", result);
        Assert.Contains("something", result);
        Assert.DoesNotContain("ampersand-test-secret", result);
        if (route == "/api/chat")
        {
            Assert.Contains("data-ampersand-event", result);
            Assert.DoesNotContain("\"type\":\"text-delta\"", result.Split('\n').Single(line => line.Contains("\"delta\":\"provisional\"", StringComparison.Ordinal)
                && line.Contains("data-ampersand-event", StringComparison.Ordinal)));
            Assert.Single(result.Split('\n'), line => line.Contains("\"type\":\"text-delta\"", StringComparison.Ordinal));
        }

        static HttpResponseMessage NewSession(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("Bearer " + Ampersand.Item2, request.Headers["Authorization"]);
            Assert.Equal("agents=v1", request.Headers["OpenAI-Beta"]);
            Assert.Equal("agent-model", (string?)request.Body!["agent"]!["model"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(NativeOptions)!["future"], request.Body["future"]));
            Assert.Equal("hello", (string?)request.Body["input"]![0]!["content"]![0]!["text"]);
            return FixtureHost.Sse("""{"type":"agent.session.created","session":{"id":"s1"}}""",
                """{"type":"agent.session.turn.output_text.delta","delta":"provisional"}""",
                """{"type":"agent.session.turn.output_text.done","session_id":"s1","item_id":"m1","content_index":0,"text":"Final text"}""",
                """{"type":"agent.session.idle"}""");
        }
    }

    [Fact]
    public async Task Ampersand_replays_receipts_submits_tool_results_and_polls_without_resubmitting()
    {
        const string action = """{"type":"function_call","turn_id":"t1","call_id":"c1","name":"inventory","arguments":{"ids":[7,null]},"future":{"style":4}}""";
        var submitted = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/agents/sessions" => FixtureHost.Sse("""{"type":"agent.session.requires_action","session":{"id":"s1"}}"""),
            "/v1/agents/sessions/s1" when submitted == 0 => FixtureHost.Json($$"""{"status":"requires_action","required_actions":[{{action}}]}"""),
            "/v1/agents/sessions/s1" => FixtureHost.Json("""{"status":"idle","required_actions":[]}"""),
            "/v1/agents/sessions/s1/items?limit=1&order=desc" => FixtureHost.Json("""{"data":[{"id":"old-id"}]}"""),
            "/v1/agents/sessions/s1/turns?limit=1&order=desc" => FixtureHost.Json("""{"data":[{"status":"completed"}]}"""),
            "/v1/agents/sessions/s1/items?limit=100&order=asc&after=old-id" or "/v1/agents/sessions/s1/items?limit=100&order=asc"
                => FixtureHost.Json("""{"data":[],"has_more":false}"""),
            "/v1/agents/sessions/s1/events" when request.Method == "POST" => Submit(request),
            "/v1/agents/sessions/s1/events" => FixtureHost.Sse("""{"type":"agent.session.idle"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var first = await host.PostAsync("/v1/responses", """
            {"model":"ampersand/agent-model","input":"check inventory","tools":[{"type":"function","name":"inventory","parameters":{"type":"object"}}]}
            """, Ampersand);
        var output = JsonNode.Parse(await GatewayTests.Success(first))!["output"]!.AsArray();
        var receipt = output.Single(item => (string?)item!["type"] == "mcp_call");
        var tool = output.Single(item => (string?)item!["type"] == "function_call");
        var continuation = new JsonObject { ["model"] = "ampersand/agent-model", ["input"] = new JsonArray(receipt!.DeepClone(), new JsonObject
            { ["type"] = "function_call_output", ["call_id"] = tool!["call_id"]!.DeepClone(), ["output"] = "available" }),
            ["ampersand"] = JsonNode.Parse("""{"idempotency_key":"turn-2"}""") };
        using var next = await host.PostAsync("/v1/responses", continuation.ToJsonString(), Ampersand);
        await GatewayTests.Success(next);
        using var poll = await host.PostAsync("/v1/responses", """
            {"model":"ampersand/agent-model","ampersand":{"session_id":"s1","pollOnly":true}}
            """, Ampersand);
        await GatewayTests.Success(poll);
        Assert.Equal(1, submitted);

        HttpResponseMessage Submit(FixtureHost.UpstreamRequest request)
        {
            Interlocked.Increment(ref submitted);
            Assert.Equal("turn-2", request.Headers["Idempotency-Key"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
                {"events":[{"type":"agent.session.input.tool_result","turn_id":"t1","call_id":"c1","success":true,"output":"available"}]}
                """), request.Body));
            return FixtureHost.Json("{}", HttpStatusCode.Accepted);
        }
    }

    [Fact]
    public async Task AgentSky_reconnects_and_replays_once_with_attachments_tools_and_cleanup()
    {
        var history = 0;
        var streams = 0;
        const string message = """{"type":"agent.message","id":"m1","parts":[{"type":"text","text":"Result text"},{"type":"video","url":"https://cdn.example.com/clip.mp4","mediaType":"video/mp4","filename":"clip.mp4"}],"future":{"values":[null,7]}}""";
        const string terminal = """{"type":"turn.status_idle","id":"end","stop_reason":{"type":"done"}}""";
        await using var host = await Start(request => (request.Method, request.Path) switch
        {
            ("POST", "/api/v1/sessions") => Create(request),
            ("GET", "/api/v1/sessions/sky-1/events?limit=500") when Interlocked.Increment(ref history) == 1
                => FixtureHost.Json("""{"events":[{"type":"agent.message","text":"historical","id":"old"}],"hasMore":false}"""),
            ("GET", "/api/v1/sessions/sky-1/events?limit=500") => FixtureHost.Json($$$$"""
                {"events":[{{{{message}}}},{"type":"agent.tool_use","id":"e1","part":{"id":"tool1","name":"lookup","input":{"x":[1,null]}}},{"type":"agent.tool_result","id":"e2","part":{"id":"tool1","output":{"nested":true}}},{{{{terminal}}}}],"hasMore":false}
                """),
            ("GET", "/api/v1/sessions/sky-1/stream") when Interlocked.Increment(ref streams) == 1
                => FixtureHost.Sse("""{"type":"agent.message","text":"historical","id":"old"}""", message),
            ("GET", "/api/v1/sessions/sky-1/stream") => FixtureHost.Sse(terminal),
            ("POST", "/api/v1/sessions/sky-1/messages") => Send(request),
            ("DELETE", "/api/v1/sessions/sky-1") => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"agentsky/work","providerMetadata":{"agentsky":{"delete_session":true,"memory_mb":512,"idempotency_key":"once","metadata":{"native":[null,4]}}},"messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"review"},{"type":"file","mediaType":"video/mp4","filename":"input.mp4","url":"data:video/mp4;base64,AQID"}]}]}
            """, AgentSky);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}\nUpstream: " + string.Join('\n', host.Requests.Select(r => $"{r.Method} {r.Path}: {r.Body}")));
        Assert.Contains("data-agentsky-event", body);
        Assert.Contains("\"delta\":\"Result text\"", body);
        Assert.Single(body.Split('\n'), line => line.Contains("\"delta\":\"Result text\"", StringComparison.Ordinal));
        Assert.Contains("https://cdn.example.com/clip.mp4", body);
        Assert.Contains("\"toolCallId\":\"tool1\"", body);
        Assert.Contains("\"nested\":true", body);
        Assert.DoesNotContain("historical", body);
        Assert.Equal(2, streams);
        Assert.Single(host.Requests, request => request.Method == "DELETE");

        static HttpResponseMessage Create(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("Bearer " + AgentSky.Item2, request.Headers["Authorization"]);
            Assert.Equal("work", (string?)request.Body!["agent"]);
            Assert.Equal(512, (int?)request.Body["memoryMb"]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse("[null,4]"), request.Body["metadata"]!["native"]));
            Assert.Null(request.Body["delete_session"]);
            return FixtureHost.Json("""{"session":{"id":"sky-1","api_key":"agentsky-test-secret"}}""");
        }

        static HttpResponseMessage Send(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("once", request.Headers["Idempotency-Key"]);
            Assert.Equal("video", (string?)request.Body!["parts"]![1]!["type"]);
            Assert.Equal("input.mp4", (string?)request.Body["parts"]![1]!["filename"]);
            return new(HttpStatusCode.Accepted);
        }
    }

    [Fact]
    public async Task PreAPI_preserves_media_options_and_native_metadata_without_forwarding_credentials_to_assets()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.example.com")
            {
                Assert.DoesNotContain("Authorization", request.Headers.Keys);
                Assert.DoesNotContain(PreAPI.Item1, request.Headers.Keys);
                return Binary(request.Path.StartsWith("/picture", StringComparison.Ordinal) ? "image/png" : request.Path.StartsWith("/audio", StringComparison.Ordinal) ? "audio/wav" : "video/mp4");
            }
            Assert.Equal("/v1/generate", request.Path);
            Assert.Equal("Bearer " + PreAPI.Item2, request.Headers["Authorization"]);
            var input = request.Body!["input"]!;
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(NativeOptions)!["future"], input["future"]));
            Assert.Null(input["authorization"]);
            return (string?)request.Body["model"] switch
            {
                "image" => Image(input),
                "speech" => Speech(input),
                "video" => Video(input),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var image = await host.PostAsync("/api/images", """
            {"model":"preapi/image","prompt":"draw","n":2,"size":"512x384","seed":17,"aspectRatio":"4:3","files":[{"type":"file","mediaType":"image/png","data":"AQID"}],"providerOptions":{"preapi":{"future":{"values":[1,null,false]},"authorization":"not-auth"}}}
            """, PreAPI);
        var picture = JsonNode.Parse(await GatewayTests.Success(image))!;
        Assert.Equal("data:image/png;base64,AQID", (string?)picture["images"]![0]);
        Assert.Equal("n", (string?)picture["warnings"]![0]!["feature"]);
        Assert.NotNull(picture["providerMetadata"]!["preapi"]!["future"]);

        using var speech = await host.PostAsync("/api/speech", """
            {"model":"preapi/speech","text":"speak","voice":"v1","language":"nl","outputFormat":"wav","speed":1.2,"instructions":"soft","providerOptions":{"preapi":{"future":{"values":[1,null,false]}}}}
            """, PreAPI);
        var audio = JsonNode.Parse(await GatewayTests.Success(speech))!;
        Assert.Equal("AQID", (string?)audio["audio"]!["base64"]);
        Assert.NotNull(audio["providerMetadata"]!["preapi"]!["future"]);

        using var video = await host.PostAsync("/api/videos", """
            {"model":"preapi/video","prompt":"animate","duration":4,"aspectRatio":"9:16","providerOptions":{"preapi":{"future":{"values":[1,null,false]}}}}
            """, PreAPI);
        var started = JsonNode.Parse(await GatewayTests.Success(video))!;
        var operation = (string?)started["operation"];
        Assert.NotNull(operation);
        Assert.DoesNotContain("private-signature", started.ToJsonString());
        Assert.DoesNotContain(PreAPI.Item2, started.ToJsonString());
        Assert.NotNull(started["providerMetadata"]!["preapi"]!["future"]);
        Assert.StartsWith("preapi/", operation);
        using var status = await host.GetAsync($"/api/videos/{operation}", PreAPI);
        var completed = await GatewayTests.Success(status);
        Assert.Contains("AQID", completed);
        Assert.Contains("video/mp4", completed);
        Assert.DoesNotContain("private-signature", completed);
        using var rejected = await host.GetAsync($"/api/videos/{operation}", (PreAPI.Item1, "other-key"));
        Assert.False(rejected.IsSuccessStatusCode);
        Assert.Single(host.Requests, request => request.Path.StartsWith("/clip.mp4", StringComparison.Ordinal));

        static HttpResponseMessage Image(JsonNode input)
        {
            Assert.Equal("draw", (string?)input["prompt"]);
            Assert.Equal(512, (int?)input["width"]);
            Assert.Equal(384, (int?)input["height"]);
            Assert.Equal(17, (int?)input["seed"]);
            Assert.Equal("4:3", (string?)input["aspect_ratio"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)input["image"]);
            return FixtureHost.Json("""{"success":true,"data":{"output":{"images":[{"url":"https://cdn.example.com/picture.png"}]}},"future":{"nested":[null,4]}}""");
        }

        static HttpResponseMessage Speech(JsonNode input)
        {
            Assert.Equal("speak", (string?)input["prompt"]);
            Assert.Equal("nl", (string?)input["language"]);
            Assert.Equal("wav", (string?)input["output_format"]);
            Assert.Equal("v1", (string?)input["voice"]);
            return FixtureHost.Json("""{"data":{"output":{"audio":{"url":"https://cdn.example.com/audio.wav"}}},"future":{"nested":[null,4]}}""");
        }

        static HttpResponseMessage Video(JsonNode input)
        {
            Assert.Equal("animate", (string?)input["prompt"]);
            Assert.Equal(4, (int?)input["duration"]);
            Assert.Equal("9:16", (string?)input["aspect_ratio"]);
            return FixtureHost.Json("""{"data":{"output_url":"https://cdn.example.com/clip.mp4?sig=private-signature"},"future":{"nested":[null,4]},"api_key":"preapi-test-secret"}""");
        }
    }

    private static HttpResponseMessage Binary(string mediaType)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mediaType) } } };

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddAmpersand().AddAgentSky().AddPreAPI(),
            additionalHttpClients: ["ampersand", "agentsky", "preapi", "preapi-assets"]);
}
