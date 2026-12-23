using System.Net;
using System.IO.Compression;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Thaura;
using Streaik.Providers.Valyu;
using Streaik.Providers.VLMRun;

namespace Streaik.Gateway.Tests;

public sealed class ThauraValyuVLMRunTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Future = "{\"nested\":[false,null,9007199254740993]}";
    private static readonly (string, string) Thaura = ("X-Thaura-Key", "thaura-fixture");
    private static readonly (string, string) Valyu = ("X-Valyu-Key", "valyu-fixture");
    private static readonly (string, string) Vlm = ("X-VLMRun-Key", "vlmrun-fixture");

    [Fact]
    public async Task Discovery_keeps_separate_model_types_and_static_aliases()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" when request.Host == "backend.thaura.ai" => FixtureHost.Json("""{"data":[{"id":"thaura"},{"id":"thaura-transcribe"}]}"""),
            "/v1/openai/models" => FixtureHost.Json("""{"data":[{"id":"vendor/audio","task":"transcribe"},{"id":"vendor/chat"},{"id":"unavailable","task":"detect"}]}"""),
            "/v1/agent" => FixtureHost.Json("""[{"name":"document/extract","description":"Extract data"}]"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var unconfigured = await host.GetAsync("/v1/models");
        await GatewayTests.Success(unconfigured);
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Thaura, Valyu, Vlm);
        var models = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray()
            .ToDictionary(model => (string)model!["id"]!, model => (string?)model!["type"]);
        Assert.Equal("language", models["thaura/thaura"]);
        Assert.Equal("transcription", models["thaura/thaura-transcribe"]);
        Assert.Equal("language", models["valyu/deepresearch/max"]);
        Assert.Equal(8, models.Keys.Count(id => id.StartsWith("valyu/")));
        Assert.Equal("language", models["vlmrun/vlmrun-orion-2"]);
        Assert.Equal("language", models["vlmrun/vendor/chat"]);
        Assert.Equal("transcription", models["vlmrun/vendor/audio"]);
        Assert.Equal("language", models["vlmrun/agent/document/extract"]);
        Assert.DoesNotContain("vlmrun/unavailable", models.Keys);
        Assert.All(host.Requests, request => Assert.Equal(request.Host == "backend.thaura.ai" ? "Bearer thaura-fixture" : "Bearer vlmrun-fixture",
            request.Headers["Authorization"]));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task Thaura_selects_the_native_upstream_and_preserves_options(string route, bool stream)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("backend.thaura.ai", request.Host);
            Assert.Equal(route == Messages ? Messages : Chat, request.Path);
            if (route == Messages)
            {
                Assert.Equal("thaura-fixture", request.Headers["x-api-key"]);
                Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
                Assert.False(request.Headers.ContainsKey("Authorization"));
            }
            else Assert.Equal("Bearer thaura-fixture", request.Headers["Authorization"]);
            Assert.Equal("thaura", (string?)request.Body!["model"]);
            Assert.Equal(Future, request.Body["future_option"]!.ToJsonString());
            Assert.Null(request.Body["authorization"]);
            return FixtureHost.Reply(request);
        });
        using var result = await host.PostAsync(route, WithOptions(route, "thaura/thaura", "thaura", stream), Thaura, Valyu, Vlm);
        Assert.NotEmpty(await GatewayTests.Success(result));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Thaura_messages_keeps_images_pdfs_and_tool_definitions_native()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Messages, request.Path);
            var parts = request.Body!["messages"]![0]!["content"]!.AsArray();
            Assert.Equal("https://example.test/image.png", (string?)parts[1]!["source"]!["url"]);
            Assert.Equal("application/pdf", (string?)parts[2]!["source"]!["media_type"]);
            Assert.Equal("report.pdf", (string?)parts[2]!["title"]);
            Assert.True((bool?)request.Body["tools"]![0]!["future_tool_option"]);
            return FixtureHost.Reply(request);
        });
        using var response = await host.PostAsync(Messages, """
            {"model":"thaura/thaura","max_tokens":128,"messages":[{"role":"user","content":[
              {"type":"text","text":"Compare these"},
              {"type":"image","source":{"type":"url","url":"https://example.test/image.png"}},
              {"type":"document","source":{"type":"base64","media_type":"application/pdf","data":"AQID"},"title":"report.pdf"}
            ]}],"tools":[{"name":"compare","input_schema":{"type":"object"},"future_tool_option":true}]}
            """, Thaura);
        Assert.Contains("future_content", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Messages)]
    [InlineData(Responses)]
    [InlineData(Web)]
    public async Task Thaura_chat_routes_keep_mixed_attachments_in_their_original_turn(string route)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal(Chat, request.Path);
            var messages = request.Body!["messages"]!.AsArray();
            Assert.Equal(2, messages.Count);
            var parts = messages[0]!["content"]!.AsArray();
            Assert.Equal(new[] { "text", "image_url", "file", "input_audio", "text" }, parts.Select(part => (string?)part!["type"]));
            Assert.Equal("data:image/png;base64,AQID", (string?)parts[1]!["image_url"]!["url"]);
            Assert.Equal("data:text/plain;base64,AQID", (string?)parts[2]!["file"]!["file_data"]);
            Assert.Equal("notes.txt", (string?)parts[2]!["file"]!["filename"]);
            Assert.Equal("opus", (string?)parts[3]!["input_audio"]!["format"]);
            Assert.Equal("AQID", (string?)parts[3]!["input_audio"]!["data"]);
            Assert.DoesNotContain("base64", messages[1]!.ToJsonString());
            return FixtureHost.Reply(request);
        });
        var (key, parts, text) = route switch
        {
            Chat => ("content", """
                {"type":"text","text":"before"}, {"type":"image_url","image_url":{"url":"data:image/png;base64,AQID"}},
                {"type":"file","file":{"filename":"notes.txt","file_data":"data:text/plain;base64,AQID"}},
                {"type":"input_audio","input_audio":{"data":"AQID","format":"opus"}}, {"type":"text","text":"after"}
                """, "text"),
            Messages => ("content", """
                {"type":"text","text":"before"}, {"type":"image","source":{"type":"base64","media_type":"image/png","data":"AQID"}},
                {"type":"document","title":"notes.txt","source":{"type":"base64","media_type":"text/plain","data":"AQID"}},
                {"type":"document","source":{"type":"base64","media_type":"audio/opus","data":"AQID"}}, {"type":"text","text":"after"}
                """, "text"),
            Responses => ("content", """
                {"type":"input_text","text":"before"}, {"type":"input_image","image_url":"data:image/png;base64,AQID"},
                {"type":"input_file","filename":"notes.txt","file_data":"data:text/plain;base64,AQID"},
                {"type":"input_audio","audio_url":"data:audio/opus;base64,AQID"}, {"type":"input_text","text":"after"}
                """, "input_text"),
            _ => ("parts", """
                {"type":"text","text":"before"}, {"type":"file","mediaType":"image/png","url":"data:image/png;base64,AQID"},
                {"type":"file","filename":"notes.txt","mediaType":"text/plain","url":"data:text/plain;base64,AQID"},
                {"type":"file","mediaType":"audio/opus","url":"data:audio/opus;base64,AQID"}, {"type":"text","text":"after"}
                """, "text")
        };
        var body = $$"""
            {"model":"thaura/thaura","max_tokens":128,"{{(route == Responses ? "input" : "messages")}}":[
              {"role":"user","id":"first","{{key}}":[{{parts}}]},
              {"role":"user","id":"second","{{key}}":[{"type":"{{text}}","text":"Next turn"}]}
            ]}
            """;
        // Message IDs belong to the Vercel UI envelope, not to Responses or Messages.
        var payload = JsonNode.Parse(body)!.AsObject();
        if (route != Web)
            foreach (var turn in payload[route == Responses ? "input" : "messages"]!.AsArray()) turn!.AsObject().Remove("id");
        if (route is Responses or Web) payload.Remove("max_tokens");
        using var response = await host.PostAsync(route, payload.ToJsonString(), Thaura);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Web)]
    public async Task Thaura_search_option_is_opt_in_and_does_not_replace_functions(string route)
    {
        await using var host = await Start(FixtureHost.Reply);
        foreach (var enabled in new[] { false, true })
        {
            var body = GatewayTests.Request(route, "thaura/thaura", stream: route == Web);
            var options = new JsonObject();
            if (enabled) options["web_search_options"] = new JsonObject();
            if (route == Web) body["providerMetadata"] = new JsonObject { ["thaura"] = options };
            else body["thaura"] = options;
            body["tools"] = JsonNode.Parse(route switch
            {
                Chat => """[{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}]""",
                Responses => """[{"type":"function","name":"lookup","parameters":{"type":"object"}}]""",
                _ => """[{"name":"lookup","description":"Look it up","inputSchema":{"type":"object"}}]"""
            });
            using var response = await host.PostAsync(route, body.ToJsonString(), Thaura);
            await GatewayTests.Success(response);
            var sent = host.Requests.Last().Body!;
            Assert.Equal(enabled, sent["web_search_options"] is JsonObject { Count: 0 });
            Assert.Null(sent["thaura"]);
            Assert.Equal("lookup", (string?)Assert.Single(sent["tools"]!.AsArray())!["function"]!["name"]);
        }
    }

    [Fact]
    public async Task Thaura_does_not_fetch_unsupported_document_links()
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(Web, """
            {"model":"thaura/thaura","messages":[{"role":"user","id":"test","parts":[
                {"type":"file","mediaType":"application/pdf","url":"https://example.test/document.pdf"}
            ]}]}
            """, Thaura);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("text")]
    [InlineData("verbose_json")]
    public async Task Thaura_multipart_preserves_the_native_transcript_format(string format)
    {
        const string endpoint = "/v1/audio/transcriptions";
        const string json = """{"text":"hello","usage":{"type":"duration","seconds":2}}""";
        const string verbose = """{"text":"hello","language":"en","duration":2,"segments":[{"text":"hello","start":0,"end":2}]}""";
        await using var host = await Start(request =>
        {
            Assert.Equal(endpoint, request.Path);
            Assert.Equal("Bearer thaura-fixture", request.Headers["Authorization"]);
            Assert.DoesNotContain("thaura/thaura-transcribe", request.RawBody);
            Assert.Contains("thaura-transcribe", request.RawBody);
            Assert.Contains(format, request.RawBody);
            Assert.Contains("clip.m4a", request.RawBody);
            return format == "text" ? new(HttpStatusCode.OK) { Content = new StringContent("hello") }
                : FixtureHost.Json(format == "json" ? json : verbose);
        });
        using var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new("audio/mp4");
        using var form = new MultipartFormDataContent { { new StringContent("thaura/thaura-transcribe"), "model" },
            { file, "file", "clip.m4a" }, { new StringContent(format), "response_format" }, { new StringContent("en"), "language" } };
        using var response = await host.PostFormAsync(endpoint, form, Thaura);
        Assert.Equal(format switch { "json" => json, "verbose_json" => verbose, _ => "hello" }, await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Thaura_transcription_model_uses_multipart_from_api_chat_and_preserves_duration()
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.DoesNotContain("name=stream", request.RawBody);
            return FixtureHost.Json("""{"text":"hello from opus","usage":{"type":"duration","seconds":2}}""");
        });
        using var chat = await host.PostAsync(Web, """
            {"model":"thaura/thaura-transcribe","messages":[{"role":"user","id":"first","parts":[
              {"type":"file","filename":"clip.opus","mediaType":"audio/opus","url":"data:audio/opus;base64,AQID"}
            ]}]}
            """, Thaura);
        var wire = await GatewayTests.Success(chat);
        Assert.Contains("\"toolName\":\"transcribe_audio\"", wire);
        Assert.Contains("hello from opus", wire);
        using var sdk = await host.PostAsync("/api/transcriptions", """
            {"model":"thaura/thaura-transcribe","audio":"AQID","mediaType":"audio/opus"}
            """, Thaura);
        Assert.Equal(2, (double?)JsonNode.Parse(await GatewayTests.Success(sdk))!["durationInSeconds"]);
    }

    [Theory]
    [InlineData(Responses, false, "web")]
    [InlineData(Chat, true, "news")]
    [InlineData(Messages, false, "proprietary")]
    [InlineData(Web, true, "all")]
    public async Task Valyu_answer_streams_text_and_preserves_native_sources_and_usage(string route, bool stream, string searchType)
    {
        await using var host = await Start(request =>
        {
            Assert.Equal("api.valyu.ai", request.Host);
            Assert.Equal("/v1/answer", request.Path);
            Assert.Equal("valyu-fixture", request.Headers["X-API-Key"]);
            Assert.Equal(searchType, (string?)request.Body!["search_type"]);
            Assert.Equal(Future, request.Body["future_option"]!.ToJsonString());
            return FixtureHost.Sse("""{"search_results":[{"url":"https://example.test/source","title":"Evidence","native_score":23}]}""",
                """{"content":"Valyu result"}""", """{"ai_usage":{"input_tokens":4,"output_tokens":2},"native_result":{"v":[false,null]}}""", "[DONE]");
        });
        using var response = await host.PostAsync(route, WithOptions(route, $"valyu/answer/{searchType}", "valyu", stream), Valyu);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("Valyu result", wire);
        Assert.Contains("native_result", wire);
        Assert.Contains("native_score", wire);
    }

    [Theory]
    [InlineData("fast")]
    [InlineData("standard")]
    [InlineData("heavy")]
    [InlineData("max")]
    public async Task Valyu_research_polls_returns_inline_artifacts_and_cleans_up(string mode)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/deepresearch/tasks" => CreatedResearch(request),
            "/v1/deepresearch/tasks/task_1/status" => FixtureHost.Json("""{"status":"completed","output":{"answer":"report"},"pdf_url":"https://assets.example.test/report.pdf","future":{"value":null}}"""),
            "/report.pdf" => File(request, "application/pdf"),
            "/v1/deepresearch/tasks/task_1/delete" => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses, WithOptions(Responses, "valyu/deepresearch/" + mode, "valyu", false), Valyu);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("mcp_call", wire);
        Assert.Contains("AQID", wire);
        Assert.Equal("DELETE", host.Requests.Last().Method);

        HttpResponseMessage CreatedResearch(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal(mode, (string?)request.Body!["mode"]);
            Assert.Equal(Future, request.Body["future_option"]!.ToJsonString());
            return FixtureHost.Json("""{"deepresearch_id":"task_1","status":"queued"}""");
        }
    }

    [Theory]
    [InlineData("vlmrun-orion-2", "api.vlm.run", Chat)]
    [InlineData("vendor/chat", "gateway.vlm.run", "/v1/openai/chat/completions")]
    public async Task Vlmrun_dispatches_language_models_to_the_correct_native_host(string model, string upstream, string endpoint)
    {
        await using var host = await Start(request => request.Path == "/v1/openai/models"
            ? FixtureHost.Json("""{"data":[{"id":"vendor/chat","task":"chat"}]}""")
            : Check(request));
        using var response = await host.PostAsync(Chat, WithOptions(Chat, "vlmrun/" + model, "vlmrun", false), Vlm);
        await GatewayTests.Success(response);

        HttpResponseMessage Check(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal(upstream, request.Host);
            Assert.Equal(endpoint, request.Path);
            Assert.Equal("Bearer vlmrun-fixture", request.Headers["Authorization"]);
            Assert.Equal(model, (string?)request.Body!["model"]);
            Assert.Equal(Future, request.Body["future_option"]!.ToJsonString());
            return FixtureHost.Reply(request with { Path = Chat });
        }
    }

    [Theory]
    [InlineData(Responses, false)]
    [InlineData(Web, true)]
    [InlineData(Messages, false)]
    [InlineData(Chat, true)]
    public async Task Vlmrun_agent_uploads_privately_downloads_inline_and_ignores_delete_failure(string route, bool stream)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/files?purpose=assistants&generate_public_url=false" => Upload(request),
            "/v1/agent/execute" => Execute(request),
            "/v1/agent/executions/exec_1" => FixtureHost.Json("""{"id":"exec_1","status":"completed","response":{"text":"agent result"},"native_execution":{"value":null}}"""),
            "/v1/artifacts?execution_id=exec_1&limit=16" => FixtureHost.Json("""{"data":[{"object_id":"img_010203","filename":"result.png","future_inline":true}]}"""),
            "/v1/artifacts?execution_id=exec_1&object_id=img_010203" => new(HttpStatusCode.Redirect) { Headers = { Location = new("https://assets.example.test/result.png?credential=presigned") } },
            "/result.png?credential=presigned" => File(request, "image/png"),
            "/v1/files/owned_1" => new(HttpStatusCode.Forbidden),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = route switch
        {
            Responses => """{"model":"vlmrun/agent/document/extract","input":[{"role":"user","content":[{"type":"input_text","text":"Extract"},{"type":"input_file","file_data":"data:application/pdf;base64,AQID","filename":"upload.pdf"},{"type":"input_file","file_id":"caller_owned"}]}],"providerOptions":{"vlmrun":{"inputs":{"custom":[true,null]},"config":{"service_tier":"flex"},"name":"wrong"}}}""",
            Web => """{"model":"vlmrun/agent/document/extract","messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"Extract"},{"type":"file","mediaType":"application/pdf","filename":"upload.pdf","url":"data:application/pdf;base64,AQID"}]}],"providerMetadata":{"vlmrun":{"inputs":{"custom":[true,null]},"config":{"service_tier":"flex"},"name":"wrong"}}}""",
            Chat => """{"model":"vlmrun/agent/document/extract","stream":true,"messages":[{"role":"user","content":[{"type":"text","text":"Extract"},{"type":"file","file":{"file_data":"data:application/pdf;base64,AQID","filename":"upload.pdf"}}]}],"vlmrun":{"inputs":{"custom":[true,null]},"config":{"service_tier":"flex"},"name":"wrong"}}""",
            _ => """{"model":"vlmrun/agent/document/extract","max_tokens":256,"messages":[{"role":"user","content":[{"type":"text","text":"Extract"},{"type":"document","title":"upload.pdf","source":{"type":"base64","media_type":"application/pdf","data":"AQID"}}]}],"vlmrun":{"inputs":{"custom":[true,null]},"config":{"service_tier":"flex"},"name":"wrong"}}"""
        };
        using var response = await host.PostAsync(route, body, Vlm, Thaura);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("agent result", wire);
        Assert.Contains("download_file", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("native_execution", wire);
        if (route == Web && stream) Assert.Contains("\"providerExecuted\":true", wire);
        Assert.DoesNotContain("presigned", wire);
        Assert.DoesNotContain("Forbidden", wire);
        Assert.Equal("DELETE", host.Requests.Last().Method);
        Assert.DoesNotContain(host.Requests, request => request.Path.EndsWith("/caller_owned"));
        Assert.Equal(7, host.Requests.Count);

        static HttpResponseMessage Upload(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("Bearer vlmrun-fixture", request.Headers["Authorization"]);
            Assert.Contains("upload.pdf", request.RawBody);
            return FixtureHost.Json("""{"id":"owned_1","public_url":null}""");
        }
        HttpResponseMessage Execute(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("document/extract", (string?)request.Body!["name"]);
            Assert.Equal("flex", (string?)request.Body["config"]!["service_tier"]);
            Assert.Equal("[true,null]", request.Body["inputs"]!["custom"]!.ToJsonString());
            Assert.Equal("input_file", (string?)request.Body["inputs"]!["file"]!["type"]);
            Assert.Equal("owned_1", (string?)request.Body["inputs"]!["file"]!["file_id"]);
            if (route == Responses) Assert.Equal("caller_owned", (string?)request.Body["inputs"]!["file_2"]!["file_id"]);
            return FixtureHost.Json("""{"id":"exec_1","status":"enqueued"}""");
        }
    }

    private static HttpResponseMessage File(FixtureHost.UpstreamRequest request, string mime)
    {
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(request.Headers.ContainsKey("X-API-Key"));
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(mime) } } };
    }

    [Fact]
    public async Task Vlmrun_cleans_up_a_partial_upload_without_starting_an_agent()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/files?purpose=assistants&generate_public_url=false" when request.RawBody?.Contains("first.pdf") == true => FixtureHost.Json("""{"id":"first"}"""),
            "/v1/files?purpose=assistants&generate_public_url=false" => new(HttpStatusCode.UnprocessableEntity),
            "/v1/files/first" => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(Responses, """
            {"model":"vlmrun/agent/extract","input":[{"role":"user","content":[
              {"type":"input_file","file_data":"data:application/pdf;base64,AQID","filename":"first.pdf"},
              {"type":"input_file","file_data":"data:application/pdf;base64,AQID","filename":"second.pdf"}]}]}
            """, Vlm);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(new[] { "POST", "POST", "DELETE" }, host.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task Vlmrun_attempts_cleanup_when_a_client_cancels_the_run()
    {
        TaskCompletionSource polled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource deleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await Start(request => request.Path switch
        {
            "/v1/files?purpose=assistants&generate_public_url=false" => FixtureHost.Json("""{"id":"owned"}"""),
            "/v1/agent/execute" => FixtureHost.Json("""{"id":"running","status":"enqueued"}"""),
            "/v1/agent/executions/running" => Signal(polled, FixtureHost.Json("""{"id":"running","status":"running"}""")),
            "/v1/files/owned" => Signal(deleted, new(HttpStatusCode.Forbidden)),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, Responses) { Content = new StringContent("""
            {"model":"vlmrun/agent/extract","input":[{"role":"user","content":[
              {"type":"input_file","file_data":"data:application/pdf;base64,AQID","filename":"cancel.pdf"}]}]}
            """, System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Add(Vlm.Item1, Vlm.Item2);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var call = host.Client.SendAsync(request, cancellation.Token);
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var unused = await call; });
        await deleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        static HttpResponseMessage Signal(TaskCompletionSource seen, HttpResponseMessage response)
        {
            seen.TrySetResult();
            return response;
        }
    }

    [Theory]
    [InlineData(Web, true)]
    [InlineData(Chat, false)]
    [InlineData(Messages, false)]
    [InlineData(Responses, true)]
    public async Task Orion_downloads_only_referenced_session_artifacts(string route, bool stream)
    {
        await using var host = await Start(request => request.Path switch
        {
            Chat when stream => FixtureHost.Sse(
                """{"id":"c1","session_id":"orion-1","model":"vlmrun-orion-2","choices":[{"index":0,"delta":{"content":"Artifact: img_01"}}]}""",
                """{"id":"c1","model":"vlmrun-orion-2","choices":[{"index":0,"delta":{"content":"0203"},"finish_reason":"stop"}]}""", "[DONE]"),
            Chat => FixtureHost.Json("""{"id":"c1","session_id":"orion-1","model":"vlmrun-orion-2","choices":[{"index":0,"message":{"role":"assistant","content":"Artifact: img_010203"},"finish_reason":"stop"}]}"""),
            "/v1/artifacts?session_id=orion-1&object_id=img_010203" => new(HttpStatusCode.OK)
                { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } } },
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "vlmrun/vlmrun-orion-2", stream).ToJsonString(), Vlm);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("AQID", wire);
        Assert.Contains("download_file", wire);
        if (route == Web) Assert.Contains("\"providerExecuted\":true", wire);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task Vlmrun_transcription_keeps_native_multipart_fields_and_emulates_streams()
    {
        await using var host = await Start(request =>
        {
            if (request.Path == "/v1/openai/models") return FixtureHost.Json("""{"data":[{"id":"vendor/audio","task":"transcribe"}]}""");
            Assert.Equal("/v1/openai/audio/transcriptions", request.Path);
            Assert.Equal("gateway.vlm.run", request.Host);
            Assert.Equal("Bearer vlmrun-fixture", request.Headers["Authorization"]);
            Assert.DoesNotContain("name=stream", request.RawBody);
            Assert.Contains("vendor/audio", request.RawBody);
            return FixtureHost.Json("""{"text":"transcribed audio","language":"en","duration":1.2,"future_transcript":{"nested":[false,null]}}""");
        });
        using var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new("audio/wav");
        using var form = new MultipartFormDataContent { { new StringContent("vlmrun/vendor/audio"), "model" }, { audio, "file", "clip.wav" }, { new StringContent("true"), "stream" } };
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Vlm);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(native));
        using var sdk = await host.PostAsync("/api/transcriptions", """
            {"model":"vlmrun/vendor/audio","audio":"AQID","mediaType":"audio/wav","providerOptions":{"vlmrun":{"future_option":{"items":[true,null]}}}}
            """, Vlm);
        Assert.Contains("future_transcript", await GatewayTests.Success(sdk));
        Assert.Contains("{\"items\":[true,null]}", host.Requests.Last().RawBody);
        using var chat = await host.PostAsync(Responses, """
            {"model":"vlmrun/vendor/audio","input":[{"role":"user","content":[{"type":"input_file","file_data":"data:audio/wav;base64,AQID","filename":"clip.wav"}]}]}
            """, Vlm);
        Assert.Contains("transcribed audio", await GatewayTests.Success(chat));
    }

    [Fact]
    public async Task Vlmrun_lists_and_downloads_the_current_skill_without_forwarding_credentials()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/skills?limit=1000&offset=0&grouped=true" => FixtureHost.Json("""[{"id":"extract","name":"extract-invoice","skill_version":2}]"""),
            "/v1/skills/extract" => FixtureHost.Json("""{"id":"extract","name":"extract-invoice","skill_version":2}"""),
            "/v1/skills/extract/download" => FixtureHost.Json("""{"download_url":"https://assets.example.test/skill.zip"}"""),
            "/skill.zip" => SkillZip(request),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var skills = await host.GetAsync("/v1/skills", Vlm);
        Assert.Contains("vlmrun/extract", await GatewayTests.Success(skills));
        using var versions = await host.GetAsync("/v1/skills/vlmrun/extract/versions", Vlm);
        Assert.Contains("\"version\":\"2\"", await GatewayTests.Success(versions));
        using var old = await host.GetAsync("/v1/skills/vlmrun/extract/versions/1/content", Vlm);
        Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        using var file = await host.GetAsync("/v1/skills/vlmrun/extract/versions/2/content", Vlm);
        file.EnsureSuccessStatusCode();
        using var bundle = new ZipArchive(await file.Content.ReadAsStreamAsync());
        Assert.Equal("extract-invoice/SKILL.md", Assert.Single(bundle.Entries).FullName);

        static HttpResponseMessage SkillZip(FixtureHost.UpstreamRequest request)
        {
            Assert.False(request.Headers.ContainsKey("Authorization"));
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            using (var markdown = new StreamWriter(zip.CreateEntry("original/SKILL.md").Open()))
                markdown.Write("---\nname: extract-invoice\ndescription: Read invoice data.\n---\nUse the selected source.");
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(memory.ToArray()) };
        }
    }

    private static string WithOptions(string route, string model, string provider, bool stream)
    {
        var body = GatewayTests.Request(route, model, stream);
        var options = JsonNode.Parse($$"""{"future_option":{{Future}},"authorization":"wrong"}""");
        if (route == Web) body["providerMetadata"] = new JsonObject { [provider] = options };
        else body[provider] = options;
        return body.ToJsonString();
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> upstream)
        => FixtureHost.StartAsync(upstream, configure: services => services.AddThaura().AddValyu().AddVLMRun(),
            additionalHttpClients: ["thaura", "valyu", "valyu-assets", "vlmrun", "vlmrun-assets"]);
}
