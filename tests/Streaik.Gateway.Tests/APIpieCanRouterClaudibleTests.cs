using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Streaik.Gateway.Tests;

public sealed class APIpieCanRouterClaudibleTests
{
    private static readonly (string, string) Pie = ("x-apipie-key", "pie-key");
    private static readonly (string, string) Can = ("x-canrouter-key", "can-key");
    private static readonly (string, string) Claude = ("x-claudible-key", "claudible-key");

    [Fact]
    public async Task Catalog_keeps_native_model_ids_types_and_pricing()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/models", request.Path);
            return request.Host switch
            {
                "apipie.ai" => FixtureHost.Json("""{"data":[{"id":"vendor/whisper"},{"id":"vendor/flux-pro"}]}"""),
                "api.canrouter.ai" => FixtureHost.Json("""
                    {"data":[{"id":"vendor/rank","name":"Rank","type":"reranking","max_output_tokens":123,"pricing":{"input":"0.00001","output":0.00002}}]}
                    """),
                "claudible.io" => FixtureHost.Json("""{"data":[{"id":"vendor/claude","display_name":"Claude Fixture"}]}"""),
                _ => throw new InvalidOperationException(request.Host)
            };
        }, apiPieCanRouterClaudible: true);
        using var response = await host.GetAsync("/v1/models", Pie, Can, Claude);
        var data = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        Assert.Equal("transcription", (string?)Model("apipie/vendor/whisper")["type"]);
        Assert.Equal("image", (string?)Model("apipie/vendor/flux-pro")["type"]);
        Assert.Equal(123, (int?)Model("canrouter/vendor/rank")["max_tokens"]);
        Assert.Equal(0.00001m, (decimal?)Model("canrouter/vendor/rank")["pricing"]!["input"]);
        Assert.Equal("Claude Fixture", (string?)Model("claudible/vendor/claude")["name"]);
        Assert.Equal(3, host.Requests.Count);

        JsonNode Model(string id) => Assert.Single(data, item => (string?)item?["id"] == id)!;
    }

    [Theory]
    [InlineData("/v1/messages", false)]
    [InlineData("/v1/chat/completions", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/api/chat", true)]
    public async Task Claudible_uses_native_messages_across_contracts(string path, bool stream)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("claudible.io", request.Host);
            Assert.Equal("/v1/messages", request.Path);
            Assert.Equal("claudible-key", request.Headers["x-api-key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));
            Assert.Equal(path == "/v1/messages" ? "custom-version" : "2023-06-01", request.Headers["anthropic-version"]);
            Assert.Equal(stream, request.Stream);
            Assert.Equal("vendor/Claude", (string?)request.Body!["model"]);
            if (path == "/v1/messages")
            {
                Assert.Equal("beta-test", request.Headers["anthropic-beta"]);
                Assert.Equal(3, (int?)request.Body["future"]!["level"]);
                Assert.Null(request.Body["x-api-key"]);
                Assert.Null(request.Body["claudible"]);
            }
            return FixtureHost.Reply(request);
        }, apiPieCanRouterClaudible: true);
        var request = path switch
        {
            "/v1/messages" => """{"model":"claudible/vendor/Claude","messages":[{"role":"user","content":"hello"}],"max_tokens":32,"claudible":{"future":{"level":3},"model":"wrong","x-api-key":"wrong"}}""",
            "/v1/chat/completions" => """{"model":"claudible/vendor/Claude","messages":[{"role":"user","content":"hello"}],"stream":true}""",
            "/v1/responses" => """{"model":"claudible/vendor/Claude","input":"hello"}""",
            _ => """{"model":"claudible/vendor/Claude","id":"chat","messages":[{"id":"user","role":"user","parts":[{"type":"text","text":"hello"}]}]}"""
        };
        using var response = await host.PostAsync(path, request, path == "/v1/messages"
            ? [Claude, ("anthropic-version", "custom-version"), ("anthropic-beta", "beta-test")] : [Claude]);
        Assert.Contains("hello", await GatewayTests.Success(response));
        Assert.Single(host.Requests);
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"messages":[{"role":"user","content":"hello"}]}""", "[DONE]")]
    [InlineData("/v1/responses", """{"input":"hello"}""", "response.completed")]
    [InlineData("/v1/messages", """{"max_tokens":32,"messages":[{"role":"user","content":"hello"}]}""", "message_stop")]
    public async Task CanRouter_keeps_native_text_streams(string path, string json, string terminal)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("api.canrouter.ai", request.Host);
            Assert.Equal(path, request.Path);
            Assert.Equal("Bearer can-key", request.Headers["Authorization"]);
            Assert.Equal("vendor/Text", (string?)request.Body!["model"]);
            Assert.Equal(5, (int?)request.Body["routing"]!["priority"]);
            Assert.True(request.Stream);
            Assert.Null(request.Body["canrouter"]);
            return FixtureHost.Reply(request);
        }, apiPieCanRouterClaudible: true);
        var request = JsonNode.Parse(json)!.AsObject();
        request["model"] = "canrouter/vendor/Text";
        request["stream"] = true;
        request["canrouter"] = JsonNode.Parse("""{"routing":{"priority":5},"model":"wrong","stream":false}""");
        using var response = await host.PostAsync(path, request.ToJsonString(), Can);
        var output = await GatewayTests.Success(response);
        Assert.Contains("hello", output);
        Assert.Contains(terminal, output);
        if (path != "/v1/messages") Assert.Contains("future_response", output);
    }

    [Fact]
    public async Task APIpie_uses_chat_bridge_and_flattens_raw_options()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("apipie.ai", request.Host);
            Assert.Equal("/v1/chat/completions", request.Path);
            Assert.Equal("Bearer pie-key", request.Headers["Authorization"]);
            Assert.Equal("vendor/Text", (string?)request.Body!["model"]);
            Assert.Equal("primary", (string?)request.Body["routing"]!["strategy"]);
            Assert.Null(request.Body["authorization"]);
            return FixtureHost.Reply(request);
        }, apiPieCanRouterClaudible: true);
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"apipie/vendor/Text","input":"hello","apipie":{"routing":{"strategy":"primary"},"authorization":"wrong"}}
            """, Pie);
        Assert.Contains("output_text", await GatewayTests.Success(response));
    }

    [Fact]
    public async Task APIpie_image_edit_uploads_source_and_streams_completed_image_with_metadata()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("apipie.ai", request.Host);
            Assert.Equal("Bearer pie-key", request.Headers["Authorization"]);
            if (request.Path == "/urlshare")
            {
                Assert.Contains("name=file", request.RawBody);
                return FixtureHost.Json("""{"url":"https://cdn.example.com/input.png"}""");
            }
            Assert.Equal("/v1/images/generations", request.Path);
            Assert.Equal("flux-pro", (string?)request.Body!["model"]);
            Assert.Equal("https://cdn.example.com/input.png", (string?)request.Body["image"]);
            Assert.Equal(19, (int?)request.Body["seed"]);
            Assert.Null(request.Body["stream"]);
            return FixtureHost.Json("""{"created":123,"data":[{"b64_json":"AQID","diagnostic":{"job":"abc"}}]}""");
        }, apiPieCanRouterClaudible: true);
        using var response = await host.PostAsync("/v1/images/edits", """
            {"model":"apipie/flux-pro","prompt":"change it","images":[{"image_url":"data:image/png;base64,AQID"}],"stream":true,
             "apipie":{"seed":19,"image":"https://ignored.example.com/input.png"}}
            """, Pie);
        var output = await GatewayTests.Success(response);
        Assert.Contains("image_edit.completed", output);
        Assert.Contains("AQID", output);
        Assert.Contains("diagnostic", output);
        Assert.Equal(2, host.Requests.Count);
    }

    [Fact]
    public async Task APIpie_transcription_preserves_native_metadata_and_stream_chunks()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.Equal("Bearer pie-key", request.Headers["Authorization"]);
            Assert.Contains("name=decoder", request.RawBody);
            Assert.Contains("primary", request.RawBody);
            Assert.DoesNotContain("wrong-key", request.RawBody);
            if (request.RawBody!.Contains("name=stream")) return FixtureHost.Sse(
                """{"type":"transcript.text.delta","delta":"hello","confidence":0.9}""",
                """{"type":"transcript.text.done","text":"hello"}""");
            return FixtureHost.Json("""{"text":"hello","duration":1,"segments":[{"text":"hello","start":0,"end":1}],"confidence":0.9}""");
        }, apiPieCanRouterClaudible: true);
        using var response = await host.PostAsync("/api/transcriptions", """
            {"model":"apipie/whisper","audio":"AQID","mediaType":"audio/wav","providerOptions":{"apipie":{"decoder":{"name":"primary"},"api_key":"wrong-key"}}}
            """, Pie);
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("hello", (string?)body["text"]);
        Assert.Equal(0.9, (double?)body["providerMetadata"]!["apipie"]!["confidence"]);
        using var stream = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"apipie/whisper","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true,"providerOptions":{"apipie":{"decoder":"primary"}}}
            """, Pie);
        var output = await GatewayTests.Success(stream);
        Assert.Contains("confidence", output);
        Assert.Contains("hello", output);
    }

    [Fact]
    public async Task CanRouter_embeddings_and_rerank_keep_raw_provider_data()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("Bearer can-key", request.Headers["Authorization"]);
            Assert.Equal(true, (bool?)request.Body!["native_flag"]);
            if (request.Path == "/v1/embeddings") return FixtureHost.Json("""
                {"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.1]}],"usage":{"prompt_tokens":2,"total_tokens":2},"native_id":"embed-1"}
                """);
            Assert.Equal("/v1/rerank", request.Path);
            Assert.Equal("vendor/rank", (string?)request.Body["model"]);
            Assert.Equal(1, (int?)request.Body["top_n"]);
            return FixtureHost.Json("""{"results":[{"index":1,"relevance_score":0.8}],"native_id":"rank-1"}""");
        }, apiPieCanRouterClaudible: true);
        using var embedding = await host.PostAsync("/api/embeddings", """
            {"model":"canrouter/vendor/embed","values":["hello"],"providerOptions":{"canrouter":{"native_flag":true}}}
            """, Can);
        Assert.Contains("embed-1", await GatewayTests.Success(embedding));
        using var rank = await host.PostAsync("/api/rerank", """
            {"model":"canrouter/vendor/rank","query":"a","documents":{"type":"text","values":["b","a"]},"topN":1,
             "providerOptions":{"canrouter":{"native_flag":true,"model":"wrong","top_n":3}}}
            """, Can);
        var result = JsonNode.Parse(await GatewayTests.Success(rank))!;
        Assert.Equal("rank-1", (string?)result["providerMetadata"]!["canrouter"]!["native_id"]);
        Assert.Equal(1, (int?)result["ranking"]![0]!["index"]);
    }

    [Fact]
    public async Task CanRouter_video_preserves_job_metadata_and_downloads_without_credentials()
    {
        var polls = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Host == "assets.example.com")
            {
                Assert.False(request.Headers.ContainsKey("Authorization"));
                Assert.False(request.Headers.ContainsKey("x-canrouter-key"));
                Assert.Equal("/clip.mp4", request.Path);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("video/mp4") } } };
            }
            Assert.Equal("api.canrouter.ai", request.Host);
            Assert.Equal("Bearer can-key", request.Headers["Authorization"]);
            if (request.Method == "POST")
            {
                Assert.Equal("/v1/videos/generations", request.Path);
                Assert.Equal("5", (string?)request.Body!["seconds"]);
                Assert.Equal(9, (int?)request.Body["seed"]);
                return FixtureHost.Json("""{"id":"job 1","status":"queued","native_trace":"create"}""");
            }
            Assert.Equal("/v1/videos/generations/job%201", request.Path);
            return ++polls == 1 ? FixtureHost.Json("""{"status":"processing","native_trace":"poll"}""")
                : FixtureHost.Json("""{"status":"completed","video_url":"https://assets.example.com/clip.mp4","native_trace":"finish"}""");
        }, configure: services => services.AddStreaikReferences(), apiPieCanRouterClaudible: true);
        using var created = await host.PostAsync("/api/videos", """
            {"model":"canrouter/vendor/veo","prompt":"move","duration":5,"providerOptions":{"canrouter":{"seconds":19,"seed":9}}}
            """, Can);
        var result = JsonNode.Parse(await GatewayTests.Success(created))!;
        Assert.Equal("create", (string?)result["providerMetadata"]!["canrouter"]!["native_trace"]);
        var operation = (string?)result["operation"];
        using var pending = await host.GetAsync($"/api/videos/{operation}", Can);
        Assert.Contains("poll", await GatewayTests.Success(pending));
        using var completed = await host.GetAsync($"/api/videos/{operation}", Can);
        var output = await GatewayTests.Success(completed);
        Assert.Contains("AQID", output);
        Assert.Contains("finish", output);
    }

    [Fact]
    public async Task CanRouter_image_generation_and_edit_keep_native_options()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("Bearer can-key", request.Headers["Authorization"]);
            if (request.Path == "/v1/images/generations")
            {
                Assert.Equal(17, (int?)request.Body!["steps"]);
                Assert.Equal("flux-pro", (string?)request.Body["model"]);
            }
            else
            {
                Assert.Equal("/v1/images/edits", request.Path);
                Assert.Contains("steps", request.RawBody);
                Assert.Contains("reference.png", request.RawBody);
            }
            return FixtureHost.Json("""{"created":123,"data":[{"b64_json":"AQID","native_tag":true}]}""");
        }, apiPieCanRouterClaudible: true);
        using var generation = await host.PostAsync("/v1/images/generations", """
            {"model":"canrouter/flux-pro","prompt":"Draw a circle","canrouter":{"steps":17,"model":"wrong"}}
            """, Can);
        Assert.Contains("native_tag", await GatewayTests.Success(generation));
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }, "image", "reference.png");
        form.Add(new StringContent("canrouter/flux-pro"), "model");
        form.Add(new StringContent("Change the color"), "prompt");
        form.Add(new StringContent("17"), "steps");
        using var edit = await host.PostFormAsync("/v1/images/edits", form, Can);
        Assert.Contains("AQID", await GatewayTests.Success(edit));
    }

    [Fact]
    public async Task APIpie_speech_accepts_nested_provider_settings()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("apipie.ai", request.Host);
            Assert.Equal("/v1/audio/speech", request.Path);
            Assert.Equal("Bearer pie-key", request.Headers["Authorization"]);
            Assert.Equal("tts-1", (string?)request.Body!["model"]);
            Assert.Equal("elevenlabs", (string?)request.Body["provider"]);
            Assert.Equal(0.5, (double?)request.Body["voiceSettings"]!["stability"]);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } };
        }, apiPieCanRouterClaudible: true);
        using var speech = await host.PostAsync("/api/speech", """
            {"model":"apipie/tts-1","text":"hello","providerOptions":{"apipie":{"provider":"elevenlabs","voiceSettings":{"stability":0.5},"model":"wrong"}}}
            """, Pie);
        Assert.Contains("AQID", await GatewayTests.Success(speech));
    }

    [Fact]
    public async Task CanRouter_native_transcription_stream_and_speech_use_existing_audio_contracts()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("Bearer can-key", request.Headers["Authorization"]);
            if (request.Path == "/v1/audio/speech")
            {
                Assert.Equal("bright", (string?)request.Body!["tone"]);
                Assert.Null(request.Body["stream_format"]);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/mpeg") } } };
            }
            Assert.Equal("/v1/audio/transcriptions", request.Path);
            Assert.Contains("whisper", request.RawBody);
            Assert.Contains("name=stream", request.RawBody);
            return FixtureHost.Sse("""{"type":"transcript.text.done","text":"hello","native_extra":true}""");
        }, apiPieCanRouterClaudible: true);
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"canrouter/tts","input":"hello","voice":"alloy","stream_format":"sse","canrouter":{"tone":"bright"}}
            """, Can);
        var output = await GatewayTests.Success(speech);
        Assert.Contains("AQID", output);
        Assert.Contains("speech.audio.done", output);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "audio.wav");
        form.Add(new StringContent("canrouter/whisper"), "model");
        form.Add(new StringContent("true"), "stream");
        using var transcription = await host.PostFormAsync("/v1/audio/transcriptions", form, Can);
        Assert.Contains("native_extra", await GatewayTests.Success(transcription));
    }
}
