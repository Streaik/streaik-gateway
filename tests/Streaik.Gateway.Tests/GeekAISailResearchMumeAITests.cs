using System.Net;
using System.Text.Json.Nodes;
using Streaik.Providers.GeekAI;
using Streaik.Providers.MumeAI;
using Streaik.Providers.SailResearch;

namespace Streaik.Gateway.Tests;

public sealed class GeekAISailResearchMumeAITests
{
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Images = "/api/v1/images/generations", Speech = "/api/v1/audio/speech", Transcriptions = "/api/v1/audio/transcriptions";
    private static readonly (string Name, string Value) Mume = Key("mumeai");

    [Fact]
    public async Task Discovery_keeps_native_ids_context_and_per_token_pricing()
    {
        await using var host = await Start(request => request.Host switch
        {
            "geekai.co" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","name":"Geek Chat","context":64000,"created":42,"owned_by":"vendor"}]}"""),
            "api.sailresearch.com" => FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"vendor"}]}"""),
            "mume.ai" => Catalog(),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Key("geekai"), Key("sailresearch"), Mume);
        var models = (await Read(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal(64000, (int?)models["geekai/vendor/Model"]!["context_window"]);
        Assert.Equal("Geek Chat", (string?)models["geekai/vendor/Model"]!["name"]);
        Assert.Equal("language", (string?)models["sailresearch/vendor/Model"]!["type"]);
        Assert.Equal("Mume Chat", (string?)models["mumeai/vendor/Model"]!["name"]);
        Assert.Equal(0.000002m, (decimal?)models["mumeai/vendor/Model"]!["pricing"]!["input"]);
        Assert.Equal("video", (string?)models["mumeai/vendor/Animate"]!["type"]);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData("geekai", Chat, Chat, false)]
    [InlineData("geekai", Responses, Chat, false)]
    [InlineData("geekai", Responses, Chat, true)]
    [InlineData("geekai", Messages, Chat, true)]
    [InlineData("geekai", Vercel, Chat, true)]
    [InlineData("sailresearch", Chat, Chat, true)]
    [InlineData("sailresearch", Messages, Messages, false)]
    [InlineData("sailresearch", Messages, Messages, true)]
    [InlineData("sailresearch", Responses, Responses, true)]
    [InlineData("sailresearch", Vercel, Responses, true)]
    [InlineData("mumeai", Chat, Chat, true)]
    [InlineData("mumeai", Responses, Responses, false)]
    [InlineData("mumeai", Responses, Responses, true)]
    [InlineData("mumeai", Messages, Chat, false)]
    [InlineData("mumeai", Vercel, Chat, true)]
    public async Task Text_routes_preserve_nested_options_and_select_the_expected_dialect(string provider, string ingress, string upstream, bool stream)
    {
        await using var host = await Start(request => request.Path.EndsWith("/models", StringComparison.Ordinal) ? Catalog()
            : FixtureHost.Reply(request with { Path = request.Path.Replace("/api/v1/", "/v1/", StringComparison.Ordinal) }));
        var body = Turn(ingress, $"{provider}/vendor/Model", stream);
        var options = JsonNode.Parse("""{"trace":{"values":[7,null,{"enabled":false}]},"model":"ignored","messages":[],"input":"ignored","stream":false,"authorization":"fake"}""");
        body[ingress == Responses ? "providerOptions" : "providerMetadata"] = new JsonObject { [provider] = options };
        var credential = Key(provider);
        using var response = await host.PostAsync(ingress, body.ToJsonString(), credential,
            ("anthropic-version", "2023-06-01"), ("anthropic-beta", "fixture-beta"));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (ingress != Messages || upstream != Messages || !stream) Assert.Contains("future_response", wire);
        var observed = Assert.Single(host.Requests, request => request.Body is not null);
        Assert.Equal((provider is "geekai" or "mumeai" ? "/api" : "") + upstream, observed.Path);
        Assert.Equal(stream, observed.Stream);
        Assert.Equal($"Bearer {credential.Value}", observed.Headers["Authorization"]);
        Assert.False(observed.Headers.ContainsKey(credential.Name));
        Assert.Equal("vendor/Model", (string?)observed.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(options!["trace"], observed.Body["trace"]));
        Assert.Null(observed.Body["providerMetadata"]);
        Assert.Null(observed.Body["providerOptions"]);
        Assert.Null(observed.Body["authorization"]);
        if (upstream == Messages)
        {
            Assert.Equal("2023-06-01", observed.Headers["anthropic-version"]);
            Assert.Equal("fixture-beta", observed.Headers["anthropic-beta"]);
        }
    }

    [Fact]
    public async Task Mume_image_references_and_streaming_use_batch_generation_without_leaking_asset_credentials()
    {
        await using var host = await Start(request => request.Host == "media.example.com" ? Binary("image/png")
            : request.Path == "/api/v1/models" ? Catalog()
            : request.Path == Images ? FixtureHost.Json("""
                {"data":[{"url":"https://media.example.com/out.png?sig=delivery-token","vendor_image":{"seed":42}}],"trace":{"stages":[1,null]}}
                """) : throw new InvalidOperationException(request.Path));

        using var response = await host.PostAsync("/api/images", """
            {"model":"mumeai/vendor/Draw","prompt":"draw","aspectRatio":"16:9","seed":3,
             "files":[{"type":"file","data":"AQID","mediaType":"image/png"}],"providerOptions":{"mumeai":{"trace":{"flags":[false,null]}}}}
            """, Mume);
        var result = await Read(response);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.Equal(42, (int?)result["providerMetadata"]!["mumeai"]!["data"]![0]!["vendor_image"]!["seed"]);
        Assert.DoesNotContain("delivery-token", result.ToJsonString());
        var sent = host.Requests.First();
        Assert.Equal("data:image/png;base64,AQID", (string?)sent.Body!["input_references"]![0]!["image_url"]!["url"]);
        Assert.Equal("16:9", (string?)sent.Body["aspect_ratio"]);
        Assert.Equal(3, (int?)sent.Body["seed"]);
        Assert.False((bool?)sent.Body["trace"]!["flags"]![0]);

        using var sse = await host.PostAsync("/v1/images/generations", """{"model":"mumeai/vendor/Draw","prompt":"draw","stream":true}""", Mume);
        var wire = await GatewayTests.Success(sse);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("vendor_image", wire);
        Assert.Null(host.Requests.ElementAt(2).Body!["stream"]);

        using var vercel = await host.PostAsync(Vercel, """
            {"model":"mumeai/vendor/Draw","id":"test","messages":[{"id":"u","role":"user","parts":[
             {"type":"text","text":"draw"},{"type":"file","mediaType":"image/png","url":"data:image/png;base64,AQID"}]}]}
            """, Mume);
        var chat = await GatewayTests.Success(vercel);
        Assert.Contains("generate_image", chat);
        Assert.Contains("vendor_image", chat);
        Assert.Contains("AQID", chat);

        using var edit = await host.PostAsync("/v1/images/edits", """{"model":"mumeai/vendor/Draw","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}""", Mume);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        Assert.All(host.Requests.Where(request => request.Host == "media.example.com"), AssertNoCredentials);
    }

    [Fact]
    public async Task Mume_embeddings_speech_and_transcription_preserve_native_metadata_and_frame_batch_results()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/embeddings" => FixtureHost.Json("""
                {"object":"list","model":"vendor/embed","data":[{"object":"embedding","embedding":[0.25,0.5],"index":0}],
                 "usage":{"prompt_tokens":1,"total_tokens":1},"trace":{"revision":[1,null]}}
                """),
            Speech => WithHeader(Binary("audio/wav"), "X-Generation-Id", "generation-1"),
            Transcriptions => FixtureHost.Json("""{"text":"hello","language":"nl","usage":{"seconds":1.25},"trace":{"stage":[1,null]}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });

        using var embed = await host.PostAsync("/api/embeddings", """
            {"model":"mumeai/vendor/embed","values":["text"],"providerOptions":{"mumeai":{"input":"ignored","trace":{"level":2}}}}
            """, Mume);
        Assert.Equal(1, (int?)(await Read(embed))["response"]!["body"]!["trace"]!["revision"]![0]);
        Assert.Equal("text", (string?)host.Requests.First().Body!["input"]![0]);
        Assert.Equal(2, (int?)host.Requests.First().Body!["trace"]!["level"]);

        using var speech = await host.PostAsync("/api/speech", """
            {"model":"mumeai/vendor/tts","text":"hi","voice":"v","outputFormat":"wav","instructions":"slowly",
             "providerOptions":{"mumeai":{"native":{"values":[1,null]}}}}
            """, Mume);
        var audio = await Read(speech);
        Assert.Equal("AQID", (string?)audio["audio"]!["base64"]);
        Assert.Contains("generation-1", audio["providerMetadata"]!.ToJsonString());
        Assert.Contains("instructions", audio["warnings"]!.ToJsonString());
        Assert.Equal(1, (int?)host.Requests.Last().Body!["native"]!["values"]![0]);

        using var stream = await host.PostAsync("/v1/audio/speech", """{"model":"mumeai/vendor/tts","input":"hi","voice":"v","stream_format":"sse"}""", Mume);
        var events = await GatewayTests.Success(stream);
        Assert.Contains("speech.audio.delta", events);
        Assert.Contains("speech.audio.done", events);
        Assert.Null(host.Requests.Last().Body!["stream_format"]);

        using var transcript = await host.PostAsync("/api/transcriptions", """
            {"model":"mumeai/vendor/stt","audio":"AQID","mediaType":"audio/wav","providerOptions":{"mumeai":{"model":"ignored","hints":["word",null]}}}
            """, Mume);
        var text = await Read(transcript);
        Assert.Equal("hello", (string?)text["text"]);
        Assert.Equal(1.25, (double?)text["durationInSeconds"]);
        Assert.Equal(1, (int?)text["providerMetadata"]!["mumeai"]!["trace"]!["stage"]![0]);
        Assert.Contains("[\"word\",null]", host.Requests.Last().RawBody);
        Assert.DoesNotContain("ignored", host.Requests.Last().RawBody);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("mumeai/vendor/stt"), "model");
        form.Add(new StringContent("true"), "stream");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "sample.wav");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Mume);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(native));
        Assert.DoesNotContain("name=stream", host.Requests.Last().RawBody!.Replace("\"", "", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mume_video_jobs_preserve_frames_polling_metadata_and_inline_results()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/videos" => FixtureHost.Json("""{"id":"job-1","status":"queued","trace":{"stages":[1,null]}}"""),
            "/api/v1/videos/job-1" => Interlocked.Increment(ref polls) == 1
                ? FixtureHost.Json("""{"status":"running","progress":42}""")
                : FixtureHost.Json("""{"status":"completed","url":"https://media.example.com/out.mp4?sig=delivery-token","trace":{"stages":[2,null]}}"""),
            "/out.mp4?sig=delivery-token" => Binary("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"mumeai/vendor/Animate","prompt":"clouds","duration":4,"image":{"type":"file","data":"AQID","mediaType":"image/png"},
             "providerOptions":{"mumeai":{"trace":{"flag":true},"model":"ignore"}}}
            """, Mume);
        var submitted = await Read(start);
        var operation = (string)submitted["operation"]!;
        Assert.Equal("job-1", (string?)submitted["providerMetadata"]!["mumeai"]!["id"]);
        var sent = host.Requests.First().Body!;
        Assert.Equal("vendor/Animate", (string?)sent["model"]);
        Assert.Equal("first_frame", (string?)sent["frame_images"]![0]!["frame_type"]);
        Assert.Equal("data:image/png;base64,AQID", (string?)sent["frame_images"]![0]!["image_url"]!["url"]);
        Assert.True((bool?)sent["trace"]!["flag"]);
        Assert.StartsWith("mumeai/", operation);
        using var denied = await host.GetAsync($"/api/videos/{operation}", (Mume.Name, "other-key"));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Single(host.Requests);
        using var pending = await host.GetAsync($"/api/videos/{operation}", Mume);
        Assert.Equal(42, (int?)(await Read(pending))["providerMetadata"]!["mumeai"]!["progress"]);
        using var complete = await host.GetAsync($"/api/videos/{operation}", Mume);
        var result = await Read(complete);
        Assert.Equal("AQID", (string?)result["videos"]![0]!["data"]);
        Assert.Equal(2, (int?)result["providerMetadata"]!["mumeai"]!["trace"]!["stages"]![0]);
        Assert.DoesNotContain("delivery-token", result.ToJsonString());
        AssertNoCredentials(host.Requests.Last());
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddGeekAI().AddSailResearch().AddMumeAI().AddStreaikReferences(),
            additionalHttpClients: ["geekai", "sailresearch", "mumeai", "mumeai-assets"]);

    private static HttpResponseMessage Catalog() => FixtureHost.Json("""
        {"data":[{"id":"vendor/Model","name":"Mume Chat","context_length":4096,"pricing":{"prompt_per_million":2,"completion_per_million":4}},
                  {"id":"vendor/Animate","type":"video"},{"id":"vendor/Draw","type":"image"}]}
        """);

    private static (string Name, string Value) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;

    private static HttpResponseMessage Binary(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };

    private static HttpResponseMessage WithHeader(HttpResponseMessage response, string name, string value)
    {
        response.Headers.Add(name, value);
        return response;
    }

    private static void AssertNoCredentials(FixtureHost.UpstreamRequest request)
        => Assert.DoesNotContain(request.Headers, header => header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
            || header.Key.EndsWith("-Key", StringComparison.OrdinalIgnoreCase));

    private static JsonObject Turn(string route, string model, bool stream)
    {
        var request = JsonNode.Parse(route switch
        {
            Responses => """{"input":"hello"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""",
            Vercel => """{"id":"test","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"hello"}]}"""
        })!.AsObject();
        request["model"] = model;
        if (route != Vercel) request["stream"] = stream;
        return request;
    }
}
