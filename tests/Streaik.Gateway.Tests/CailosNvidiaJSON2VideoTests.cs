using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Gateway.Tests;

public sealed class CailosNvidiaJSON2VideoTests
{
    private static readonly (string, string) Cailos = ("X-Cailos-Key", "fixture-cailos");
    private static readonly (string, string) Nvidia = ("X-Nvidia-Key", "fixture-nvidia");
    private static readonly (string, string) Video = ("X-JSON2Video-Key", "fixture-video");
    private const string MoviePath = "/v2/movies";
    private const string StatusPath = MoviePath + "?project=proj%2B7&format=simple";
    private const string Created = """{"project":"proj+7","timestamp":"2026-04-01T12:00:00Z","native":[null,0,false]}""";
    private const string Completed = """{"movie":{"status":"done","url":"https://assets.example/render.webm","ended_at":"2026-04-01T12:01:00Z","native":{"values":[false,null,0]}}}""";

    [Fact]
    public async Task Model_listing_preserves_native_ids_owners_and_modalities()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/models", request.Path);
            if (request.Host == "cailos.com")
            {
                Assert.Equal("Bearer fixture-cailos", request.Headers["Authorization"]);
                return FixtureHost.Json("""{"data":[{"id":"vendor/Cailos","owned_by":"Cailos lab"}]}""");
            }

