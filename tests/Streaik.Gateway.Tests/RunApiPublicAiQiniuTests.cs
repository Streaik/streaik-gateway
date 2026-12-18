using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers;
using Streaik.Providers.Qiniu;

namespace Streaik.Gateway.Tests;

public sealed class RunApiPublicAiQiniuTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string QiniuHost = "api.qnaigc.com", QiniuKey = "fixture-qiniu";
    private const string VideoModel = "qiniu/vendor/seedance-2.0";
    private const string Native = """{"vendor_options":[null,false,0,{"empty":[]}],"model":"forged","stream":false,"authorization":"forged"}""";

    [Fact]
    public async Task Models_use_native_ids_authentication_types_and_pricing()
    {
        await using var host = await Start(request => request.Host switch
        {
            "runapi.co" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","created":1700000000,"owned_by":"vendor"}]}"""),
            "api.publicai.co" => FixtureHost.Json("""[{"id":"vendor/chat","context_length":8192,"pricing":{"input":"0.000001","output":0.000002}}]"""),
            QiniuHost => FixtureHost.Json("""{"data":[{"id":"vendor/chat"},{"id":"vendor/seedance-2.0"},{"id":"vendor/opaque","type":"video"}]}"""),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Body(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key("runapi"), Key("publicai"), Key("qiniu"));
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("vendor", (string?)models["runapi/vendor/Model"]!["owned_by"]);
        Assert.Equal(1700000000L, (long?)models["runapi/vendor/Model"]!["created"]);
        Assert.Equal("language", (string?)models["runapi/vendor/Model"]!["type"]);
        Assert.Equal(8192, (int?)models["publicai/vendor/chat"]!["context_window"]);
        Assert.Equal(0.000001m, (decimal?)models["publicai/vendor/chat"]!["pricing"]!["input"]);
        Assert.Equal(0.000002m, (decimal?)models["publicai/vendor/chat"]!["pricing"]!["output"]);
        Assert.Equal("language", (string?)models["qiniu/vendor/chat"]!["type"]);
        Assert.Equal("video", (string?)models[VideoModel]!["type"]);
        Assert.Equal("video", (string?)models["qiniu/vendor/opaque"]!["type"]);
        Assert.Equal(3, host.Requests.Count);
        Assert.All(host.Requests, request => Assert.Equal(("GET", "/v1/models"), (request.Method, request.Path)));
        Assert.Equal("Bearer fixture-runapi", host.Requests.Single(request => request.Host == "runapi.co").Headers["Authorization"]);
        Assert.Equal("Bearer fixture-publicai", host.Requests.Single(request => request.Host == "api.publicai.co").Headers["Authorization"]);
        Assert.False(host.Requests.Single(request => request.Host == QiniuHost).Headers.ContainsKey("Authorization"));
    }

    public static IEnumerable<object[]> ChatCases()
    {
        foreach (var (provider, host) in new[] { ("runapi", "runapi.co"), ("publicai", "api.publicai.co"), ("qiniu", QiniuHost) })
        {
            foreach (var route in new[] { Chat, Responses, Messages })
                foreach (var stream in new[] { false, true }) yield return [provider, host, route, stream];
            yield return [provider, host, Vercel, true];
        }
    }

    [Theory]
    [MemberData(nameof(ChatCases))]
    public async Task Native_chat_and_protocol_bridges_round_trip_raw_fields(string provider, string upstream, string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var input = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        if (route == Vercel) input["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(Native) };
        else if (route == Chat) input["providerOptions"] = new JsonObject { [provider] = JsonNode.Parse(Native) };
        else input[provider] = JsonNode.Parse(Native);
        using var response = await host.PostAsync(route, input.ToJsonString(), Key(provider), Key(provider == "runapi" ? "publicai" : "runapi"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal((upstream, Chat, stream), (sent.Host, sent.Path, sent.Stream));
        Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body[provider]);
        Assert.Null(sent.Body["providerOptions"]);
        Assert.Null(sent.Body["providerMetadata"]);
        Assert.Equal("[null,false,0,{\"empty\":[]}]", sent.Body["vendor_options"]!.ToJsonString());
    }

    [Fact]
    public async Task Qiniu_video_preserves_inputs_and_metadata_across_stateless_polling()
    {
        var polls = 0;
        await using var host = await Start(request => (request.Host, request.Path) switch
        {
            (QiniuHost, "/v1/videos") => FixtureHost.Json("""{"id":"video_1","created_at":1700000000,"future":{"array":[null,0,false]}}"""),
            (QiniuHost, "/v1/videos/video_1") => Interlocked.Increment(ref polls) switch
            {
                1 => FixtureHost.Json("""{"status":"processing","model":"wrong","future":{"progress":25}}"""),
                2 => CompletedVideo(),
                _ => FixtureHost.Json("""{"status":"failed","error":{"message":"Bad frame"},"future":{"retryable":false}}""")
            },
            ("assets.example.com", "/clip.mp4?signature=private") => Asset("video/mp4", [1, 2, 3]),
            ("assets.example.com", "/extra.webm") => Asset(null, [4, 5]),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var start = await host.PostAsync("/api/videos", $$$$$"""
            {"model":"{{{{{VideoModel}}}}}","prompt":"Animate","duration":4.5,"resolution":"1280x720","seed":3,"fps":24,"n":2,"aspectRatio":"16:9","generateAudio":false,
             "image":{"type":"file","mediaType":"image/png","data":"data:image/png;base64,AQID"},
             "inputReferences":[{"type":"url","url":"https://input.example.com/reference.png"}],
             "frameImages":[{"frameType":"first_frame","image":{"type":"file","mediaType":"image/png","data":"BAU="}},
                            {"frameType":"last_frame","image":{"type":"file","mediaType":"image/png","data":"Bgc="}}],
             "providerOptions":{"other":{"stray":true},"qiniu":{"model":"wrong","prompt":"wrong","id":"wrong","seconds":"1",
             "input_reference":"wrong","image_list":[],"authorization":"wrong","future":{"levels":[null,0,false]}}}}
            """, Key("qiniu"));
        var submitted = await Body(start);
        Assert.Equal(VideoModel, (string?)submitted["response"]!["modelId"]);
        Assert.Equal(5, submitted["warnings"]!.AsArray().Count);
        Assert.Equal("[null,0,false]", submitted["providerMetadata"]!["qiniu"]!["future"]!["array"]!.ToJsonString());
        var operation = (string)submitted["operation"]!;
        Assert.StartsWith("qiniu/", operation);
        Assert.DoesNotContain("video_1", operation);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("POST", sent.Method);
        Assert.Equal("vendor/seedance-2.0", (string?)sent.Body!["model"]);
        Assert.Equal("Animate", (string?)sent.Body["prompt"]);
        Assert.Equal("4.5", (string?)sent.Body["seconds"]);
        Assert.Equal("1280x720", (string?)sent.Body["size"]);
        Assert.Equal("AQID", (string?)sent.Body["input_reference"]);
        Assert.Equal("https://input.example.com/reference.png", (string?)sent.Body["image_list"]![0]!["image"]);
        Assert.Equal("first_frame", (string?)sent.Body["image_list"]![1]!["type"]);
        Assert.Equal("BAU=", (string?)sent.Body["image_list"]![1]!["image"]);
        Assert.Equal("end_frame", (string?)sent.Body["image_list"]![2]!["type"]);
        Assert.Equal("Bgc=", (string?)sent.Body["image_list"]![2]!["image"]);
        Assert.Equal("[null,0,false]", sent.Body["future"]!["levels"]!.ToJsonString());
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["stray"]);
        Assert.Null(sent.Body["id"]);

        using var forged = await host.GetAsync("/api/videos/qiniu/not-an-operation", Key("qiniu"));
        using var otherCredential = await host.GetAsync($"/api/videos/{operation}", ("X-Qiniu-Key", "different"));
        Assert.False(forged.IsSuccessStatusCode);
        Assert.False(otherCredential.IsSuccessStatusCode);
        Assert.Single(host.Requests);
        using var pending = await host.GetAsync($"/api/videos/{operation}", Key("qiniu"));
        var waiting = await Body(pending);
        Assert.Equal("pending", (string?)waiting["status"]);
        Assert.Equal(25, (int?)waiting["providerMetadata"]!["qiniu"]!["future"]!["progress"]);
        Assert.Equal(VideoModel, (string?)waiting["response"]!["modelId"]);

        using var complete = await host.GetAsync($"/api/videos/{operation}", Key("qiniu"));
        var result = await Body(complete);
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal(VideoModel, (string?)result["response"]!["modelId"]);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal("video/webm", (string?)result["videos"]![1]!["mediaType"]);
        Assert.Equal("BAU=", (string?)result["videos"]![1]!["data"]);
        Assert.DoesNotContain("signature=private", result.ToJsonString());
        Assert.Contains("future", result["providerMetadata"]!["qiniu"]!.ToJsonString());

        using var failure = await host.GetAsync($"/api/videos/{operation}", Key("qiniu"));
        var failed = await Body(failure);
        Assert.Equal("Bad frame", (string?)failed["error"]);
        Assert.Equal(false, (bool?)failed["providerMetadata"]!["qiniu"]!["future"]!["retryable"]);
        Assert.All(host.Requests.Where(request => request.Host == QiniuHost), request => Assert.Equal($"Bearer {QiniuKey}", request.Headers["Authorization"]));
        Assert.All(host.Requests.Where(request => request.Host == "assets.example.com"), request => Assert.Empty(request.Headers));
    }

    [Theory]
    [InlineData(Vercel)]
    [InlineData(Chat)]
    [InlineData(Responses)]
    public async Task Qiniu_video_uses_existing_streaming_media_adapters(string route)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/videos" => FixtureHost.Json("""{"id":"video_1"}"""),
            "/v1/videos/video_1" => FixtureHost.Json("""{"status":"completed","task_result":{"videos":[{"url":"https://assets.example.com/clip.mp4"}]},"future":{"labels":[null,0]}}"""),
            "/clip.mp4" => Asset("video/mp4", [1, 2, 3]),
            _ => throw new InvalidOperationException(request.Path)
        });
        var input = GatewayTests.Request(route, VideoModel, true);
        input[route == Vercel ? "providerMetadata" : "providerOptions"] = new JsonObject { ["qiniu"] = JsonNode.Parse("""{"native_video":{"levels":[0,null]}}""") };
        using var response = await host.PostAsync(route, input.ToJsonString(), Key("qiniu"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("generate_video", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("future", wire);
        Assert.Equal(new[] { "/v1/videos", "/v1/videos/video_1", "/clip.mp4" }, host.Requests.Select(request => request.Path));
        Assert.Equal("[0,null]", host.Requests.First().Body!["native_video"]!["levels"]!.ToJsonString());
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddRunAPI().AddPublicAI().AddQiniu().AddStreaikReferences(),
            additionalHttpClients: ["runapi", "publicai", "qiniu", "qiniu-assets"]);

    private static (string, string) Key(string provider) => ($"X-{provider}-Key", $"fixture-{provider}");
    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage CompletedVideo() => FixtureHost.Json("""
        {"status":"completed","task_result":{"videos":[{"url":"https://assets.example.com/clip.mp4?signature=private"},
        {"url":"https://assets.example.com/extra.webm"}]},"future":{"extra":[null,"ok"]}}
        """);

    private static HttpResponseMessage Asset(string? type, byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        if (type is not null) content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return new(HttpStatusCode.OK) { Content = content };
    }
}
