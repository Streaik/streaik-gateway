using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.Lyceum;
using Streaik.Providers.Melious;
using Streaik.Providers.MonsterGaming;

namespace Streaik.Gateway.Tests;

public sealed class MonsterGamingMeliousLyceumTests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Web = "/api/chat";
    private const string LyceumApi = "/api/v2/external/", Images = "/v1/images/generations", Stt = "/v1/audio/transcriptions";
    private const string Raw = "[9007199254740993,null,false]";
    private static readonly (string Name, string Value) Monster = ("X-MonsterGaming-Key", "monster-fixture");
    private static readonly (string Name, string Value) Melious = ("X-Melious-Key", "melious-fixture");
    private static readonly (string Name, string Value) Lyceum = ("X-Lyceum-Key", "lyceum-fixture");

    [Fact]
    public async Task Models_use_scoped_auth_and_keep_each_media_type()
    {
        await using var host = await Start(request => request switch
        {
            { Host: "api.monstergaming.ai", Path: "/v1/models" } => FixtureHost.Json("""{"data":[{"id":"vendor/Text","pricing":{"input_per_1m":2,"output_per_1m":4}}]}"""),
            { Host: "api.melious.ai", Path: "/v1/models" } => FixtureHost.Json("""{"data":[{"id":"whisper-v3"},{"id":"bge-embed"},{"id":"vendor/native","type":"image"}]}"""),
            { Path: LyceumApi + "serverless/models" } => FixtureHost.Json("""{"data":[{"id":"shared"}]}"""),
            { Path: LyceumApi + "images/models" } => FixtureHost.Json("""[{"id":"shared"}]"""),
            { Path: LyceumApi + "videos/models" } => FixtureHost.Json("""[{"model":"shared"}]"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var configured = await host.GetAsync("/v1/models", Monster, Melious, Lyceum);
        var models = (await Body(configured))["data"]!.AsArray();
        var monster = Assert.Single(models, model => (string?)model!["id"] == "monstergaming/vendor/Text");
        Assert.Equal(0.000002m, (decimal?)monster!["pricing"]!["input"]);
        Assert.Contains(models, model => (string?)model!["id"] == "melious/whisper-v3" && (string?)model["type"] == "transcription");
        Assert.Contains(models, model => (string?)model!["id"] == "melious/bge-embed" && (string?)model["type"] == "embedding");
        Assert.Contains(models, model => (string?)model!["id"] == "melious/vendor/native" && (string?)model["type"] == "image");
        Assert.Equal(new[] { "image", "language", "video" }, models.Where(model => (string?)model!["id"] == "lyceum/shared")
            .Select(model => (string?)model!["type"]).Order().ToArray());
        Assert.Equal(5, host.Requests.Count);
        foreach (var upstream in host.Requests) Auth(upstream, upstream.Host switch
        { "api.monstergaming.ai" => Monster, "api.melious.ai" => Melious, _ => Lyceum });
    }

    [Theory]
    [InlineData("monstergaming", Chat, false, Chat)]
    [InlineData("monstergaming", Messages, false, Chat)]
    [InlineData("monstergaming", Responses, true, "/v1/stream")]
    [InlineData("monstergaming", Web, true, "/v1/stream")]
    [InlineData("melious", Chat, true, Chat)]
    [InlineData("melious", Messages, false, Messages)]
    [InlineData("melious", Responses, true, Responses)]
    [InlineData("melious", Web, true, Chat)]
    [InlineData("lyceum", Chat, false, LyceumApi + "serverless/chat/completions")]
    [InlineData("lyceum", Responses, false, LyceumApi + "serverless/chat/completions")]
    [InlineData("lyceum", Messages, true, LyceumApi + "serverless/chat/completions")]
    [InlineData("lyceum", Web, true, LyceumApi + "serverless/chat/completions")]
    public async Task Text_protocols_select_the_right_endpoint_and_keep_scoped_options(string provider, string route, bool stream, string endpoint)
    {
        await using var host = await Start(request => request.Method == "GET" ? FixtureHost.Json("[]")
            : FixtureHost.Reply(request with { Path = endpoint is Messages or Responses ? endpoint : Chat }));
        var request = GatewayTests.Request(route, provider + "/vendor/Model", stream).AsObject();
        var options = JsonNode.Parse($$"""{"future_option":{"items":{{Raw}}},"authorization":"wrong","model":"wrong","stream":false}""");
        if (route == Web) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request["providerOptions"] = new JsonObject { [provider] = options };
        using var response = await host.PostAsync(route, request.ToJsonString(), Monster, Melious, Lyceum);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        var upstream = Assert.Single(host.Requests, sent => sent.Method == "POST");
        Assert.Equal(endpoint, upstream.Path);
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal("vendor/Model", (string?)upstream.Body!["model"]);
        Assert.Equal(Raw, upstream.Body["future_option"]!["items"]!.ToJsonString());
        Assert.Null(upstream.Body["authorization"]);
        Auth(upstream, provider switch { "monstergaming" => Monster, "melious" => Melious, _ => Lyceum });
        if (route == Web) Assert.Contains("future_response", wire);
    }

    [Fact]
    public async Task Melious_embeddings_retain_native_options_and_reply_metadata()
    {
        await using var host = await Start(request => FixtureHost.Json($$"""
            {"object":"list","model":"embed","data":[{"object":"embedding","index":0,"embedding":[0.25]}],"usage":{"prompt_tokens":2,"total_tokens":2},"future":{{Raw}}}
            """));
        using var response = await host.PostAsync("/api/embeddings", $$"""{"model":"melious/embed","values":["hello"],"providerOptions":{"melious":{"future":{{Raw}} } } }""", Melious);
        Assert.Contains(Raw, await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/embeddings", sent.Path);
        Assert.Equal(Raw, sent.Body!["future"]!.ToJsonString());
        Auth(sent, Melious);
    }

    [Fact]
    public async Task Melious_reference_images_use_generation_and_transcription_stream_stays_batch_upstream()
    {
        await using var host = await Start(request => request.Path switch
        {
            Images => FixtureHost.Json($$"""{"data":[{"b64_json":"AQID","future":{{Raw}}}]}"""),
            Stt => FixtureHost.Json($$"""{"text":"transcript","segments":[{"text":"transcript","start":0,"end":1}],"future":{{Raw}}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var image = await host.PostAsync("/api/images", $$"""
            {"model":"melious/flux","prompt":"change the scene","files":[{"type":"file","mediaType":"image/png","data":"AQID"}],
             "providerOptions":{"melious":{"model":"wrong","future":{{Raw}} } } }
            """, Melious);
        var result = await Body(image);
        Assert.Equal(Raw, result["providerMetadata"]!["melious"]!["data"]![0]!["future"]!.ToJsonString());
        var upload = Assert.Single(host.Requests);
        Assert.Equal("AQID", (string?)upload.Body!["input_images"]![0]);
        Assert.Equal("flux", (string?)upload.Body["model"]);
        Assert.Equal(Raw, upload.Body["future"]!.ToJsonString());

        using var stt = await host.PostAsync("/api/transcriptions/stream", $$"""
            {"model":"melious/whisper-v3","audio":"AQID","inputAudioFormat":{"type":"audio/wav"},"includeRawChunks":true,
             "providerOptions":{"melious":{"temperature":0.25,"future":{{Raw}},"stream":true} } }
            """, Melious);
        var wire = await GatewayTests.Success(stt);
        Assert.Contains("transcript", wire);
        Assert.Contains(Raw, wire);
        var form = Assert.Single(host.Requests, request => request.Path == Stt);
        Assert.Contains("0.25", form.RawBody);
        Assert.Contains(Raw, form.RawBody);
        Assert.DoesNotContain("name=stream", form.RawBody);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Melious_native_subtitles_are_forwarded_or_framed_as_completed_transcription(bool stream)
    {
        const string subtitle = "WEBVTT\n\n00:00:00.000 --> 00:00:01.000\nhello";
        await using var host = await Start(_ => new() { Content = new StringContent(subtitle, System.Text.Encoding.UTF8, "text/vtt") });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("melious/whisper-v3"), "model");
        form.Add(new StringContent("vtt"), "response_format");
        if (stream) form.Add(new StringContent("true"), "stream");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "input.wav");
        using var response = await host.PostFormAsync(Stt, form, Melious);
        var wire = await GatewayTests.Success(response);
        if (stream)
        {
            Assert.Contains("transcript.text.done", wire);
            Assert.Contains("WEBVTT", wire);
        }
        else Assert.Equal(subtitle, wire);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(Stt, upstream.Path);
        Assert.DoesNotContain("name=stream", upstream.RawBody);
        Assert.Contains("vtt", upstream.RawBody);
    }

    [Fact]
    public async Task Lyceum_image_edit_uses_generation_warns_and_streams_completion()
    {
        await using var host = await Start(request => FixtureHost.Json($$"""{"image_url":"data:image/png;base64,AQID","future":{{Raw}}}"""));
        using var streamed = Edit(true);
        using var response = await host.PostFormAsync("/v1/images/edits", streamed, Lyceum);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("image_edit.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains(Raw, wire);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(LyceumApi + "images/generations", upstream.Path);
        Assert.Equal("1:1", (string?)upstream.Body!["aspect_ratio"]);
        Assert.Null(upstream.Body["image"]);

        using var buffered = Edit(false);
        using var reply = await host.PostFormAsync("/v1/images/edits", buffered, Lyceum);
        Assert.Contains("files", (await Body(reply))["warnings"]!.ToJsonString());

        static MultipartFormDataContent Edit(bool stream)
        {
            var form = new MultipartFormDataContent();
            form.Add(new StringContent("lyceum/paint"), "model");
            form.Add(new StringContent("a river"), "prompt");
            if (stream) form.Add(new StringContent("true"), "stream");
            form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } }, "image", "input.png");
            return form;
        }
    }

    [Theory]
    [InlineData("api.lyceum.technology", true)]
    [InlineData("assets.example.com", false)]
    public async Task Lyceum_downloads_images_inline_without_sending_credentials_to_delivery_hosts(string hostName, bool apiHost)
    {
        await using var host = await Start(request => request.Method == "POST"
            ? FixtureHost.Json($$"""{"image_url":"https://{{hostName}}/asset.webp?token=private-image","future":{{Raw}}}""")
            : new() { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/webp") } } });
        using var response = await host.PostAsync(Images, """{"model":"lyceum/paint","prompt":"a river"}""", Lyceum);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("webp", wire);
        Assert.Contains(Raw, wire);
        Assert.DoesNotContain("private-image", wire);
        var download = Assert.Single(host.Requests, request => request.Method == "GET");
        Assert.Equal(hostName, download.Host);
        if (apiHost) Auth(download, Lyceum);
        else Assert.Empty(download.Headers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lyceum_presigns_uploads_and_cleans_up_on_delivery_or_submission_error(bool failSubmission)
    {
        const string output = "https://assets.example.com/clip.mp4?token=private-output";
        await using var host = await Start(request =>
        {
            if (request.Path.StartsWith(LyceumApi + "storage/upload?key=", StringComparison.Ordinal))
            {
                Assert.StartsWith("multipart/form-data", request.ContentType);
                var name = Uri.UnescapeDataString(request.Path.Split('=', 2)[1]);
                return FixtureHost.Json(new JsonObject { ["key"] = name }.ToJsonString());
            }
            if (request.Path.StartsWith(LyceumApi + "storage/delete/", StringComparison.Ordinal)) return new(HttpStatusCode.NoContent);
            return request.Path switch
            {
                LyceumApi + "storage/credentials" => FixtureHost.Json("""{"accessKey":"test-access","secretKey":"test-secret","sessionToken":"test-session","endpoint":"https://storage.example.com","bucketName":"media","region":"us-east-1"}"""),
                LyceumApi + "videos/generations" when failSubmission => FixtureHost.Json("{}", HttpStatusCode.BadGateway),
                LyceumApi + "videos/generations" => FixtureHost.Json($$"""{"video_url":"{{output}}","future":{{Raw}}}"""),
                "/clip.mp4?token=private-output" => new() { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("video/mp4") } } },
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var start = await host.PostAsync("/api/videos", $$"""
            {"model":"lyceum/edit","prompt":"replace background","image":{"type":"file","mediaType":"image/png","data":"AQID"},
             "inputReferences":[{"type":"file","mediaType":"video/mp4","data":"AQID"}],"resolution":"1080p",
             "providerOptions":{"lyceum":{"future":{{Raw}},"model":"wrong","video_url":"https://wrong.example"} } }
            """, Lyceum);
        if (failSubmission) Assert.False(start.IsSuccessStatusCode);
        else
        {
            var started = await Body(start);
            Assert.Equal(Raw, started["providerMetadata"]!["lyceum"]!["future"]!.ToJsonString());
            Assert.DoesNotContain("private-output", started.ToJsonString());
            var poll = "/api/videos/" + (string?)started["operation"];
            using var wrong = await host.GetAsync(poll, (Lyceum.Name, "different-key"));
            Assert.False(wrong.IsSuccessStatusCode);
            Assert.DoesNotContain(host.Requests, request => request.Host == "assets.example.com");
            using var status = await host.GetAsync(poll, Lyceum);
            Assert.Equal("AQID", (string?)(await Body(status))["videos"]![0]!["data"]);
            Assert.Empty(Assert.Single(host.Requests, request => request.Host == "assets.example.com").Headers);
        }
        var submitted = Assert.Single(host.Requests, request => request.Path == LyceumApi + "videos/generations");
        Assert.Equal("edit", (string?)submitted.Body!["model"]);
        Assert.Equal("1080p", (string?)submitted.Body["resolution"]);
        Assert.Equal(Raw, submitted.Body["future"]!.ToJsonString());
        foreach (var name in new[] { "video_url", "reference_image_url" })
        {
            var uri = new Uri((string)submitted.Body[name]!);
            Assert.Equal("storage.example.com", uri.Host);
            Assert.StartsWith("/media/streaik/", uri.AbsolutePath);
            Assert.Contains("X-Amz-Signature=", uri.Query);
            Assert.Contains("X-Amz-Security-Token=test-session", uri.Query);
        }
        Assert.Equal(2, host.Requests.Count(request => request.Method == "DELETE"));
        Assert.All(host.Requests.Where(request => request.Host == "api.lyceum.technology"), request => Auth(request, Lyceum));
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, services => services.AddMonsterGaming().AddMelious().AddLyceum(),
            additionalHttpClients: ["monstergaming", "melious", "lyceum", "lyceum-assets"]);

    private static void Auth(FixtureHost.UpstreamRequest upstream, (string Name, string Value) credential)
    {
        Assert.Equal("Bearer " + credential.Value, upstream.Headers.GetValueOrDefault("Authorization"));
        Assert.DoesNotContain(upstream.Headers.Keys, header => header.EndsWith("-Key", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
