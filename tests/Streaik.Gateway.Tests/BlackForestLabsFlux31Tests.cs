using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class BlackForestLabsFlux31Tests
{
    private static readonly (string, string) Key = ("x-blackforestlabs-key", "test-bfl");
    private const string ImagePath = "/v1/flux-3.1-image";
    private const string VideoPath = "/v1/flux-3.1-video";
    private const string PollPath = "/v1/get_result?id=flux31";

    [Fact]
    public async Task Image_generation_preserves_native_settings_and_inlines_the_default_jpeg()
    {
        await using var host = await FixtureHost.StartAsync(request => (request.Host, request.Path) switch
        {
            ("api.bfl.ai", ImagePath) => Submitted(request),
            ("api.eu.bfl.ai", PollPath) when request.Headers["x-key"] == "test-bfl" => FixtureHost.Json(
                """{"status":"Ready","result":{"sample":"https://delivery.eu.bfl.ai/result?sig=secret","diagnostics":{"mode":"fast"}}}"""),
            ("delivery.eu.bfl.ai", "/result?sig=secret") => Asset(request, "application/octet-stream"),
            _ => throw new InvalidOperationException(request.Path)
        }, moonshotJinaBlackForestLabs: true);
        using var response = await host.PostAsync("/api/images", """
            {"model":"blackforestlabs/flux-3.1-image","prompt":"draw","aspectRatio":"16:9","seed":42,
             "providerOptions":{"blackforestlabs":{"aspect_ratio":"21:9","resolution":"2k","mode":"fast",
             "grounding":"force","user":"user-17","bounding_boxes":[{"id":"sign","bbox":[0.1,0.2,0.7,0.8]}]}}}
            """, Key);
        var wire = await GatewayTests.Success(response);
        var result = JsonNode.Parse(wire)!;
        Assert.Equal("data:image/jpeg;base64,AQID", (string?)result["images"]![0]);
        Assert.Equal("seed", (string?)result["warnings"]![0]!["feature"]);
        Assert.Equal(0.37m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal("fast", (string?)result["providerMetadata"]!["blackforestlabs"]!["result"]!["result"]!["diagnostics"]!["mode"]);
        Assert.DoesNotContain("sig=secret", wire);
        var payload = host.Requests.First().Body!.AsObject();
        Assert.Equal("draw", (string?)payload["prompt"]);
        Assert.Equal("21:9", (string?)payload["aspect_ratio"]);
        Assert.Equal("2k", (string?)payload["resolution"]);
        Assert.Equal("fast", (string?)payload["mode"]);
        Assert.Equal("force", (string?)payload["grounding"]);
        Assert.Equal("user-17", (string?)payload["user"]);
        Assert.Equal(0.8, (double?)payload["bounding_boxes"]![0]!["bbox"]![3]);
        Assert.False(payload.ContainsKey("seed"));
        Assert.False(payload.ContainsKey("width"));
    }

    [Fact]
    public async Task Image_edit_translates_multipart_files_and_preserves_native_dimensions_and_boxes()
    {
        await using var host = await StartImageHost();
        using var form = new MultipartFormDataContent
        {
            { new StringContent("blackforestlabs/flux-3.1-image"), "model" }, { new StringContent("move the sign"), "prompt" },
            { new ByteArrayContent([1, 2, 3]), "image[]", "first.png" }, { new ByteArrayContent([4, 5, 6]), "image[]", "second.png" },
            { new ByteArrayContent([7, 8, 9]), "mask", "mask.png" }, { new StringContent("png"), "output_format" },
            { new StringContent("1024x1024"), "size" }, { new StringContent("2560"), "width" }, { new StringContent("1080"), "height" },
            { new StringContent("3"), "safety_tolerance" }, { new StringContent("""[{"from":"ref_image_0","src_bbox":[0,0,0.5,0.5]}]"""), "bounding_boxes" }
        };
        using var response = await host.PostFormAsync("/v1/images/edits", form, Key);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("AQID", (string?)result["data"]![0]!["b64_json"]);
        Assert.Equal("png", (string?)result["output_format"]);
        var payload = host.Requests.First().Body!;
        Assert.Equal(["AQID", "BAUG"], payload["images"]!.AsArray().Select(value => (string?)value));
        Assert.Equal("BwgJ", (string?)payload["mask"]);
        Assert.Equal(2560, (int?)payload["width"]);
        Assert.Equal(1080, (int?)payload["height"]);
        Assert.Equal(3, (int?)payload["safety_tolerance"]);
        Assert.Equal("ref_image_0", (string?)payload["bounding_boxes"]![0]!["from"]);
    }

    [Theory]
    [InlineData(9, true, HttpStatusCode.OK)]
    [InlineData(10, true, HttpStatusCode.BadRequest)]
    [InlineData(10, false, HttpStatusCode.OK)]
    [InlineData(11, false, HttpStatusCode.BadRequest)]
    public async Task Image_reference_limit_reserves_one_slot_for_the_mask(int count, bool mask, HttpStatusCode expected)
    {
        await using var host = await StartImageHost();
        var body = new JsonObject { ["model"] = "blackforestlabs/flux-3.1-image", ["prompt"] = "edit",
            ["images"] = new JsonArray(Enumerable.Range(1, count).Select(i => (JsonNode)new JsonObject { ["image_url"] = $"https://example.test/{i}.png" }).ToArray()) };
        if (mask) body["mask"] = new JsonObject { ["image_url"] = "https://example.test/mask.png" };
        using var response = await host.PostAsync("/v1/images/edits", body.ToJsonString(), Key);
        Assert.Equal(expected, response.StatusCode);
        if (expected != HttpStatusCode.OK) Assert.Empty(host.Requests);
        else Assert.Equal(count, host.Requests.First().Body!["images"]!.AsArray().Count);
    }

    [Fact]
    public async Task Chat_edits_images_with_native_mask_but_does_not_route_video()
    {
        await using var host = await StartImageHost();
        const string chat = """
            {"id":"turn","model":"blackforestlabs/flux-3.1-image","messages":[{"id":"user","role":"user","parts":[
             {"type":"text","text":"paint the wall"},{"type":"file","mediaType":"image/png","url":"data:image/png;base64,AQID"}]}],
             "providerMetadata":{"blackforestlabs":{"mask":"data:image/png;base64,BAUG","resolution":"match_first_image"}}}
            """;
        using var response = await host.PostAsync("/api/chat", chat, Key);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("data:image/jpeg;base64,AQID", wire);
        var payload = host.Requests.First().Body!;
        Assert.Equal("BAUG", (string?)payload["mask"]);
        Assert.Equal("AQID", (string?)payload["images"]![0]);
        Assert.Equal("match_first_image", (string?)payload["resolution"]);

        using var video = await host.PostAsync("/api/chat", chat.Replace("flux-3.1-image", "flux-3.1-video"), Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, video.StatusCode);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Video_maps_mixed_references_in_order_and_downloads_the_polled_result()
    {
        var polls = 0;
        await using var host = await FixtureHost.StartAsync(request => (request.Host, request.Path) switch
        {
            ("api.bfl.ai", VideoPath) => Submitted(request),
            ("api.eu.bfl.ai", PollPath) when request.Headers["x-key"] == "test-bfl" => Interlocked.Increment(ref polls) == 1
                ? FixtureHost.Json("""{"status":"Pending"}""")
                : FixtureHost.Json("""{"status":"Ready","result":{"sample":"https://delivery.bfl.ai/clip.mp4?sig=secret","duration":8}}"""),
            ("delivery.bfl.ai", "/clip.mp4?sig=secret") => Asset(request, "video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        }, configure: services => services.AddStreaikReferences(), moonshotJinaBlackForestLabs: true);
        using var response = await host.PostAsync("/api/videos", """
            {"model":"blackforestlabs/flux-3.1-video","prompt":"animate","duration":8,"aspectRatio":"16:9","resolution":"1920x1080","generateAudio":false,
             "inputReferences":[{"type":"file","mediaType":"image/png","data":"AQID"},{"type":"url","url":"https://example.test/ref.mp4?x=1"},
                                {"type":"file","mediaType":"audio/mpeg","data":"BAUG"},{"type":"url","url":"https://example.test/ref.webp"}],
             "providerOptions":{"blackforestlabs":{"mode":"fast","version":"latest"}}}
            """, Key);
        var started = JsonNode.Parse(await GatewayTests.Success(response))!;
        var operation = (string)started["operation"]!;
        Assert.StartsWith("blackforestlabs/", operation);
        Assert.DoesNotContain("get_result", operation);
        Assert.Equal("generate_audio", (string?)started["warnings"]![0]!["feature"]);
        var payload = host.Requests.First().Body!.AsObject();
        Assert.Equal("fast", (string?)payload["mode"]);
        Assert.Equal("fhd", (string?)payload["resolution"]);
        Assert.Equal("16:9", (string?)payload["aspect_ratio"]);
        Assert.Equal(8, (int?)payload["duration"]);
        Assert.False(payload.ContainsKey("generate_audio"));
        Assert.False(payload.ContainsKey("start_frame"));
        Assert.False(payload.ContainsKey("start_video"));
        var references = payload["references"]!.AsArray();
        Assert.Equal(["image", "video", "audio", "image"], references.Select(reference => (string?)reference!["type"]));
        Assert.Equal("AQID", (string?)references[0]!["base64"]);
        Assert.Equal("https://example.test/ref.mp4?x=1", (string?)references[1]!["url"]);
        Assert.Equal("data:audio/mpeg;base64,BAUG", (string?)references[2]!["base64"]);

        using var pending = await host.GetAsync($"/api/videos/{operation}", Key);
        Assert.Equal("pending", (string?)JsonNode.Parse(await GatewayTests.Success(pending))!["status"]);
        using var completed = await host.GetAsync($"/api/videos/{operation}", Key);
        var wire = await GatewayTests.Success(completed);
        var result = JsonNode.Parse(wire)!;
        Assert.Equal("completed", (string?)result["status"]);
        Assert.Equal("video/mp4", (string?)result["videos"]![0]!["mediaType"]);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal(0.37m, (decimal?)result["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(8, (int?)result["providerMetadata"]!["blackforestlabs"]!["result"]!["duration"]);
        Assert.DoesNotContain("sig=secret", wire);
    }

    [Theory]
    [InlineData(""" "providerOptions":{"blackforestlabs":{"duration":"auto","aspect_ratio":"auto"}}""", null, null)]
    [InlineData(""" "frameImages":[{"frameType":"first_frame","image":{"type":"url","url":"https://example.test/frame.png"}}]""", "https://example.test/frame.png", null)]
    [InlineData(""" "providerOptions":{"blackforestlabs":{"references":[{"type":"audio","url":"https://example.test/opaque"}]}}""", null, "https://example.test/opaque")]
    public async Task Video_supports_text_first_frame_and_native_reference_modes(string fields, string? frame, string? reference)
    {
        await using var host = await StartVideoHost();
        using var response = await host.PostAsync("/api/videos", $$"""{"model":"blackforestlabs/flux-3.1-video","prompt":"animate","duration":5,{{fields}}}""", Key);
        await GatewayTests.Success(response);
        var payload = Assert.Single(host.Requests).Body!.AsObject();
        Assert.Equal(frame, (string?)payload["start_frame"]);
        Assert.Equal(reference, (string?)payload["references"]?[0]?["url"]);
        Assert.Equal(frame is null && reference is null ? "auto" : "5", payload["duration"]!.ToString());
        Assert.False(payload.ContainsKey("mode"));
        Assert.False(payload.ContainsKey("keyframes"));
    }

    [Theory]
    [InlineData(""" "image":{"type":"url","url":"https://example.test/frame.png"},"providerOptions":{"blackforestlabs":{"references":[{"type":"video","url":"https://example.test/clip.mp4"}]}}""")]
    [InlineData(""" "frameImages":[{"frameType":"last_frame","image":{"type":"url","url":"https://example.test/frame.png"}}]""")]
    [InlineData(""" "duration":6.5""")]
    [InlineData(""" "providerOptions":{"blackforestlabs":{"webhook_url":"https://example.test/callback"}}""")]
    [InlineData(""" "providerOptions":{"blackforestlabs":{"references":[{},{},{},{},{},{},{},{},{}]}}""")]
    public async Task Video_rejects_unsupported_media_combinations_and_settings_before_submit(string fields)
    {
        await using var host = await StartVideoHost();
        using var response = await host.PostAsync("/api/videos", $$"""{"model":"blackforestlabs/flux-3.1-video","prompt":"animate",{{fields}}}""", Key);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    private static Task<FixtureHost> StartImageHost() => FixtureHost.StartAsync(request => request.Path switch
    {
        ImagePath => Submitted(request),
        PollPath => FixtureHost.Json("""{"status":"Ready","result":{"sample":"AQID"}}"""),
        _ => throw new InvalidOperationException(request.Path)
    }, moonshotJinaBlackForestLabs: true);

    private static Task<FixtureHost> StartVideoHost() => FixtureHost.StartAsync(request => request.Path == VideoPath
        ? Submitted(request) : throw new InvalidOperationException(request.Path),
        configure: services => services.AddStreaikReferences(), moonshotJinaBlackForestLabs: true);

    private static HttpResponseMessage Submitted(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("test-bfl", request.Headers["x-key"]);
        return FixtureHost.Json("""{"id":"flux31","polling_url":"https://api.eu.bfl.ai/v1/get_result?id=flux31","cost":37}""");
    }

    private static HttpResponseMessage Asset(FixtureHost.UpstreamRequest request, string mime)
    {
        Assert.False(request.Headers.ContainsKey("x-key"));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
    }
}