            Assert.Equal("integrate.api.nvidia.com", request.Host);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            return FixtureHost.Json("""{"data":[{"id":"nvidia/old","created":1},{"id":"nvidia/new","created":20,"owned_by":"NVIDIA Labs"},{"id":"nvidia/new","created":10},{"id":""}]}""");
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(unconfigured))["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var configured = await host.GetAsync("/v1/models", Cailos, Nvidia, Video);
        var models = (await Body(configured))["data"]!.AsArray();
        Assert.Equal("Cailos lab", (string?)Model("cailos/vendor/Cailos")["owned_by"]);
        Assert.Equal("language", (string?)Model("nvidia/nvidia/new")["type"]);
        Assert.Equal("NVIDIA Labs", (string?)Model("nvidia/nvidia/new")["owned_by"]);
        Assert.Equal(20L, (long?)Model("nvidia/nvidia/new")["created"]);
        Assert.Equal("NVIDIA", (string?)Model("nvidia/nvidia/old")["owned_by"]);
        Assert.Equal("video", (string?)Model("json2video/json2video")["type"]);
        Assert.Equal(2, host.Requests.Count);

        JsonNode Model(string id) => Assert.Single(models, model => (string?)model?["id"] == id)!;
    }

    [Theory]
    [InlineData("cailos", "/v1/chat/completions", false)]
    [InlineData("nvidia", "/v1/chat/completions", true)]
    [InlineData("cailos", "/v1/responses", true)]
    [InlineData("nvidia", "/v1/responses", false)]
    [InlineData("cailos", "/v1/messages", false)]
    [InlineData("nvidia", "/v1/messages", true)]
    [InlineData("cailos", "/api/chat", true)]
    [InlineData("nvidia", "/api/chat", true)]
    public async Task Text_providers_bridge_protocols_and_preserve_native_JSON(string provider, string route, bool stream)
    {
        var model = $"{provider}/vendor/Model";
        var options = """{"diagnostics":{"values":[null,0,false]},"native_null":null,"model":"wrong","authorization":"wrong"}""";
        var mode = stream ? "true" : "false";
        var payload = route switch
        {
            "/api/chat" => $$"""{"model":"{{model}}","messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"hello"}]}],"providerMetadata":{"{{provider}}":{{options}} } }""",
            "/v1/responses" => $$"""{"model":"{{model}}","input":"hello","stream":{{mode}},"{{provider}}":{{options}}}""",
            _ => $$"""{"model":"{{model}}","messages":[{"role":"user","content":"hello"}],"max_tokens":32,"stream":{{mode}},"{{provider}}":{{options}}}"""
        };
        await using var host = await Start(request =>
        {
            Assert.Equal(provider == "cailos" ? "cailos.com" : "integrate.api.nvidia.com", request.Host);
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal($"Bearer fixture-{provider}", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey(Video.Item1));
            Assert.Equal("vendor/Model", (string?)request.Body!["model"]);
            Assert.Equal("[null,0,false]", request.Body["diagnostics"]!["values"]!.ToJsonString());
            Assert.True(request.Body.AsObject().ContainsKey("native_null"));
            Assert.False(request.Body.AsObject().ContainsKey("authorization"));
            Assert.False(request.Body.AsObject().ContainsKey(provider));
            Assert.Equal(stream, request.Stream);
            return FixtureHost.Reply(request);
        });
        using var result = await host.PostAsync(route, payload, Cailos, Nvidia, Video);
        var wire = await GatewayTests.Success(result);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Video_supports_promptless_templates_and_passes_through_the_entire_job_lifecycle()
    {
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example") return Asset(request);
            AssertVideoAuth(request);
            switch (request.Method, request.Path)
            {
                case ("POST", MoviePath):
                    var body = request.Body!.AsObject();
                    Assert.Equal("my-template", (string?)body["template"]);
                    Assert.Equal("1080p", (string?)body["resolution"]);
                    Assert.Equal("[null,false,0]", body["variables"]!["values"]!.ToJsonString());
                    Assert.True(body.ContainsKey("provider_null"));
                    Assert.DoesNotContain("model", body.Select(pair => pair.Key));
                    Assert.DoesNotContain("project", body.Select(pair => pair.Key));
                    Assert.DoesNotContain("x-api-key", body.Select(pair => pair.Key));
                    return FixtureHost.Json(Created);
                case ("GET", StatusPath):
                    return Interlocked.Increment(ref polls) == 1
                        ? FixtureHost.Json("""{"movie":{"status":"running","native":[null,0,false]}}""")
                        : FixtureHost.Json(Completed);
                case ("DELETE", MoviePath + "?project=proj%2B7"):
                    return FixtureHost.Json("""{"retry":{"seconds":5,"reason":null}}""", HttpStatusCode.ServiceUnavailable);
                default: throw new InvalidOperationException(request.Path);
            }
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"json2video/json2video","resolution":"1080p","fps":30,"providerOptions":{"json2video":{
             "template":"my-template","resolution":"720p","variables":{"values":[null,false,0]},"provider_null":null,
             "model":"other","project":"other","x-api-key":"other"}}}
            """, Video, Cailos);
        var job = await Body(start);
        var operation = (string)job["operation"]!;
        Assert.StartsWith("json2video/", operation);
        Assert.DoesNotContain("proj+7", operation);
        Assert.Equal("fps", (string?)job["warnings"]![0]!["feature"]);
        Assert.Equal("[null,0,false]", job["providerMetadata"]!["json2video"]!["native"]!.ToJsonString());
        var statusRoute = $"/api/videos/{operation}";
        using var mismatched = await host.GetAsync(statusRoute, (Video.Item1, "another-key"));
        Assert.False(mismatched.IsSuccessStatusCode);
        using var pending = await host.GetAsync(statusRoute, Video);
        var pendingBody = await Body(pending);
        Assert.Equal("pending", (string?)pendingBody["status"]);
        Assert.Equal("[null,0,false]", pendingBody["providerMetadata"]!["json2video"]!["movie"]!["native"]!.ToJsonString());
        using var done = await host.GetAsync(statusRoute, Video);
        var result = await Body(done);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal("video/webm", (string?)result["videos"]![0]!["mediaType"]);
        Assert.Equal("json2video/json2video", (string?)result["response"]!["modelId"]);
        var metadata = result["providerMetadata"]!["json2video"]!;
        Assert.Equal("[false,null,0]", metadata["status"]!["movie"]!["native"]!["values"]!.ToJsonString());
        Assert.Equal(false, (bool?)metadata["cleanup"]!["success"]);
        Assert.Equal(503, (int?)metadata["cleanup"]!["statusCode"]);
        Assert.Equal(5, (int?)metadata["cleanup"]!["body"]!["retry"]!["seconds"]);
        Assert.Equal(new[] { "POST", "GET", "GET", "GET", "DELETE" }, host.Requests.Select(request => request.Method));
    }

    [Theory]
    [InlineData("/api/chat", """{"model":"json2video/json2video","messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"render this"}]}],"providerMetadata":{"json2video":{"diagnostic":[null,false]}}}""", "tool-output-available")]
    [InlineData("/v1/chat/completions", """{"model":"json2video/json2video","stream":true,"messages":[{"role":"user","content":"render this"}],"json2video":{"diagnostic":[null,false]}}""", "chat.completion.chunk")]
    [InlineData("/v1/responses", """{"model":"json2video/json2video","stream":true,"input":"render this","json2video":{"diagnostic":[null,false]}}""", "response.completed")]
    public async Task Video_uses_existing_streaming_chat_adapters(string route, string payload, string eventType)
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "assets.example") return Asset(request);
            AssertVideoAuth(request);
            if (request.Method == "POST")
            {
                var element = request.Body!["scenes"]![0]!["elements"]![0]!;
                Assert.Equal("render this", (string?)element["text"]);
                Assert.Equal(4, (int?)element["duration"]);
                Assert.Equal("[null,false]", request.Body["diagnostic"]!.ToJsonString());
                return FixtureHost.Json(Created);
            }
            return request.Method == "DELETE" ? FixtureHost.Json("""{"deleted":true}""") : FixtureHost.Json(Completed);
        });
        using var response = await host.PostAsync(route, payload, Video);
        var wire = await GatewayTests.Success(response);
        Assert.Contains(eventType, wire);
        Assert.Contains("generate_video", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("native", wire);
        Assert.Equal(4, host.Requests.Count);
    }

    [Fact]
    public async Task Video_validates_input_and_reports_terminal_render_errors_without_downloading()
    {
        await using var host = await Start(request =>
        {
            AssertVideoAuth(request);
            return request.Method switch
            {
                "POST" => FixtureHost.Json(Created),
                "GET" => FixtureHost.Json("""{"movie":{"status":"timeout","message":"render timed out","limit":5}}"""),
                _ => throw new InvalidOperationException(request.Method)
            };
        });
        using var missingInput = await host.PostAsync("/api/videos", """{"model":"json2video/json2video"}""", Video);
        Assert.Equal(HttpStatusCode.BadRequest, missingInput.StatusCode);
        using var unsupported = await host.PostAsync("/api/videos", """{"model":"json2video/other","prompt":"test"}""", Video);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Empty(host.Requests);

        using var start = await host.PostAsync("/api/videos", """{"model":"json2video/json2video","providerOptions":{"json2video":{"elements":[{"type":"text","text":"test"}]}}}""", Video);
        var operation = (string)(await Body(start))["operation"]!;
        using var failed = await host.GetAsync($"/api/videos/{operation}", Video);
        var result = await Body(failed);
        Assert.Equal("error", (string?)result["status"]);
        Assert.Equal("render timed out", (string?)result["error"]);
        Assert.Equal(5, (int?)result["providerMetadata"]!["json2video"]!["movie"]!["limit"]);
        Assert.Equal(2, host.Requests.Count);
    }

    private static void AssertVideoAuth(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("api.json2video.com", request.Host);
        Assert.Equal("fixture-video", request.Headers["x-api-key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey(Cailos.Item1));
    }

    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal(("GET", "/render.webm"), (request.Method, request.Path));
        Assert.False(request.Headers.ContainsKey("x-api-key"));
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey(Video.Item1));
        var content = new ByteArrayContent([1, 2, 3]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddStreaikReferences(), cailosNvidiaJSON2Video: true);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
