using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Streaik.Providers.Fal;
using Streaik.Providers.Runware;
using Streaik.Providers.TerminalSkills;

namespace Streaik.Gateway.Tests;

public sealed class FalRunwareTerminalSkillsTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private static readonly (string, string) Fal = ("X-Fal-Key", "fixture-fal"), Runware = ("X-Runware-Key", "fixture-runware"),
        Terminal = ("X-TerminalSkills-Key", "fixture-terminal");

    [Fact]
    public async Task Discovery_keeps_native_ids_and_separate_model_types()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.fal.ai" => FalModels(request),
            "api.runware.ai" => RunwareModels(request),
            _ => throw new InvalidOperationException(request.Host)
        });
        using var unscoped = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var result = await host.GetAsync("/v1/models", Fal, Runware);
        var models = (await Json(result))["data"]!.AsArray();
        Assert.Contains(models, model => (string?)model?["id"] == "fal/vendor/one" && (string?)model?["name"] == "Fal One");
        Assert.Single(models, model => (string?)model?["id"] == "fal/vendor/two");
        Assert.Equal(new[] { "image", "video" }, models.Where(model => (string?)model?["id"] == "runware/acme:multi@1")
            .Select(model => (string?)model?["type"]).Order().ToArray());
        Assert.DoesNotContain(models, model => (string?)model?["id"] == "runware/acme:private@1");
        Assert.Equal(2, host.Requests.Count(request => request.Host == "api.fal.ai"));
    }

    [Theory]
    [InlineData(Chat, false, Chat)]
    [InlineData(Chat, true, Chat)]
    [InlineData(Responses, false, Responses)]
    [InlineData(Responses, true, Responses)]
    [InlineData(Messages, false, Chat)]
    [InlineData(Messages, true, Chat)]
    [InlineData(Vercel, true, Chat)]
    public async Task Fal_uses_native_text_or_the_chat_bridge_with_scoped_options(string route, bool stream, string upstream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("fal.run", request.Host);
            Assert.Equal("/openrouter/router/openai" + upstream[3..], request.Path);
            Assert.Equal("Key " + Fal.Item2, request.Headers["Authorization"]);
            Assert.Equal("vendor/model", (string?)request.Body!["model"]);
            Assert.Equal("[null,3]", request.Body["future"]!["array"]!.ToJsonString());
            Assert.Null(request.Body["api_key"]);
            Assert.Null(request.Body["fal"]);
            return FixtureHost.Reply(request with { Path = upstream });
        });
        using var response = await host.PostAsync(route, Turn(route, "fal/vendor/model", "fal", stream), Fal);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route is Chat or Responses or Vercel) Assert.Contains("future_response", wire);
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Runware_text_uses_its_native_chat_endpoint(string route, bool stream)
    {
        await using var host = await Start(request => request.Path == "/v1/" ? RunwareModels(request) :
            Auth(request, "Bearer " + Runware.Item2, () =>
            {
                Assert.Equal(Chat, request.Path);
                Assert.Equal("acme:chat@1", (string?)request.Body!["model"]);
                Assert.Equal("[null,3]", request.Body["future"]!["array"]!.ToJsonString());
                return FixtureHost.Reply(request);
            }));
        using var response = await host.PostAsync(route, Turn(route, "runware/acme:chat@1", "runware", stream), Runware);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (route == Vercel) Assert.Contains("future_response", wire);
    }

    [Fact]
    public async Task Runware_images_merge_native_fields_and_inline_assets_without_leaking_signed_urls()
    {
        await using var host = await Start(request =>
        {
            if (request.Host == "cdn.example")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } } };
            }
            var task = OnlyTask(request, "imageInference");
            Assert.Equal("runway:edit@1", (string?)task["model"]);
            Assert.Equal("repaint", (string?)task["positivePrompt"]);
            Assert.Equal(512, (int?)task["width"]);
            Assert.Equal("data:image/png;base64,AQID", (string?)task["inputs"]!["referenceImages"]![0]!["image"]);
            Assert.Equal("img1", (string?)task["inputs"]!["referenceImages"]![0]!["tag"]);
            Assert.Equal("[null,3]", task["inputs"]!["native"]!.ToJsonString());
            return Result(task, """
                {"imageURL":"https://cdn.example/output.png?signature=private","future":{"args":[false,null]},"api_key":"omit-me"}
                """);
        });
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"runware/runway:edit@1","prompt":"repaint","size":"512x768","images":[{"image_url":"data:image/png;base64,AQID"}],
             "runware":{"taskUUID":"fake","model":"wrong","inputs":{"native":[null,3]}}}
            """, Runware);
        var output = await Json(edit);
        Assert.Equal("AQID", (string?)output["data"]![0]!["b64_json"]);
        Assert.Equal("[false,null]", output["providerMetadata"]!["runware"]!["data"]![0]!["future"]!["args"]!.ToJsonString());
        Assert.DoesNotContain("signature=private", output.ToJsonString());
        Assert.DoesNotContain("omit-me", output.ToJsonString());
    }

    [Fact]
    public async Task Runware_media_chat_and_speech_use_the_existing_wire_formats()
    {
        await using var host = await Start(request =>
        {
            var task = request.Body!.AsArray()[0]!;
            return (string?)task["taskType"] switch
            {
                "modelSearch" => RunwareModels(request),
                "imageInference" => Result(OnlyTask(request, "imageInference"), """{"imageBase64Data":"AQID","trace":{"image":true}}"""),
                "audioInference" => Audio(request),
                _ => throw new InvalidOperationException(request.Body.ToJsonString())
            };
        });
        using var image = await host.PostAsync(Vercel, Turn(Vercel, "runware/acme:image@1", "runware", true), Runware);
        var chat = await GatewayTests.Success(image);
        Assert.Contains("AQID", chat);
        Assert.Contains("trace", chat);
        using var audio = await host.PostAsync("/api/speech", """
            {"model":"runware/acme:voice@1","text":"test","outputFormat":"wav","providerOptions":{"runware":{"speech":{"style":{"a":[null,true]}}}}}
            """, Runware);
        var speech = await GatewayTests.Success(audio);
        Assert.Contains("AQID", speech);
        Assert.Contains("waveform", speech);
        using var sse = await host.PostAsync("/v1/audio/speech", """
            {"model":"runware/acme:voice@1","input":"test","response_format":"wav","stream_format":"sse",
             "runware":{"speech":{"style":{"a":[null,true]}}}}
            """, Runware);
        var speechEvents = await GatewayTests.Success(sse);
        Assert.Contains("speech.audio.delta", speechEvents);
        Assert.Contains("speech.audio.done", speechEvents);
    }

    [Fact]
    public async Task Runware_video_polls_the_original_uuid_and_preserves_job_metadata()
    {
        Guid started = default;
        var polls = 0;
        await using var host = await Start(request =>
        {
            if (request.Body!.AsArray().Count > 1) return RunwareModels(request);
            if ((string?)request.Body[0]!["taskType"] == "videoInference")
            {
                var task = OnlyTask(request, "videoInference");
                started = Guid.Parse((string)task["taskUUID"]!);
                Assert.Equal("async", (string?)task["deliveryMethod"]);
                Assert.Equal(24, (int?)task["fps"]);
                Assert.True((bool?)task["providerSettings"]!["future"]!["on"]);
                return Result(task, """{"status":"queued","position":2}""");
            }
            var poll = OnlyTask(request, "getResponse");
            Assert.Equal(started, Guid.Parse((string)poll["taskUUID"]!));
            return ++polls == 1 ? Result(poll, """{"status":"processing","progress":{"percent":50}}""")
                : Result(poll, """{"status":"success","videoBase64Data":"AQID","cost":0.125,"diagnostics":[null,3]}""");
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"runware/acme:video@1","prompt":"waves","fps":24,
             "providerOptions":{"runware":{"providerSettings":{"future":{"on":true}},"deliveryMethod":"sync"}}}
            """, Runware);
        var receipt = await Json(start);
        Assert.Equal(2, (int?)receipt["providerMetadata"]!["runware"]!["data"]![0]!["position"]);
        var path = "/api/videos/" + (string?)receipt["operation"];
        using var pending = await host.GetAsync(path, Runware);
        Assert.Contains("percent", await GatewayTests.Success(pending));
        using var completed = await host.GetAsync(path, Runware);
        var video = await Json(completed);
        Assert.Equal("AQID", (string?)video["videos"]![0]!["data"]);
        Assert.Equal("[null,3]", video["providerMetadata"]!["runware"]!["data"]![0]!["diagnostics"]!.ToJsonString());
        using var rejected = await host.PostAsync(Messages, Turn(Messages, "runware/acme:video@1", "runware", false), Runware);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
    }

    [Fact]
    public async Task Terminal_Skills_lists_versions_and_delivers_a_safe_manifest_through_existing_routes()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("terminalskills.io", request.Host);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.False(request.Headers.ContainsKey(Terminal.Item1));
            return request.Path switch
            {
                "/api/v1/skills?page=1&limit=100" => FixtureHost.Json("""{"data":[{"slug":"write-note","name":"Notes","version":"2.1.0"}],"pagination":{"hasMore":true}}"""),
                "/api/v1/skills?page=2&limit=100" => FixtureHost.Json("""{"data":[{"slug":"write-note"},{"slug":"review"}],"pagination":{"hasMore":false}}"""),
                "/api/v1/skills/write-note" => FixtureHost.Json("""
                    {"success":true,"data":{"slug":"write-note","name":"Notes","description":"A note skill","version":"2.1.0","tags":["test"],
                      "future":{"array":[null,3]},"apiKey":"omit-me","bodyMarkdown":"---\nname: not-the-manifest\n---\n# Take notes\n"}}
                    """),
                _ => throw new InvalidOperationException(request.Path)
            };
        });
        using var listing = await host.GetAsync("/v1/skills", Terminal);
        var skills = (await Json(listing))["data"]!.AsArray();
        Assert.Single(skills, skill => (string?)skill?["id"] == "terminalskills/write-note");
        Assert.Contains(skills, skill => (string?)skill?["id"] == "terminalskills/review");
        using var versions = await host.GetAsync("/v1/skills/terminalskills/write-note/versions", Terminal);
        Assert.Equal("2.1.0", (string?)(await Json(versions))["data"]![0]!["version"]);
        using var archive = await host.GetAsync("/v1/skills/terminalskills/write-note/versions/2.1.0/content", Terminal);
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        using var zip = new ZipArchive(new MemoryStream(await archive.Content.ReadAsByteArrayAsync()));
        var entry = Assert.Single(zip.Entries);
        Assert.Equal("write-note/SKILL.md", entry.FullName);
        using var reader = new StreamReader(entry.Open());
        var manifest = await reader.ReadToEndAsync();
        Assert.Contains("terminalskills-raw", manifest);
        Assert.Contains("future", manifest);
        Assert.Contains("[null,3]", manifest);
        Assert.Contains("# Take notes", manifest);
        Assert.DoesNotContain("omit-me", manifest);
        Assert.DoesNotContain("not-the-manifest", manifest);
        using var unavailable = await host.GetAsync("/v1/skills/terminalskills/write-note/versions/1.0.0/content", Terminal);
        Assert.Equal(HttpStatusCode.NotFound, unavailable.StatusCode);
    }

    private static HttpResponseMessage Audio(FixtureHost.UpstreamRequest request)
    {
        var task = OnlyTask(request, "audioInference");
        Assert.Equal("test", (string?)task["speech"]!["text"]);
        Assert.Equal("[null,true]", task["speech"]!["style"]!["a"]!.ToJsonString());
        return Result(task, """{"audioDataURI":"data:audio/wav;base64,AQID","waveform":{"future":3}}""");
    }

    private static HttpResponseMessage FalModels(FixtureHost.UpstreamRequest request) => Auth(request, "Key " + Fal.Item2, () => request.Path switch
    {
        "/v1/models" => FixtureHost.Json("""{"models":[{"endpoint_id":"vendor/one","metadata":{"display_name":"Fal One"}}],"has_more":true,"next_cursor":"a+b &"}"""),
        "/v1/models?cursor=a%2Bb%20%26" => FixtureHost.Json("""{"models":[{"endpoint_id":"vendor/one"},{"endpoint_id":"vendor/two"}],"has_more":false}"""),
        _ => throw new InvalidOperationException(request.Path)
    });

    private static HttpResponseMessage RunwareModels(FixtureHost.UpstreamRequest request) => Auth(request, "Bearer " + Runware.Item2, () =>
    {
        Assert.Equal("/v1/", request.Path);
        var tasks = request.Body!.AsArray();
        Assert.Equal(4, tasks.Count);
        var data = new JsonArray();
        foreach (var task in tasks.Reverse())
        {
            Assert.Equal("modelSearch", (string?)task!["taskType"]);
            var results = (string?)task["search"] switch
            {
                "ai" => """[{"air":"acme:chat@1","private":false,"capabilities":["io:text-to-text"]}]""",
                "tts" => """[{"air":"acme:voice@1","private":false,"capabilities":["io:text-to-audio"]}]""",
                "video" => """[{"air":"acme:video@1","private":false,"capabilities":["io:text-to-video"]},{"air":"acme:multi@1","private":false,"capabilities":["io:text-to-video"]}]""",
                "image" => """[{"air":"acme:image@1","private":false,"capabilities":["io:text-to-image"]},{"air":"acme:multi@1","private":false,"capabilities":["io:text-to-image"]},{"air":"acme:private@1","private":true,"capabilities":["io:text-to-image"]}]""",
                _ => throw new InvalidOperationException(task.ToJsonString())
            };
            data.Add(new JsonObject { ["taskType"] = "modelSearch", ["taskUUID"] = task["taskUUID"]!.DeepClone(), ["results"] = JsonNode.Parse(results) });
        }
        return FixtureHost.Json(new JsonObject { ["data"] = data }.ToJsonString());
    });

    private static JsonNode OnlyTask(FixtureHost.UpstreamRequest request, string type)
    {
        Assert.Equal("Bearer " + Runware.Item2, request.Headers["Authorization"]);
        Assert.Equal("/v1/", request.Path);
        var task = Assert.Single(request.Body!.AsArray())!;
        Assert.Equal(type, (string?)task["taskType"]);
        Assert.True(Guid.TryParse((string?)task["taskUUID"], out _));
        return task;
    }

    private static HttpResponseMessage Result(JsonNode task, string json)
    {
        var row = JsonNode.Parse(json)!.AsObject();
        row["taskUUID"] = task["taskUUID"]!.DeepClone();
        row["taskType"] = task["taskType"]!.DeepClone();
        return FixtureHost.Json(new JsonObject { ["data"] = new JsonArray(row) }.ToJsonString());
    }

    private static HttpResponseMessage Auth(FixtureHost.UpstreamRequest request, string value, Func<HttpResponseMessage> response)
    {
        Assert.Equal(value, request.Headers["Authorization"]);
        return response();
    }

    private static string Turn(string route, string model, string provider, bool stream)
    {
        var request = JsonNode.Parse(route switch
        {
            Responses => """{"input":"test"}""",
            Messages => """{"messages":[{"role":"user","content":"test"}],"max_tokens":32}""",
            Vercel => """{"id":"turn","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"test"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"test"}]}"""
        })!.AsObject();
        request["model"] = model;
        var options = JsonNode.Parse("""{"future":{"array":[null,3]},"model":"wrong","stream":false,"api_key":"local-only"}""");
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [provider] = options };
        else { request["stream"] = stream; request[provider] = options; }
        return request.ToJsonString();
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddFal().AddRunware().AddTerminalSkills().AddStreaikReferences(),
            additionalHttpClients: ["fal", "fal-catalog", "runware", "runware-assets", "terminalskills"]);

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
