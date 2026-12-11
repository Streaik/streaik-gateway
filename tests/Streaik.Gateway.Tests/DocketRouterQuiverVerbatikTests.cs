using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public class DocketRouterQuiverVerbatikTests
{
    private static readonly (string, string) Docket = ("x-docketrouter-key", "fixture-docket-key");
    private static readonly (string, string) Quiver = ("x-quiverai-key", "fixture-quiver-key");
    private static readonly (string, string) Verbatik = ("x-verbatik-key", "fixture-verbatik-key");
    private const string Chat = "/v1/chat/completions";
    private const string Generate = "/v1/images/generations";
    private const string Edit = "/v1/images/edits";
    private const string Speech = "/v1/audio/speech";
    private const string Svg = "<svg xmlns='http://www.w3.org/2000/svg'/>";
    private static readonly string SvgBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Svg));

    [Fact]
    public async Task ModelsListOnlyCallableDocketModelsAlongsideQuiverImagesAndVerbatikVoices()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("docketrouter.ai", "/api/v1/models") => Unauthenticated(request, FixtureHost.Json("""
                {"data":[{"id":"lab/chat","max_tokens":10000,"pricing":{"input":"1.125e-7","output":2.5e-7}},
                         {"id":"lab/browse"},{"id":"lab/hidden","callable":false}],
                 "callable_models":["lab/chat","lab/hidden"]}
                """)),
            ("api.quiver.ai", "/v1/models") => Authenticated(request, Quiver, FixtureHost.Json("""
                {"data":[{"id":"arrow-preview","name":"Arrow Preview","description":"Vector model"}]}
                """)),
            ("app.verbatik.com", "/api/v1/voices/catalog?model=verbatik%2Fspeech-lite") => Authenticated(request, Verbatik, FixtureHost.Json("""
                {"data":[{"id":"atlas","label":"Atlas","language_code":"en","gender":"male"},{"id":"atlas"}]}
                """)),
            _ => throw new InvalidOperationException(request.Path)
        });

        using var response = await host.GetAsync("/v1/models", Docket, Quiver, Verbatik);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        var chat = models["docketrouter/lab/chat"]!;
        Assert.Equal(8192, (int?)chat["max_tokens"]);
        Assert.Equal(0.0000001125m, chat["pricing"]!["input"]!.GetValue<decimal>());
        Assert.Equal(0.00000025m, chat["pricing"]!["output"]!.GetValue<decimal>());
        Assert.DoesNotContain("docketrouter/lab/browse", models.Keys);
        Assert.DoesNotContain("docketrouter/lab/hidden", models.Keys);
        Assert.Equal("image", (string?)models["quiverai/arrow-preview"]!["type"]);
        Assert.Equal("speech", (string?)models["verbatik/text-to-music"]!["type"]);
        Assert.Contains("Atlas", (string?)models["verbatik/tts/atlas"]!["name"]);
    }

    [Fact]
    public async Task InvalidDocketPriceDoesNotBlockOtherProviderModels()
    {
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            ("docketrouter.ai", "/api/v1/models") => Unauthenticated(request, FixtureHost.Json("""
                {"data":[{"id":"lab/chat","callable":true,"pricing":{"input":"not-a-price","output":0}}]}
                """)),
            ("api.quiver.ai", "/v1/models") => Authenticated(request, Quiver, FixtureHost.Json("""
                {"data":[{"id":"arrow-preview","name":"Arrow Preview"}]}
                """)),
            _ => throw new InvalidOperationException(request.Path)
        });

        using var response = await host.GetAsync("/v1/models", Docket, Quiver);
        var ids = (await Body(response))["data"]!.AsArray().Select(row => (string?)row!["id"]).ToArray();
        Assert.Single(host.Requests, request => request.Host == "docketrouter.ai");
        Assert.DoesNotContain("docketrouter/lab/chat", ids);
        Assert.Contains("quiverai/arrow-preview", ids);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData("/v1/responses")]
    [InlineData("/v1/messages")]
    public async Task DocketRouterNormalizesRequestsAndPreservesNativeMetadata(string route)
    {
        await using var host = await Start(request => Authenticated(request, Docket, FixtureHost.Json("""
            {"id":"chat_docket","object":"chat.completion","created":1700000001,"model":"lab/chat",
             "choices":[{"index":0,"message":{"role":"assistant","content":"fixture reply"},"finish_reason":"stop"}],
             "docketrouter":{"routing":{"selected":"lab/chat"}},"usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5,"billable":0.012}}
            """)));
        const string model = "docketrouter/lab/chat";
        var input = route == Chat ? JsonNode.Parse("""
            {"model":"docketrouter/lab/chat","messages":[{"role":"developer","content":"be brief"},
             {"role":"user","content":[{"type":"text","text":"one "},{"type":"text","text":"two"}]}],
             "max_completion_tokens":64,"store":false,"docketrouter":{"priority":{"tier":2},"stream":true,"model":"other"}}
            """)!.AsObject() : GatewayTests.Request(route, model, false);
        using var response = await host.PostAsync(route, input.ToJsonString(), Docket);
        var result = await GatewayTests.Success(response);
        Assert.Contains("fixture reply", result);
        Assert.Contains("selected", result);
        Assert.Contains("billable", result);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("docketrouter.ai", upstream.Host);
        Assert.Equal("/api/v1/chat/completions", upstream.Path);
        Assert.Equal("lab/chat", (string?)upstream.Body!["model"]);
        Assert.False((bool?)upstream.Body["stream"]);
        if (route == Chat)
        {
            Assert.Equal("system", (string?)upstream.Body["messages"]![0]!["role"]);
            Assert.Equal("one two", (string?)upstream.Body["messages"]![1]!["content"]);
            Assert.Equal(64, (int?)upstream.Body["max_tokens"]);
            Assert.Equal(2, (int?)upstream.Body["priority"]!["tier"]);
            Assert.Null(upstream.Body["store"]);
            Assert.Null(upstream.Body["max_completion_tokens"]);
        }
    }

    [Fact]
    public async Task DocketRouterStreamsSplitRoutingAndUsageAndRejectsNonTextBeforeCallingUpstream()
    {
        await using var host = await Start(request => Authenticated(request, Docket, FixtureHost.Sse(
            """{"id":"chat_docket","object":"chat.completion.chunk","created":1,"model":"lab/chat","choices":[{"index":0,"delta":{"content":"hello"}}],"docketrouter":{"candidate":"lab/chat"}}""",
            """{"id":"chat_docket","object":"chat.completion.chunk","created":1,"model":"lab/chat","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"docketrouter":{"region":"eu"},"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3,"billable":0.012}}""",
            "[DONE]")));
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "docketrouter/lab/chat", true).ToJsonString(), Docket);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("hello", stream);
        Assert.Contains("\"candidate\":\"lab/chat\",\"region\":\"eu\"", stream);
        Assert.Contains("\"billable\":0.012", stream);
        Assert.True(Assert.Single(host.Requests).Stream);

        using var rejected = await host.PostAsync(Chat, """
            {"model":"docketrouter/lab/chat","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"https://example.com/asset.png"}}]}]}
            """, Docket);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task QuiverGeneratesAndVectorizesSvgAcrossImageSurfaces()
    {
        await using var host = await Start(request => Authenticated(request, Quiver, FixtureHost.Json($$$"""
            {"created":1700000001,"data":[{"svg":"{{{Svg}}}"}],"usage":{"input_tokens":8,"output_tokens":13,"total_tokens":21},
             "native":{"trace":"quiver-fixture"}}
            """)));
        using var generation = await host.PostAsync(Generate, """
            {"model":"quiverai/arrow-preview","prompt":"draw an owl","size":"640x480",
             "quiverai":{"instructions":"use curves","vendor_setting":{"enabled":true},"model":"other","stream":true}}
            """, Quiver);
        var result = await Body(generation);
        Assert.Equal(SvgBase64, (string?)result["data"]![0]!["b64_json"]);
        Assert.Equal("svg", (string?)result["output_format"]);
        Assert.Equal(21, (int?)result["usage"]!["total_tokens"]);

        using var vectorization = await host.PostAsync("/api/images", """
            {"model":"quiverai/arrow-preview","files":[{"type":"file","data":"aW1hZ2U=","mediaType":"image/png"}],
             "providerOptions":{"quiverai":{"auto_crop":true,"target_size":{"width":32,"height":16}}}}
            """, Quiver);
        var vector = await Body(vectorization);
        Assert.Equal("data:image/svg+xml;base64," + SvgBase64, (string?)vector["images"]![0]);
        Assert.Equal("quiver-fixture", (string?)vector["providerMetadata"]!["quiverai"]!["native"]!["trace"]);

        var upstream = host.Requests.ToArray();
        Assert.Equal("/v1/svgs/generations", upstream[0].Path);
        Assert.Equal("arrow-preview", (string?)upstream[0].Body!["model"]);
        Assert.False((bool?)upstream[0].Body!["stream"]);
        Assert.Equal(640, (int?)upstream[0].Body!["attributes"]!["viewBox"]!["width"]);
        Assert.True((bool?)upstream[0].Body!["vendor_setting"]!["enabled"]);
        Assert.Equal("/v1/svgs/vectorizations", upstream[1].Path);
        Assert.Equal("aW1hZ2U=", (string?)upstream[1].Body!["image"]!["base64"]);
        Assert.True((bool?)upstream[1].Body!["auto_crop"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task QuiverTurnsNativeDraftAndContentFramesIntoImageEvents(bool edit, bool vectorize)
    {
        await using var host = await Start(request => Authenticated(request, Quiver, new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("event: generating\ndata: {\"message\":\"working\"}\n\n"
                + $"event: draft\ndata: {{\"data\":{{\"svg\":\"{Svg}\"}},\"index\":2}}\n\n"
                + $"event: content\ndata: {{\"svg\":\"{Svg}\",\"usage\":{{\"total_tokens\":21}}}}\n\n"
                + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
        }));
        var payload = (edit, vectorize) switch
        {
            (true, true) => """
                {"model":"quiverai/arrow-preview","prompt":"vectorize","images":[{"image_url":"data:image/png;base64,aW1hZ2U="}],
                 "stream":true,"quiverai":{"operation":"vectorize"}}
                """,
            (true, false) => """
                {"model":"quiverai/arrow-preview","prompt":"add a border","images":[{"image_url":"data:image/png;base64,aW1hZ2U="}],"stream":true}
                """,
            _ => """
                {"model":"quiverai/arrow-preview","prompt":"draw an owl","stream":true}
                """
        };
        using var response = await host.PostAsync(edit ? Edit : Generate, payload, Quiver);
        var stream = await GatewayTests.Success(response);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(vectorize ? "/v1/svgs/vectorizations" : "/v1/svgs/generations", upstream.Path);
        Assert.True(upstream.Stream);
        Assert.True((bool?)upstream.Body!["stream"]);
        if (vectorize)
        {
            Assert.Equal("aW1hZ2U=", (string?)upstream.Body["image"]!["base64"]);
            Assert.Null(upstream.Body["references"]);
        }
        else if (edit)
        {
            Assert.Equal("add a border", (string?)upstream.Body["prompt"]);
            Assert.Equal("aW1hZ2U=", (string?)Assert.Single(upstream.Body["references"]!.AsArray())!["base64"]);
            Assert.Null(upstream.Body["image"]);
        }

        var kind = edit ? "image_edit" : "image_generation";
        Assert.Contains($"event: {kind}.partial_image", stream);
        Assert.Contains("\"partial_image_index\":2", stream);
        Assert.Contains($"event: {kind}.completed", stream);
        Assert.Contains("\"output_format\":\"svg\"", stream);
        Assert.Contains("\"total_tokens\":21", stream);
        Assert.DoesNotContain("working", stream);
    }

    [Fact]
    public async Task VerbatikKeepsSpeechSettingsAndNativeMetadataWithoutForwardingCredentialsToAssets()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/speech" => Authenticated(request, Verbatik, FixtureHost.Json("""
                {"id":"speech-1","status":"completed","outputs":[{"url":"https://audio.example.com/voice.ogg","media_type":"audio/ogg"}],
                 "billing":{"characters":5},"diagnostics":{"worker":"fixture"}}
                """)),
            "/voice.ogg" => Unauthenticated(request, new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) }),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/speech", """
            {"model":"verbatik/tts/atlas","text":"hello","voice":"ignored","speed":1.25,"outputFormat":"mp3",
             "providerOptions":{"verbatik":{"settings":{"speed":0.7,"prosody":{"pause":25}},"volume":2,"delivery":"other","native_option":[3]}}}
            """, Verbatik);
        var speech = await Body(response);
        Assert.Equal("AQID", (string?)speech["audio"]!["base64"]);
        Assert.Equal("audio/ogg", (string?)speech["audio"]!["mediaType"]);
        Assert.Equal("opus", (string?)speech["audio"]!["format"]);
        Assert.Equal("fixture", (string?)speech["providerMetadata"]!["verbatik"]!["diagnostics"]!["worker"]);
        var request = Assert.Single(host.Requests, item => item.Method == "POST");
        Assert.Equal("verbatik/speech-lite", (string?)request.Body!["model"]);
        Assert.Equal("signed_url", (string?)request.Body["delivery"]);
        Assert.Equal("atlas", (string?)request.Body["blocks"]![0]!["voice"]);
        Assert.Equal(1.25, (double?)request.Body["settings"]!["speed"]);
        Assert.Equal(25, (int?)request.Body["settings"]!["prosody"]!["pause"]);
        Assert.Equal(2, (int?)request.Body["settings"]!["volume"]);
        Assert.Equal(3, (int?)request.Body["native_option"]![0]);
    }

    [Fact]
    public async Task VerbatikPollsMusicJobsAndReportsProviderFailureWithoutDownloading()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/generations" when (string?)request.Body!["prompt"] == "fail" => Authenticated(request, Verbatik,
                FixtureHost.Json("""{"status":"failed","error":"fixture failure"}""")),
            "/api/v1/generations" => Authenticated(request, Verbatik, FixtureHost.Json("""{"id":"gen 1","status":"queued"}""")),
            "/api/v1/generations/gen%201" => Authenticated(request, Verbatik, FixtureHost.Json("""
                {"status":"completed","outputs":[{"url":"https://audio.example.com/music.mp3"}],"native":{"units":1}}
                """)),
            "/music.mp3" => Unauthenticated(request, new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([4, 5, 6]) }),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Speech, """
            {"model":"verbatik/text-to-music","input":"ambient synth","instructions":"a short lyric",
             "verbatik":{"parameters":{"style":["synthwave"],"lyrics":"fallback"},"mode":"video"}}
            """, Verbatik);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/mpeg", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(new byte[] { 4, 5, 6 }, await response.Content.ReadAsByteArrayAsync());
        var request = Assert.Single(host.Requests, item => item.Method == "POST");
        Assert.Equal("fal-ai/minimax-music/v2", (string?)request.Body!["model"]);
        Assert.Equal("audio", (string?)request.Body["mode"]);
        Assert.Equal("a short lyric", (string?)request.Body["parameters"]!["lyrics"]);
        Assert.Equal("synthwave", (string?)request.Body["parameters"]!["style"]![0]);

        using var failed = await host.PostAsync(Speech, """{"model":"verbatik/text-to-music","input":"fail"}""", Verbatik);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Single(host.Requests, item => item.Host == "audio.example.com");
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, docketRouterQuiverVerbatik: true);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Authenticated(FixtureHost.UpstreamRequest request, (string, string) key, HttpResponseMessage reply)
    {
        Assert.Equal($"Bearer {key.Item2}", request.Headers.GetValueOrDefault("Authorization"));
        Assert.False(request.Headers.ContainsKey(key.Item1));
        return reply;
    }

    private static HttpResponseMessage Unauthenticated(FixtureHost.UpstreamRequest request, HttpResponseMessage reply)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey(Verbatik.Item1));
        Assert.False(request.Headers.ContainsKey(Docket.Item1));
        return reply;
    }
}
