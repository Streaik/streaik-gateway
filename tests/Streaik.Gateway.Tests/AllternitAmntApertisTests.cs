using System.Net;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class AllternitAmntApertisTests
{
    private static readonly (string, string) Allternit = ("X-Allternit-Key", "test-allternit-key");
    private static readonly (string, string) Amnt = ("X-Amnt-Key", "test-amnt-key");
    private static readonly (string, string) Apertis = ("X-Apertis-Key", "test-apertis-key");
    private const string Future = """{"nested":[false,7,null]}""";
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";

    [Fact]
    public async Task Discovers_provider_models_using_scoped_credentials_and_pagination()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/agents?limit=100" => FixtureHost.Json("""{"data":[{"id":"a1","name":"Research"}],"has_more":true}"""),
            "/v1/agents?limit=100&after=a1" => FixtureHost.Json("""{"data":[{"id":"a2"}],"has_more":false}"""),
            "/api/v1/agents?limit=100&offset=0" => FixtureHost.Json("""{"agents":[{"agent":"acme/writer","name":"Writer","connector":"custom"}],"total":1}"""),
            "/v1/models" => FixtureHost.Json("""[{"id":"vendor/Model","owned_by":"vendor"},{"id":"text-embedding-3-small"},{"id":"veo_3_1"}]"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        await GatewayTests.Success(anonymous);
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Allternit, Amnt, Apertis);
        var models = (await Body(response))["data"]!.AsArray().ToDictionary(item => (string)item!["id"]!);
        Assert.Equal("Research", (string?)models["allternit/a1"]!["name"]);
        Assert.True(models.ContainsKey("allternit/a2"));
        Assert.True(models.ContainsKey("amnt/agents/acme/writer"));
        Assert.Equal("image", (string?)models["amnt/svg/vectorize"]!["type"]);
        Assert.True(models.ContainsKey("apertis/vendor/Model:web"));
        Assert.Equal("embedding", (string?)models["apertis/text-embedding-3-small"]!["type"]);
        Assert.Equal("video", (string?)models["apertis/veo_3_1"]!["type"]);
        Assert.Equal("Veo 2 Fast Components", (string?)models["apertis/veo2-fast-components"]!["name"]);
        Assert.All(host.Requests, r => Assert.Equal($"Bearer {(r.Host switch { "api.allternit.com" => Allternit.Item2, "www.amnt.io" => Amnt.Item2, _ => Apertis.Item2 })}",
            r.Headers["Authorization"]));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task Allternit_preserves_metadata_and_resumes_the_existing_conversation(string route, bool stream)
    {
        await using var host = await Start(AllternitReply);
        using var response = await host.PostAsync(route, Turn(route, "allternit/a1", stream, "allternit",
            """{"conversation_id":"conv","future":{"nested":[false,7,null]},"stream":false}"""), Allternit);
        var body = await GatewayTests.Success(response);
        Assert.Contains("Allternit reply", body);
        Assert.Contains("conversation_id", body);
        Assert.Contains(Future, body);
        Assert.DoesNotContain(Allternit.Item2, body);
        if (route == Chat) Assert.DoesNotContain("\"tool_calls\"", body);
        var requests = host.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Equal("/v1/conversations/conv", requests[0].Path);
        var turn = requests[1];
        Assert.Equal("/v1/conversations/conv/messages", turn.Path);
        Assert.Equal("work", (string?)turn.Body!["content"]);
        Assert.Equal(Future, turn.Body["future"]!.ToJsonString());
        Assert.Equal(stream, (bool?)turn.Body["stream"]);
        Assert.Null(turn.Body["conversation_id"]);
        if (route == Web)
        {
            Assert.Contains("tool-output-error", body);
            Assert.Contains("tool-output-available", body);
            Assert.Contains("\"providerExecuted\":true", body);
            Assert.Contains("\"finishReason\":\"stop\"", body);
        }
        if (stream && route == Messages) Assert.Contains("mcp_tool_result", body);
    }

    [Fact]
    public async Task Allternit_creates_conversations_with_native_metadata_and_rejects_a_mismatched_agent()
    {
        await using var host = await Start(r => r.Path == "/v1/conversations/wrong" ? FixtureHost.Json("""{"id":"wrong","agent_id":"a2"}""") : AllternitReply(r));
        using var created = await host.PostAsync(Responses, Turn(Responses, "allternit/a1", false, "allternit", $$"""{"metadata":{{Future}}}"""), Allternit);
        Assert.Equal("conv", (string?)(await Body(created))["providerMetadata"]!["allternit"]!["conversation_id"]);
        Assert.Equal(Future, host.Requests.First().Body!["metadata"]!.ToJsonString());
        using var wrong = await host.PostAsync(Responses, Turn(Responses, "allternit/a1", false, "allternit", """{"conversation_id":"wrong"}"""), Allternit);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Allternit_does_not_report_a_successful_finish_on_an_error_or_truncated_stream(bool error)
    {
        await using var host = await Start(r => r.Path.EndsWith("/messages", StringComparison.Ordinal)
            ? NamedEvents("event: message.delta\ndata: {\"delta\":\"partial\"}\n\n" + (error ? "event: error\ndata: {}\n\n" : ""))
            : AllternitReply(r));
        using var response = await host.PostAsync(Web, Turn(Web, "allternit/a1", true, "allternit", "{}"), Allternit);
        var result = await GatewayTests.Success(response);
        Assert.Contains("partial", result);
        Assert.Contains("\"type\":\"error\"", result);
        Assert.DoesNotContain("\"finishReason\":\"stop\"", result);
        Assert.Equal(1, host.Requests.Count(r => r.Path.EndsWith("/messages", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Web, true)]
    public async Task Amnt_maps_each_agent_run_once_and_keeps_receipts_and_files(string route, bool stream)
    {
        await using var host = await Start(r => r.Path == "/api/v1/run" ? FixtureHost.Json($$"""
            {"success":true,"credits_used":2,"receipt":{"details":{{Future}} },"output":{"text":"Amnt reply","images":["https://www.amnt.io/s/example.png"]} }
            """) : throw new InvalidOperationException(r.Path));
        using var response = await host.PostAsync(route, Turn(route, "amnt/agents/acme/writer", stream, "amnt", "{}", $$"""{"details":{{Future}}}"""), Amnt);
        var result = await GatewayTests.Success(response);
        Assert.Contains("Amnt reply", result);
        Assert.Contains("credits_used", result);
        Assert.Contains(Future, result);
        var run = Assert.Single(host.Requests);
        Assert.Equal("/api/v1/run", run.Path);
        Assert.Equal("acme/writer", (string?)run.Body!["agent"]);
        Assert.Equal(Future, run.Body["input"]!["details"]!.ToJsonString());
        if (route == Web)
        {
            Assert.Contains("\"type\":\"file\"", result);
            Assert.Contains("\"providerExecuted\":true", result);
        }
    }

    [Fact]
    public async Task Amnt_svg_generation_and_vectorization_keep_png_and_raw_receipt_without_forwarding_credentials_to_delivery()
    {
        await using var host = await Start(r => r.Path == "/s/example.png" ? Binary("image/png") : FixtureHost.Json($$"""
            {"files":{"png":"https://www.amnt.io/s/example.png","svg":"https://www.amnt.io/s/example.svg"},"receipt":{{Future}}}
            """));
        using var generation = await host.PostAsync("/v1/images/generations", $$"""
            {"model":"amnt/amnt-svg-1.1","prompt":"a square","amnt":{"future":{{Future}}},"stream":true}
            """, Amnt);
        var generated = await GatewayTests.Success(generation);
        Assert.Contains("image_generation.completed", generated);
        Assert.Contains("AQID", generated);
        Assert.Contains("example.svg", generated);

        using var edit = await host.PostAsync("/v1/images/edits", """
            {"model":"amnt/svg/vectorize","prompt":"trace","images":[{"image_url":"https://example.test/icon.png"}]}
            """, Amnt);
        Assert.Equal("AQID", (string?)(await Body(edit))["data"]![0]!["b64_json"]);
        var gen = Assert.Single(host.Requests, r => r.Path == "/api/v1/svg/generate");
        Assert.Equal(Future, gen.Body!["future"]!.ToJsonString());
        Assert.Null(gen.Body["stream"]);
        Assert.Equal("https://example.test/icon.png", (string?)Assert.Single(host.Requests, r => r.Path == "/api/v1/svg/vectorize").Body!["image"]);
        Assert.All(host.Requests.Where(r => r.Path == "/s/example.png"), request => Assert.False(request.Headers.ContainsKey("Authorization")));
    }

    [Theory]
    [InlineData(Chat, Chat, false)]
    [InlineData(Chat, Chat, true)]
    [InlineData(Responses, Responses, false)]
    [InlineData(Responses, Responses, true)]
    [InlineData(Messages, Messages, false)]
    [InlineData(Messages, Messages, true)]
    [InlineData(Web, Responses, true)]
    public async Task Apertis_uses_native_text_protocols_and_forwards_nested_options(string route, string upstream, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        using var response = await host.PostAsync(route, Turn(route, "apertis/vendor/Model", stream, "apertis",
            $$"""{"future_option":{{Future}},"model":"ignored","stream":false}"""), Apertis, ("anthropic-version", "2023-06-01"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal(upstream, sent.Path);
        Assert.Equal("api.apertis.ai", sent.Host);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.Equal(Future, sent.Body["future_option"]!.ToJsonString());
        Assert.Equal(stream, sent.Stream);
        Assert.Equal($"Bearer {Apertis.Item2}", sent.Headers["Authorization"]);
        if (route == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Apertis_embeddings_reranking_speech_and_translations_use_existing_media_contracts()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/embeddings" => FixtureHost.Json("""{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.5]}],"model":"embed"}"""),
            "/v1/rerank" => FixtureHost.Json($$"""{"results":[{"index":0,"relevance_score":0.5}],"future":{{Future}}}"""),
            "/v1/audio/speech" => Binary("audio/mpeg"),
            "/v1/audio/translations" => FixtureHost.Json($$"""{"text":"hello","future":{{Future}}}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var embedding = await host.PostAsync("/v1/embeddings", """{"model":"apertis/embed","input":"hi"}""", Apertis);
        Assert.Equal(.5, (double)(await Body(embedding))["data"]![0]!["embedding"]![0]!);
        using var rank = await host.PostAsync("/api/rerank", $$"""
            {"model":"apertis/rerank","query":"hi","documents":{"type":"text","values":["hi"]},"providerOptions":{"apertis":{"future":{{Future}} } } }
            """, Apertis);
        Assert.Equal(Future, (await Body(rank))["providerMetadata"]!["apertis"]!["future"]!.ToJsonString());
        Assert.Equal(Future, Assert.Single(host.Requests, r => r.Path == "/v1/rerank").Body!["future"]!.ToJsonString());
        using var speech = await host.PostAsync("/v1/audio/speech", """{"model":"apertis/tts-1","voice":"nova","input":"hello"}""", Apertis);
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        using var translation = await host.PostAsync("/api/transcriptions", $$"""
            {"model":"apertis/whisper-1/translate","audio":"AQID","mediaType":"audio/wav","providerOptions":{"apertis":{"future":{{Future}} } } }
            """, Apertis);
        Assert.Equal("hello", (string?)(await Body(translation))["text"]);
        var translated = Assert.Single(host.Requests, r => r.Path == "/v1/audio/translations");
        Assert.Contains("whisper-1", translated.RawBody!);
        Assert.Contains(Future, translated.RawBody!);
    }

    [Fact]
    public async Task Apertis_batch_image_edit_and_transcription_keep_legacy_streaming_behavior()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/images/edits" => FixtureHost.Json($$"""{"created":1,"data":[{"b64_json":"AQID"}],"future":{{Future}}}"""),
            "/v1/audio/transcriptions" => FixtureHost.Json("""{"text":"hello"}"""),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var edit = await host.PostAsync("/v1/images/edits", $$"""
            {"model":"apertis/gpt-image-1","prompt":"edit","images":[{"image_url":"data:image/png;base64,AQID"}],"stream":true,"apertis":{"future":{{Future}} } }
            """, Apertis);
        var result = await GatewayTests.Success(edit);
        Assert.Contains("image_edit.completed", result);
        Assert.Contains(Future, result);
        Assert.Contains(Future, Assert.Single(host.Requests, r => r.Path == "/v1/images/edits").RawBody!);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("apertis/whisper-1"), "model");
        form.Add(new StringContent("true"), "stream");
        using var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new("audio/wav");
        form.Add(audio, "file", "clip.wav");
        using var transcription = await host.PostFormAsync("/v1/audio/transcriptions", form, Apertis);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(transcription));
        Assert.DoesNotContain("name=stream", Assert.Single(host.Requests, r => r.Path == "/v1/audio/transcriptions").RawBody!);
    }

    [Theory]
    [InlineData("veo3", "/v1/video/create", "/v1/video/query?id=job")]
    [InlineData("veo_3_1", "/v1/videos", "/v1/videos/job")]
    public async Task Apertis_routes_veo_variants_to_the_matching_poll_and_download(string model, string start, string poll)
    {
        await using var host = await Start(r => r.Path == start ? FixtureHost.Json("""{"id":"job","status":"queued"}""")
            : r.Path == poll ? FixtureHost.Json($$"""{"status":"completed","video_url":"https://cdn.example.test/out.mp4?signature=private","future":{{Future}}}""")
            : r.Host == "cdn.example.test" ? Binary("video/mp4") : throw new InvalidOperationException(r.Path));
        using var created = await host.PostAsync("/api/videos", $$"""
            {"model":"apertis/{{model}}","prompt":"pan","image":{"type":"file","data":"AQID","mediaType":"image/png"},"providerOptions":{"apertis":{"future":{{Future}} } } }
            """, Apertis);
        var operation = (string?)(await Body(created))["operation"];
        Assert.NotNull(operation);
        using var status = await host.GetAsync($"/api/videos/{operation}", Apertis);
        var completed = await Body(status);
        Assert.Equal("AQID", (string?)completed["videos"]![0]!["data"]);
        Assert.Equal(Future, completed["providerMetadata"]!["apertis"]!["future"]!.ToJsonString());
        Assert.DoesNotContain("signature=private", completed.ToJsonString());
        var submit = Assert.Single(host.Requests, r => r.Path == start);
        Assert.Contains(Future, submit.RawBody!);
        Assert.False(Assert.Single(host.Requests, r => r.Host == "cdn.example.test").Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Apertis_preserves_url_in_native_images_and_inlines_for_the_sdk()
    {
        const string url = "https://cdn.example.test/generated.png";
        await using var host = await Start(r => r.Host == "cdn.example.test" ? Binary("image/png") : FixtureHost.Json($$"""
            {"created":1,"data":[{"url":"{{url}}","diagnostic":{{Future}} }]}
            """));
        using var native = await host.PostAsync("/v1/images/generations", """
            {"model":"apertis/dall-e-3","prompt":"test","response_format":"url"}
            """, Apertis);
        Assert.Equal(url, (string?)(await Body(native))["data"]![0]!["url"]);
        Assert.DoesNotContain(host.Requests, r => r.Host == "cdn.example.test");
        using var sdk = await host.PostAsync("/api/images", """{"model":"apertis/dall-e-3","prompt":"test"}""", Apertis);
        var result = await Body(sdk);
        Assert.Equal("data:image/png;base64,AQID", (string?)result["images"]![0]);
        Assert.Equal(Future, result["providerMetadata"]!["apertis"]!["data"]![0]!["diagnostic"]!.ToJsonString());
        Assert.False(Assert.Single(host.Requests, r => r.Host == "cdn.example.test").Headers.ContainsKey("Authorization"));
    }

    private static HttpResponseMessage AllternitReply(FixtureHost.UpstreamRequest request) => request.Path switch
    {
        "/v1/agents/a1/conversations" or "/v1/conversations/conv" => FixtureHost.Json("""{"id":"conv","agent_id":"a1"}"""),
        "/v1/conversations/conv/messages" when request.Stream => NamedEvents($$"""
            event: tool.started
            data: {"tool_call_id":"call_1","name":"lookup","input":{"q":"a"} }

            event: tool.completed
            data: {"tool_call_id":"call_1","name":"lookup","output":{{Future}}}

            event: tool.failed
            data: {"tool_call_id":"call_2","name":"other","error":"failed"}

            event: message.delta
            data: {"delta":"Allternit reply"}

            event: message.completed
            data: {"id":"m1","status":"completed","conversation_id":"conv","content":"Allternit reply","tokens_in":2,"tokens_out":3,"future":{{Future}}}

            """ + "\n"),
        "/v1/conversations/conv/messages" => FixtureHost.Json($$"""
            {"id":"m1","status":"completed","conversation_id":"conv","content":"Allternit reply","tokens_in":2,"tokens_out":3,"future":{{Future}},"api_key":"{{Allternit.Item2}}"}
            """),
        _ => throw new InvalidOperationException(request.Path)
    };

    private static string Turn(string route, string model, bool stream, string provider, string native, string text = "work")
    {
        var body = JsonNode.Parse(route switch
        {
            Responses => """{"input":"placeholder"}""",
            Messages => """{"max_tokens":32,"messages":[{"role":"user","content":"placeholder"}]}""",
            Web => """{"messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"placeholder"}]}]}""",
            _ => """{"messages":[{"role":"user","content":"placeholder"}]}"""
        })!.AsObject();
        if (route == Responses) body["input"] = text;
        else if (route == Web) body["messages"]![0]!["parts"]![0]!["text"] = text;
        else body["messages"]![0]!["content"] = text;
        body["model"] = model;
        if (route == Web) body["providerMetadata"] = new JsonObject { [provider] = JsonNode.Parse(native) };
        else { body[provider] = JsonNode.Parse(native); body["stream"] = stream; }
        return body.ToJsonString();
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddStreaikReferences(), allternitAmntApertis: true);

    private static HttpResponseMessage NamedEvents(string text) => new(HttpStatusCode.OK)
        { Content = new StringContent(text, System.Text.Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage Binary(string mime)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        response.Content.Headers.ContentType = new(mime);
        return response;
    }

    private static async Task<JsonNode> Body(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
}
