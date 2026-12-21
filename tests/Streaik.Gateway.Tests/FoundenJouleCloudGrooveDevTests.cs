using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Providers.GrooveDev;
using Streaik.Providers.JouleCloud;

namespace Streaik.Gateway.Tests;

public sealed class FoundenJouleCloudGrooveDevTests
{
    private const string Responses = "/v1/responses", Chat = "/v1/chat/completions", Messages = "/v1/messages", Vercel = "/api/chat";
    private static readonly (string, string) Founden = ("X-Founden-Key", "founden-fixture"),
        Joule = ("X-JouleCloud-Key", "joule-fixture"), Groove = ("X-GrooveDev-Key", "groove-fixture");
    private const string Models = """
        {"data":[{"id":"joulecloud/team/Model","context_length":8192},{"id":"paint","task":"text-to-image"},
          {"id":"speak","type":"tts"},{"id":"listen","type":"asr"},{"id":"embed","type":"embeddings"},
          {"id":"disabled","active":false}]}
        """;

    [Fact]
    public async Task Models_are_keyed_classified_and_use_native_ids()
    {
        await using var host = await Start(request => request.Host == "api.greenjoules.cloud" ? FixtureHost.Json(Models) : FixtureHost.Reply(request));
        using var anonymous = await host.GetAsync("/v1/models");
        var noKey = await GatewayTests.Success(anonymous);
        Assert.DoesNotContain("joulecloud/", noKey);
        Assert.DoesNotContain("founden/", noKey);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Founden, Joule, Groove);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("agent", (string?)models["founden/builds"]!["tags"]![0]);
        Assert.Equal(8192, (int?)models["joulecloud/team/Model"]!["context_window"]);
        foreach (var (id, type) in new[] { ("auto", "language"), ("team/Model", "language"), ("paint", "image"), ("speak", "speech"),
            ("listen", "transcription"), ("embed", "embedding") })
            Assert.Equal(type, (string?)models["joulecloud/" + id]!["type"]);
        Assert.False(models.ContainsKey("joulecloud/disabled"));
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.greenjoules.cloud", "/v1/models", "Bearer joule-fixture"), (sent.Host, sent.Path, sent.Headers["Authorization"]));
    }

    [Fact]
    public async Task Founden_resumes_a_build_without_gateway_state_and_keeps_raw_results()
    {
        await using var host = await Start(BuildReply);
        using var start = await host.PostAsync(Responses, """
            {"model":"founden/builds","input":"Build the sample page","founden":{"company_id":"co-1","settings":{"MixedCase":[9007199254740993,null]},"prompt":"ignored"}}
            """, Founden);
        var result = await Body(start);
        var receipt = result["output"]!.AsArray().Single(item => (string?)item!["type"] == "mcp_call");
        Assert.Equal("founden_build_execution", (string?)receipt!["name"]);
        var metadata = result["providerMetadata"]!["founden"]!;
        Assert.Equal("running", (string?)metadata["status"]);
        Assert.Equal(9007199254740993L, (long?)metadata["raw"]!["data"]!["future"]![0]);
        Assert.Equal("2", (string?)metadata["headers"]!["X-Credits-Used"]);
        Assert.DoesNotContain("founden-fixture", result.ToJsonString());

        using var message = await host.PostAsync(Responses, new JsonObject { ["model"] = "founden/builds", ["stream"] = true,
            ["input"] = new JsonArray(receipt.DeepClone(), JsonNode.Parse("""{"role":"user","content":"Add a footer"}""")) }.ToJsonString(), Founden);
        var frames = await GatewayTests.Success(message);
        Assert.Equal("build-1", (string?)GatewayTests.Part(frames, "response.completed")["response"]!["providerMetadata"]!["founden"]!["execution_id"]);

        using var status = await host.PostAsync(Responses, """{"model":"founden/builds","input":"Check","founden":{"action":"status","execution_id":"build-1"}}""", Founden);
        Assert.Equal("status", (string?)(await Body(status))["providerMetadata"]!["founden"]!["action"]);
        using var stop = await host.PostAsync(Responses, """{"model":"founden/builds","input":"Stop","founden":{"action":"stop","execution_id":"build-1"}}""", Founden);
        Assert.Equal("stop", (string?)(await Body(stop))["providerMetadata"]!["founden"]!["action"]);

        Assert.Collection(host.Requests,
            request => { Assert.Equal(("POST", "/v1/builds"), (request.Method, request.Path)); Assert.Equal("Build the sample page", (string?)request.Body!["prompt"]);
                Assert.Equal("co-1", (string?)request.Body["company_id"]); Assert.Equal(9007199254740993L, (long?)request.Body["settings"]!["MixedCase"]![0]); },
            request => { Assert.Equal(("POST", "/v1/builds/build-1/message"), (request.Method, request.Path)); Assert.Equal("Add a footer", (string?)request.Body!["prompt"]); Assert.Null(request.Body["execution_id"]); },
            request => { Assert.Equal(("GET", "/v1/builds/build-1"), (request.Method, request.Path)); Assert.Null(request.RawBody); },
            request => { Assert.Equal(("POST", "/v1/builds/build-1/stop"), (request.Method, request.Path)); Assert.Null(request.RawBody); });
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Founden_bridges_build_results_and_can_continue_using_native_history(string route, bool stream)
    {
        await using var host = await Start(BuildReply);
        var payload = GatewayTests.Request(route, "founden/builds", stream);
        using var first = await host.PostAsync(route, payload.ToJsonString(), Founden);
        var wire = await GatewayTests.Success(first);
        Assert.Contains("Build acknowledged", wire);
        Assert.Contains("founden_build_execution", wire);
        Assert.Contains("9007199254740993", wire);
        var history = payload["messages"]!.AsArray();
        if (route == Vercel)
        {
            var result = GatewayTests.Part(wire, "tool-output-available");
            history.Add(new JsonObject { ["id"] = "assistant", ["role"] = "assistant", ["parts"] = new JsonArray(new JsonObject
            {
                ["type"] = "tool-founden_build_execution", ["toolCallId"] = result["toolCallId"]!.DeepClone(),
                ["output"] = result["output"]!.DeepClone(), ["state"] = "output-available", ["providerExecuted"] = true,
                ["input"] = new JsonObject()
            }) });
        }
        else if (route == Chat)
        {
            var receipt = stream ? GatewayTests.StreamParts(wire).Select(part => part["choices"]?[0]?["delta"]?["founden"]).First(item => item is not null)
                : JsonNode.Parse(wire)!["choices"]![0]!["message"]!["founden"];
            history.Add(new JsonObject { ["role"] = "assistant", ["content"] = "Build acknowledged", ["founden"] = receipt!.DeepClone() });
        }
        else
        {
            var blocks = stream ? GatewayTests.StreamParts(wire).Where(frame => (string?)frame["type"] == "content_block_start")
                .Select(frame => frame["content_block"]).Where(block => (string?)block?["type"] is "mcp_tool_use" or "mcp_tool_result").ToArray()
                : JsonNode.Parse(wire)!["content"]!.AsArray().Where(block => (string?)block?["type"] is "mcp_tool_use" or "mcp_tool_result").ToArray();
            Assert.Equal(2, blocks.Length);
            history.Add(new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(blocks.Select(block => block?.DeepClone()).ToArray()) });
        }
        var next = history[0]!.DeepClone();
        if (route == Vercel) { next["id"] = "next"; next["parts"]![0]!["text"] = "Continue"; }
        else next["content"] = "Continue";
        history.Add(next);
        using var second = await host.PostAsync(route, payload.ToJsonString(), Founden);
        Assert.Contains("Build acknowledged", await GatewayTests.Success(second));
        Assert.Equal("/v1/builds/build-1/message", host.Requests.Last().Path);
        Assert.Equal("Continue", (string?)host.Requests.Last().Body!["prompt"]);
    }

    [Theory]
    [InlineData("{\"action\":\"status\"}")]
    [InlineData("{\"action\":\"stop\",\"execution_id\":\"../other\"}")]
    [InlineData("{\"action\":\"message\",\"execution_id\":\"build-1\",\"company_id\":\"other\"}")]
    public async Task Founden_rejects_invalid_operation_without_contacting_upstream(string options)
    {
        await using var host = await Start(BuildReply);
        using var response = await host.PostAsync(Responses, $$"""{"model":"founden/builds","input":"go","founden":{{options}} }""", Founden);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task JouleCloud_uses_native_chat_and_passes_through_only_selected_options(string route, bool stream)
    {
        await using var host = await Start(JouleReply);
        var input = GatewayTests.Request(route, "joulecloud/auto", stream);
        var options = JsonNode.Parse("""{"custom":{"MixedCase":[9007199254740993,null]},"model":"wrong","stream":false,"authorization":"wrong"}""")!;
        if (route == Vercel) input["providerMetadata"] = new JsonObject { ["joulecloud"] = options, ["other"] = new JsonObject { ["leak"] = true } };
        else input["providerOptions"] = new JsonObject { ["joulecloud"] = options, ["other"] = new JsonObject { ["leak"] = true } };
        using var response = await host.PostAsync(route, input.ToJsonString(), Founden, Joule);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains("future_response", wire);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.greenjoules.cloud", Chat, "Bearer joule-fixture"), (sent.Host, sent.Path, sent.Headers["Authorization"]));
        Assert.Equal("auto", (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"]);
        Assert.Equal(9007199254740993L, (long?)sent.Body["custom"]!["MixedCase"]![0]);
        Assert.Null(sent.Body["providerOptions"]);
        Assert.Null(sent.Body["authorization"]);
        Assert.Null(sent.Body["leak"]);
    }

    [Fact]
    public async Task JouleCloud_embeddings_and_media_keep_native_options_and_results()
    {
        await using var host = await Start(JouleReply);
        using var embed = await host.PostAsync("/api/embeddings", """
            {"model":"joulecloud/embed","values":["test"],"providerOptions":{"joulecloud":{"native":{"tag":[1,null]},"model":"wrong"}}}
            """, Joule);
        Assert.Contains("future", await GatewayTests.Success(embed));
        using var image = await host.PostAsync("/v1/images/generations", """
            {"model":"joulecloud/paint","prompt":"draw","stream":true,"n":2,"joulecloud":{"native":{"tag":[1,null]},"prompt":"wrong"}}
            """, Joule);
        var frames = GatewayTests.StreamParts(await GatewayTests.Success(image)).ToArray();
        Assert.Equal(2, frames.Length);
        Assert.All(frames, frame => Assert.Equal(1, (int?)frame["providerMetadata"]!["joulecloud"]!["future"]![0]));
        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"joulecloud/paint","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}]}
            """, Joule);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"joulecloud/speak","text":"say this","providerOptions":{"joulecloud":{"voice":"alloy","native":{"tag":[1,null]}}}}
            """, Joule);
        var audio = await Body(speech);
        Assert.Equal("AQID", (string?)audio["audio"]!["base64"]);
        Assert.Contains("speech-id", audio.ToJsonString());
        using var transcript = await host.PostAsync("/api/transcriptions", """
            {"model":"joulecloud/listen","audio":"AQID","mediaType":"audio/wav","providerOptions":{"joulecloud":{"native":{"tag":[1,null]},"model":"wrong"}}}
            """, Joule);
        var transcription = await Body(transcript);
        Assert.Equal("heard", (string?)transcription["text"]);
        Assert.Equal(9007199254740993L, (long?)transcription["providerMetadata"]!["joulecloud"]!["future"]![0]);
        Assert.Collection(host.Requests,
            r => { Assert.Equal("/v1/embeddings", r.Path); CheckOptions(r, "embed"); },
            r => { Assert.Equal("/v1/images/generations", r.Path); CheckOptions(r, "paint"); Assert.Null(r.Body!["stream"]); Assert.Equal("draw", (string?)r.Body["prompt"]); },
            r => { Assert.Equal("/v1/audio/speech", r.Path); CheckOptions(r, "speak"); Assert.Equal("alloy", (string?)r.Body!["voice"]); },
            r => { Assert.Equal("/v1/audio/transcriptions", r.Path); Assert.Contains("filename=audio.wav", r.RawBody); Assert.Contains("name=native", r.RawBody); Assert.Contains("{\"tag\":[1,null]}", r.RawBody); });

        static void CheckOptions(FixtureHost.UpstreamRequest request, string model)
        {
            Assert.Equal(model, (string?)request.Body!["model"]);
            Assert.Equal(1, (int?)request.Body["native"]!["tag"]![0]);
        }
    }

    [Fact]
    public async Task JouleCloud_native_audio_passthrough_and_unsupported_stream_modes()
    {
        await using var host = await Start(JouleReply);
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"joulecloud/speak","input":"test","voice":"alloy","joulecloud":{"native":[true,null]}}
            """, Joule);
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        Assert.Equal("audio/mpeg", speech.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());

        using var form = Form(stream: false);
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", form, Joule);
        Assert.Equal(9007199254740993L, (long?)(await Body(transcript))["future"]![0]);

        using var streamingSpeech = await host.PostAsync("/v1/audio/speech", """
            {"model":"joulecloud/speak","input":"test","voice":"alloy","stream_format":"sse"}
            """, Joule);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, streamingSpeech.StatusCode);
        using var streamingForm = Form(stream: true);
        using var streamingTranscript = await host.PostFormAsync("/v1/audio/transcriptions", streamingForm, Joule);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, streamingTranscript.StatusCode);
        Assert.Collection(host.Requests,
            r => Assert.True((bool?)r.Body!["native"]![0]),
            r => { Assert.Contains("name=native", r.RawBody); Assert.Contains("{\"value\":[true,null]}", r.RawBody); Assert.Contains("\r\nlisten\r\n", r.RawBody); });

        static MultipartFormDataContent Form(bool stream)
        {
            var form = new MultipartFormDataContent();
            form.Add(new StringContent("joulecloud/listen"), "model");
            form.Add(new StringContent("""{"native":{"value":[true,null]},"model":"wrong"}"""), "joulecloud");
            if (stream) form.Add(new StringContent("true"), "stream");
            var file = new ByteArrayContent([1, 2, 3]);
            file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(file, "file", "sample.wav");
            return form;
        }
    }

    [Fact]
    public async Task JouleCloud_routes_catalog_media_on_chat_even_without_hint_in_model_id()
    {
        await using var host = await Start(JouleReply);
        using var speech = await host.PostAsync(Chat, """
            {"model":"joulecloud/speak","messages":[{"role":"user","content":"go"}],"joulecloud":{"voice":"alloy","native":[1,null]}}
            """, Joule);
        Assert.Contains("AQID", await GatewayTests.Success(speech));
        using var transcript = await host.PostAsync(Chat, """
            {"model":"joulecloud/listen","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"format":"wav","data":"AQID"}}]}]}
            """, Joule);
        Assert.Contains("heard", await GatewayTests.Success(transcript));
        using var image = await host.PostAsync(Vercel, """
            {"model":"joulecloud/paint","messages":[{"role":"user","id":"u","parts":[{"type":"text","text":"draw"}]}],"providerMetadata":{"joulecloud":{"native":[1,null]}}}
            """, Joule);
        Assert.Contains("AQID", await GatewayTests.Success(image));
        Assert.Equal(new[] { "/v1/audio/speech", "/v1/audio/transcriptions", "/v1/images/generations" },
            host.Requests.Where(r => r.Method == "POST").Select(r => r.Path));
        Assert.Equal(1, (int?)host.Requests.Last().Body!["native"]![0]);
    }

    [Fact]
    public async Task GrooveDev_lists_read_only_skills_and_packages_latest_or_native_version_without_sending_the_key()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/api/v1/skills" => FixtureHost.Json("""
                {"skills":[{"id":"Write_Note","name":"Write note","description":"A description","version":"2.1.0","created_at":"2026-01-02T00:00:00Z","future":{"value":9007199254740993}},
                {"id":"write_note","name":"duplicate"},{"id":"../unsafe"}]}
                """),
            "/api/v1/skills/Write_Note/content" => FixtureHost.Json("""
                {"id":"Write_Note","content":"---\nname: native\n---\n# Original body\n","custom":{"values":[null,true]},"api_key":"should-not-appear"}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var missing = await host.GetAsync("/v1/skills/groovedev/Write_Note/content");
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Empty(host.Requests);
        using var list = await host.GetAsync("/v1/skills", Groove);
        var skill = Assert.Single((await Body(list))["data"]!.AsArray());
        Assert.Equal("groovedev/Write_Note", (string?)skill!["id"]);
        Assert.Equal("latest", (string?)skill["default_version"]);
        using var versions = await host.GetAsync("/v1/skills/groovedev/Write_Note/versions", Groove);
        Assert.Equal("latest", (string?)Assert.Single((await Body(versions))["data"]!.AsArray())!["version"]);
        foreach (var suffix in new[] { "/content", "/versions/latest/content", "/versions/2.1.0/content" })
        {
            using var content = await host.GetAsync("/v1/skills/groovedev/Write_Note" + suffix, Groove);
            Assert.Equal(HttpStatusCode.OK, content.StatusCode);
            using var zip = new ZipArchive(new MemoryStream(await content.Content.ReadAsByteArrayAsync()));
            var entry = Assert.Single(zip.Entries);
            Assert.Equal("write-note/SKILL.md", entry.FullName);
            using var reader = new StreamReader(entry.Open());
            var manifest = await reader.ReadToEndAsync();
            Assert.Contains("# Original body", manifest);
            Assert.Contains("9007199254740993", manifest);
            Assert.DoesNotContain("should-not-appear", manifest);
        }
        using var unavailable = await host.GetAsync("/v1/skills/groovedev/Write_Note/versions/1.0.0/content", Groove);
        Assert.Equal(HttpStatusCode.NotFound, unavailable.StatusCode);
        Assert.Equal(4, host.Requests.Count);
        Assert.All(host.Requests, request => { Assert.Equal("docs.groovedev.ai", request.Host); Assert.False(request.Headers.ContainsKey("Authorization")); });
    }

    private static HttpResponseMessage BuildReply(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("suprsonic.ai", request.Host);
        Assert.Equal("Bearer founden-fixture", request.Headers["Authorization"]);
        Assert.False(request.Stream);
        var response = FixtureHost.Json("""
            {"success":true,"data":{"execution_id":"build-1","status":"running","message":"Build acknowledged","stream_url":"https://suprsonic.ai/events/build-1","future":[9007199254740993,null]},"metadata":{"request_id":"build-request","api_key":"founden-fixture"}}
            """);
        response.Headers.Add("X-Credits-Used", "2");
        return response;
    }

    private static HttpResponseMessage JouleReply(FixtureHost.UpstreamRequest request)
    {
        Assert.Equal("api.greenjoules.cloud", request.Host);
        Assert.Equal("Bearer joule-fixture", request.Headers["Authorization"]);
        return request.Path switch
        {
            "/v1/models" => FixtureHost.Json(Models),
            Chat => FixtureHost.Reply(request),
            "/v1/embeddings" => FixtureHost.Json("""{"data":[{"index":0,"object":"embedding","embedding":[0.5]}],"usage":{"prompt_tokens":2,"total_tokens":2},"future":[1,null]}"""),
            "/v1/images/generations" => FixtureHost.Json((int?)request.Body?["n"] == 2
                ? """{"data":[{"b64_json":"AQID"},{"b64_json":"BAUG"}],"future":[1,null]}"""
                : """{"data":[{"b64_json":"AQID"}],"future":[1,null]}"""),
            "/v1/audio/speech" => Audio(),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"heard","segments":[{"text":"heard","start":0.25,"end":1.0}],"future":[9007199254740993,null]}"""),
            _ => throw new InvalidOperationException(request.Path)
        };
    }

    private static HttpResponseMessage Audio()
    {
        var result = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        result.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        result.Headers.Add("X-Request-Id", "speech-id");
        return result;
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddFounden().AddJouleCloud().AddGrooveDev(),
            additionalHttpClients: ["founden", "joulecloud", "joulecloud-assets", "groovedev"]);

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
