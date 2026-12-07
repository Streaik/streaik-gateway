using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class FriendliFeatherlessGetimgTests
{
    private static readonly (string, string) Friendli = ("X-Friendli-Key", "fixture-friendli");
    private static readonly (string, string) Featherless = ("X-Featherless-Key", "fixture-featherless");
    private static readonly (string, string) Getimg = ("X-Getimg-Key", "fixture-getimg");
    private const string GetimgModels = """
        {"data":[{"id":"vendor/draw","type":"image","created_at":"2025-01-01T00:00:00Z"},
                  {"id":"vendor/move","type":"video","supports_sound":true,"supported_references":{"first_frame":true}}]}
        """;

    [Fact]
    public async Task Catalogs_are_opt_in_and_preserve_model_ids_and_media_capabilities()
    {
        await using var host = await Start(request => request.Host switch
        {
            "api.getimg.ai" => FixtureHost.Json(GetimgModels),
            "api.featherless.ai" => FixtureHost.Json("""
                {"data":[{"id":"org/Model","context_length":65536,"max_completion_tokens":1024,"model_class":"family"},
                {"id":"org/Orpheus-tts"},{"id":"org/embed"}]}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var withoutKeys = await host.GetAsync("/v1/models");
        Assert.DoesNotContain("friendli/", await GatewayTests.Success(withoutKeys));
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Friendli, Featherless, Getimg);
        var models = (await Json(response))["data"]!.AsArray().ToDictionary(model => (string)model!["id"]!);
        Assert.Equal("transcription", (string?)models["friendli/openai/whisper-large-v3"]!["type"]);
        Assert.Equal("language", (string?)models["friendli/google/gemma-4-31B-it"]!["type"]);
        Assert.Equal(65536, (int?)models["featherless/org/Model"]!["context_window"]);
        Assert.Equal(1024, (int?)models["featherless/org/Model"]!["max_tokens"]);
        Assert.Equal("speech", (string?)models["featherless/org/Orpheus-tts"]!["type"]);
        Assert.Equal("embedding", (string?)models["featherless/org/embed"]!["type"]);
        Assert.Equal("video", (string?)models["getimg/vendor/move"]!["type"]);
        Assert.Equal(1735689600L, (long?)models["getimg/vendor/draw"]!["created"]);
        Assert.DoesNotContain(host.Requests, request => request.Host == "api.friendli.ai");
        Assert.False(Assert.Single(host.Requests, request => request.Path == "/v1/models").Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer " + Getimg.Item2, Assert.Single(host.Requests, request => request.Path == "/v2/models").Headers["Authorization"]);
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"messages":[{"role":"user","content":"hi"}]}""")]
    [InlineData("/v1/responses", """{"input":"hi"}""")]
    [InlineData("/v1/messages", """{"max_tokens":32,"messages":[{"role":"user","content":"hi"}]}""")]
    public async Task Friendli_keeps_three_native_text_protocols(string path, string payload)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = path }));
        var input = JsonNode.Parse(payload)!.AsObject();
        input["model"] = "friendli/org/Text";
        input["friendli"] = JsonNode.Parse("""{"future_native":{"values":[0,false,null]}}""");
        using var response = await host.PostAsync(path, input.ToJsonString(), Friendli, ("anthropic-version", "2023-06-01"));
        Assert.Contains("hello", await GatewayTests.Success(response));
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.friendli.ai", sent.Host);
        Assert.Equal("/serverless" + path, sent.Path);
        Assert.Equal("Bearer " + Friendli.Item2, sent.Headers["Authorization"]);
        Assert.Equal("org/Text", (string?)sent.Body!["model"]);
        Assert.Equal("[0,false,null]", sent.Body["future_native"]!["values"]!.ToJsonString());
        if (path == "/v1/messages") Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Friendli_batch_and_streaming_transcription_keep_native_fields_and_usage()
    {
        await using var host = await Start(request => request.RawBody!.Contains("name=stream", StringComparison.Ordinal)
            ? FixtureHost.Sse("""{"type":"transcript.text.delta","delta":"hello","extra":{"a":1}}""",
                """{"type":"transcript.text.done","text":"hello","usage":{"input_audio_length_ms":2500},"extra":{"a":2}}""")
            : FixtureHost.Json("""{"text":"hello","usage":{"input_audio_length_ms":2500},"extra":{"a":3}}"""));
        using var batch = await host.PostAsync("/api/transcriptions", """
            {"model":"friendli/openai/whisper-large-v3","audio":"AQID","mediaType":"audio/wav",
             "providerOptions":{"friendli":{"language":"en","knobs":{"flag":false,"values":[1,2]},"model":"ignored","stream":true}}}
            """, Friendli);
        var completed = await Json(batch);
        Assert.Equal("hello", (string?)completed["text"]);
        Assert.Equal("en", (string?)completed["language"]);
        Assert.Equal(2.5, (double?)completed["durationInSeconds"]);
        Assert.Equal(3, (int?)completed["providerMetadata"]!["friendli"]!["extra"]!["a"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/serverless/v1/audio/transcriptions", sent.Path);
        Assert.Contains("knobs[flag]", sent.RawBody);
        Assert.Contains("knobs[values][]", sent.RawBody);
        Assert.Contains("openai/whisper-large-v3", sent.RawBody);
        Assert.DoesNotContain("ignored", sent.RawBody);
        Assert.DoesNotContain("name=stream", sent.RawBody);

        using var stream = await host.PostAsync("/api/transcriptions/stream", """
            {"model":"friendli/openai/whisper-large-v3","audio":"AQID","inputAudioFormat":{"type":"wav"},"includeRawChunks":true}
            """, Friendli);
        var events = await GatewayTests.Success(stream);
        Assert.Contains("hello", events);
        Assert.Contains("input_audio_length_ms", events);
        Assert.Contains("\"friendli\"", events);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("friendli/openai/whisper-large-v3"), "model");
        form.Add(new StringContent("true"), "stream");
        var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new("audio/wav");
        form.Add(file, "file", "audio.wav");
        using var native = await host.PostFormAsync("/v1/audio/transcriptions", form, Friendli);
        Assert.Contains("transcript.text.done", await GatewayTests.Success(native));
    }

    [Fact]
    public async Task Featherless_chat_and_embedding_options_and_native_output_are_not_flattened()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/chat/completions" => FixtureHost.Reply(request),
            "/v1/embeddings" => FixtureHost.Json("""
                {"object":"list","model":"org/embed","data":[{"object":"embedding","index":0,"embedding":[0.25,0.5]}],
                 "usage":{"prompt_tokens":2,"total_tokens":2},"future":{"details":[1,true]}}
                """),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var chat = await host.PostAsync("/v1/chat/completions", """
            {"model":"featherless/org/Chat","stream":true,"messages":[{"role":"user","content":"hello"}],
             "featherless":{"top_k":3,"future":{"option":[false,0]}}}
            """, Featherless);
        Assert.Contains("[DONE]", await GatewayTests.Success(chat));
        var nativeChat = Assert.Single(host.Requests);
        Assert.Equal("Bearer " + Featherless.Item2, nativeChat.Headers["Authorization"]);
        Assert.Equal(3, (int?)nativeChat.Body!["top_k"]);
        Assert.Equal("[false,0]", nativeChat.Body["future"]!["option"]!.ToJsonString());

        using var embedding = await host.PostAsync("/v1/embeddings", """
            {"model":"featherless/org/embed","input":"hello","featherless":{"future":{"option":[false,0]}}}
            """, Featherless);
        Assert.Equal("[0.25,0.5]", (await Json(embedding))["data"]![0]!["embedding"]!.ToJsonString());
        Assert.Equal("[false,0]", host.Requests.Last().Body!["future"]!["option"]!.ToJsonString());
    }

    [Fact]
    public async Task Featherless_json_speech_and_named_events_preserve_native_metadata()
    {
        await using var host = await Start(request => (string?)request.Body!["delivery"] == "stream"
            ? new(HttpStatusCode.OK) { Content = new StringContent("""
                event: speech.audio.delta
                data: {"audio":"AQID","part":{"fixture":1}}

                event: speech.audio.done
                data: {"usage":{"input_characters":5,"other":20},"future":{"fixture":2}}

                """ + "\n", Encoding.UTF8, "text/event-stream") }
            : FixtureHost.Json("""{"audio":"AQID","format":"wav","future":{"fixture":3}}"""));
        using var batch = await host.PostAsync("/api/speech", """
            {"model":"featherless/org/voice-tts","text":"hello","voice":"selected","language":"en",
             "providerOptions":{"featherless":{"delivery":"json","voice":"ignored","native":{"rate":[0.5]}}}}
            """, Featherless);
        var audio = await Json(batch);
        Assert.Equal("audio/wav", (string?)audio["audio"]!["mediaType"]);
        Assert.Equal(3, (int?)audio["providerMetadata"]!["featherless"]!["future"]!["fixture"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("selected", (string?)sent.Body!["voice"]);
        Assert.Equal("[0.5]", sent.Body["native"]!["rate"]!.ToJsonString());
        Assert.Null(sent.Body["language"]);

        using var stream = await host.PostAsync("/api/speech/stream", """
            {"model":"featherless/org/voice-tts","text":[{"type":"text","text":"hel"},{"type":"text","text":"lo"}],
             "outputFormat":{"type":"wav"},"includeRawChunks":true,"providerOptions":{"featherless":{"encoding":"base64"}}}
            """, Featherless);
        var events = await GatewayTests.Success(stream);
        Assert.Contains("AQID", events);
        Assert.Contains("\"other\":20", events);
        Assert.Contains("\"fixture\":2", events);
        Assert.Contains("\"fixture\":1", events);
        Assert.Equal("hello", (string?)host.Requests.Last().Body!["input"]);
        Assert.Null(host.Requests.Last().Body!["encoding"]);
    }

    [Fact]
    public async Task Featherless_classifies_openai_messages_and_keeps_its_native_classifier_response()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"model":"org/classifier","answers":{
               "question-0":{"type":"noul","noul":0.8},
               "question-1":{"type":"choice","choice":"option-1","confidence":0.9,"probabilities":{"option-0":0.1,"option-1":0.9}},
               "question-2":{"type":"score","score":1.3,"confidence":0.8,"legend":{"0":"low","1":"med","2":"high"},"probabilities":{"0":0.1,"1":0.2,"2":0.7}}},
             "usage":{"input_tokens":4,"output_tokens":2},"trace":{"nested":[true,null]}}
            """));
        using var reply = await host.PostAsync("/v1/decisions", """
            {"model":"featherless/org/classifier","input":[{"role":"user","content":"sample"}],"questions":[
               {"type":"predicate","name":"truth","instructions":"Is it true?"},
               {"type":"choice","name":"choose","instructions":"Select","choices":[{"value":false},{"value":true}]},
               {"type":"score","name":"scale","instructions":"Score","levels":[{"label":"low"},{"label":"med"},{"label":"high"}]}]}
            """, Featherless);
        var body = await Json(reply);
        Assert.Equal(0.8, (double?)body["answers"]![0]!["probability"]);
        Assert.True((bool?)body["answers"]![1]!["choice"]);
        Assert.Equal(0.65, (double?)body["answers"]![2]!["score"]);
        Assert.Equal(6, (int?)body["usage"]!["total_tokens"]);
        Assert.Equal("[true,null]", body["providerMetadata"]!["featherless"]!["trace"]!["nested"]!.ToJsonString());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/classifier", sent.Path);
        Assert.Equal("sample", (string?)sent.Body!["messages"]![0]!["content"]);
        Assert.Equal("noul", (string?)sent.Body["questions"]!["question-0"]!["type"]);
        Assert.Equal("true", (string?)sent.Body["questions"]!["question-1"]!["criteria"]!["option-1"]);
    }

    [Fact]
    public async Task Getimg_image_edits_use_the_generation_endpoint_and_external_assets_are_anonymous()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v2/images/generations" => FixtureHost.Json("""
                {"status":"completed","data":[{"url":"https://media.getimg.example/image.png?private=token","mime_type":"image/png"}],
                 "usage":{"total_cost":"0.01"},"future":{"nested":[3]}}
                """),
            "/image.png?private=token" => Asset("image/png"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var reply = await host.PostAsync("/api/images", """
            {"model":"getimg/vendor/draw","prompt":"draw","aspectRatio":"4:3","files":[{"type":"file","mediaType":"image/png","data":"AQID"}],
             "providerOptions":{"getimg":{"model":"ignored","future":{"option":[true,0]}}}}
            """, Getimg, Featherless);
        var body = await Json(reply);
        Assert.Equal("data:image/png;base64,AQID", (string?)body["images"]![0]);
        Assert.Equal(3, (int?)body["providerMetadata"]!["getimg"]!["future"]!["nested"]![0]);
        Assert.Equal("0.01", (string?)body["providerMetadata"]!["getimg"]!["usage"]!["total_cost"]);
        Assert.DoesNotContain("private=token", body.ToJsonString());
        var sent = Assert.Single(host.Requests, request => request.Host == "api.getimg.ai");
        Assert.Equal("vendor/draw", (string?)sent.Body!["model"]);
        Assert.Equal("4:3", (string?)sent.Body["aspect_ratio"]);
        Assert.Equal("data:image/png;base64,AQID", (string?)sent.Body["images"]![0]!["url"]);
        Assert.Equal("[true,0]", sent.Body["future"]!["option"]!.ToJsonString());
        Assert.Equal("Bearer " + Getimg.Item2, sent.Headers["Authorization"]);
        Assert.Empty(Assert.Single(host.Requests, request => request.Host == "media.getimg.example").Headers);
    }

    [Fact]
    public async Task Getimg_native_image_stream_keeps_the_completion_event_and_metadata()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"status":"completed","data":[{"b64_json":"AQID","mime_type":"image/png"}],"native":{"opaque":[4]}}
            """));
        using var reply = await host.PostAsync("/v1/images/generations", """
            {"model":"getimg/vendor/draw","prompt":"draw","stream":true}
            """, Getimg);
        var wire = await GatewayTests.Success(reply);
        Assert.Contains("image_generation.completed", wire);
        Assert.Contains("AQID", wire);
        Assert.Contains("\"opaque\":[4]", wire);
    }

    [Fact]
    public async Task Getimg_video_polls_the_fixed_provider_path_and_retains_each_status_body()
    {
        var polls = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v2/videos/generations" => FixtureHost.Json("""{"id":"job_5","status":"pending","native":{"queue":9}}"""),
            "/v2/videos/generations/job_5" => ++polls switch
            {
                1 => FixtureHost.Json("""{"status":"processing","native":{"queue":4}}"""),
                2 => FixtureHost.Json("""{"status":"completed","data":[{"url":"https://media.getimg.example/clip.mp4"}],"future":[1,2]}"""),
                _ => FixtureHost.Json("""{"status":"failed","error":{"message":"render failed","trace":3}}""")
            },
            "/clip.mp4" => Asset("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var start = await host.PostAsync("/api/videos", """
            {"model":"getimg/vendor/move","prompt":"move","duration":5,"resolution":"720p","generateAudio":false,
             "image":{"type":"file","mediaType":"image/png","data":"AQID"},"providerOptions":{"getimg":{"vendor_option":{"preserve":[false]}}}}
            """, Getimg);
        var initial = await Json(start);
        Assert.Equal(9, (int?)initial["providerMetadata"]!["getimg"]!["native"]!["queue"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("first_frame", (string?)sent.Body!["images"]![0]!["role"]);
        Assert.Equal("data:image/png;base64,AQID", (string?)sent.Body["images"]![0]!["url"]);
        Assert.False((bool?)sent.Body["sound"]);
        Assert.Equal("[false]", sent.Body["vendor_option"]!["preserve"]!.ToJsonString());
        var path = "/api/videos/" + (string)initial["operation"]!;
        using var pending = await host.GetAsync(path, Getimg);
        Assert.Equal(4, (int?)(await Json(pending))["providerMetadata"]!["getimg"]!["native"]!["queue"]);
        using var done = await host.GetAsync(path, Getimg);
        var completed = await Json(done);
        Assert.Equal("AQID", (string?)completed["videos"]![0]!["data"]);
        Assert.Equal("[1,2]", completed["providerMetadata"]!["getimg"]!["future"]!.ToJsonString());
        using var failed = await host.GetAsync(path, Getimg);
        var error = await Json(failed);
        Assert.Equal("render failed", (string?)error["error"]);
        Assert.Equal(3, (int?)error["providerMetadata"]!["getimg"]!["error"]!["trace"]);
        Assert.Empty(Assert.Single(host.Requests, request => request.Path == "/clip.mp4").Headers);
    }

    [Fact]
    public async Task Getimg_video_chat_dispatches_by_catalog_type_not_model_name()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v2/models" => FixtureHost.Json(GetimgModels),
            "/v2/videos/generations" => FixtureHost.Json("""{"id":"clip_2","status":"pending"}"""),
            "/v2/videos/generations/clip_2" => FixtureHost.Json("""
                {"status":"completed","data":[{"url":"https://media.getimg.example/clip.mp4"}],"native":{"trace":"getimg-video-complete"}}
                """),
            "/clip.mp4" => Asset("video/mp4"),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"getimg/vendor/move","messages":[{"id":"user-1","role":"user","parts":[{"type":"text","text":"make a clip"}]}]}
            """, Getimg);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("getimg-video-complete", wire);
        Assert.Contains("AQID", wire);
        Assert.Single(host.Requests, request => request.Path == "/v2/videos/generations");
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, configure: services => services.AddFriendli().AddFeatherless().AddGetimg().AddStreaikReferences(),
            additionalHttpClients: ["friendli", "featherless", "getimg", "getimg-assets"]);

    private static async Task<JsonNode> Json(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static HttpResponseMessage Asset(string mime) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };
}
