using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class NeuralwattPixserpOpenAdapterTests
{
    private const string Neuralwatt = "neuralwatt", Pixserp = "pixserp", OpenAdapter = "openadapter";
    private const string Chat = "/v1/chat/completions", Messages = "/v1/messages", Responses = "/v1/responses", Vercel = "/api/chat";
    private const string Speech = "/v1/audio/speech", Transcription = "/v1/audio/transcriptions";
    private const string Native = """{"nested":[null,true,{"value":7}]}""";

    [Theory]
    [InlineData(Neuralwatt, "api.neuralwatt.com", "/v1/models")]
    [InlineData(Pixserp, "pixserp.com", "/api/v1/models")]
    [InlineData(OpenAdapter, "api.openadapter.in", "/v1/models")]
    public async Task Discovery_requires_credentials_and_keeps_native_model_ids(string provider, string upstream, string path)
    {
        await using var host = await Start(request => request.Host == upstream && request.Path == path
            ? FixtureHost.Json("""{"data":[{"id":"vendor/Model","owned_by":"vendor"},{"id":"vendor/old","active":false}]}""")
            : throw new InvalidOperationException(request.Path));
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty((await Read(anonymous))["data"]!.AsArray());
        Assert.Empty(host.Requests);

        using var response = await host.GetAsync("/v1/models", Key(provider));
        var model = Assert.Single((await Read(response))["data"]!.AsArray());
        Assert.Equal($"{provider}/vendor/Model", (string?)model!["id"]);
        Assert.Equal("vendor", (string?)model["owned_by"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
    }

    [Fact]
    public async Task Pixserp_discovery_keeps_depth_request_price_and_tool_limits()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"data":[{"id":"deep","depth":"deep","price_per_request_usd":0.0025,"max_tool_calls":12}]}
            """));
        using var response = await host.GetAsync("/v1/models", Key(Pixserp));
        var model = Assert.Single((await Read(response))["data"]!.AsArray());
        Assert.Equal("deep depth. $0.0025 per request. Max 12 tool calls.", (string?)model!["description"]);
        Assert.Null(model["pricing"]);
    }

    [Theory]
    [InlineData(Neuralwatt, Chat, false, Chat)]
    [InlineData(Neuralwatt, Responses, true, Responses)]
    [InlineData(Neuralwatt, Responses, false, Responses)]
    [InlineData(Neuralwatt, Messages, false, Messages)]
    [InlineData(Neuralwatt, Messages, true, Messages)]
    [InlineData(Neuralwatt, Vercel, true, Chat)]
    [InlineData(Pixserp, Chat, true, Chat)]
    [InlineData(Pixserp, Responses, false, Responses)]
    [InlineData(Pixserp, Responses, true, Responses)]
    [InlineData(Pixserp, Messages, false, Chat)]
    [InlineData(Pixserp, Messages, true, Chat)]
    [InlineData(Pixserp, Vercel, true, Responses)]
    [InlineData(OpenAdapter, Chat, true, Chat)]
    [InlineData(OpenAdapter, Messages, false, Messages)]
    [InlineData(OpenAdapter, Messages, true, Messages)]
    [InlineData(OpenAdapter, Responses, false, Chat)]
    [InlineData(OpenAdapter, Vercel, true, Chat)]
    public async Task Text_routes_use_native_dialects_and_pass_scoped_options(string provider, string route, bool stream, string upstream)
    {
        var prefix = provider == Pixserp ? "/api" : "";
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = request.Path[prefix.Length..] }));
        var request = GatewayTests.Request(route, $"{provider}/vendor/Model", stream);
        var options = JsonNode.Parse($$"""{"native_option":{{Native}},"model":"forged","authorization":"forged","stream":false}""");
        if (route == Vercel) request["providerMetadata"] = new JsonObject { [provider] = options };
        else request["providerOptions"] = new JsonObject { [provider] = options };
        using var response = await host.PostAsync(route, request.ToJsonString(), Key(provider));
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        Assert.Contains(stream && upstream == Messages ? "future_content" : "future_response", wire);

        var sent = Assert.Single(host.Requests);
        Assert.Equal(prefix + upstream, sent.Path);
        if (provider == Neuralwatt && upstream == Responses) Assert.False((bool?)sent.Body!["store"]);
        Assert.Equal(stream, sent.Stream);
        Assert.Equal($"Bearer fixture-{provider}", sent.Headers["Authorization"]);
        if (provider == OpenAdapter && upstream == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
        Assert.Equal("vendor/Model", (string?)sent.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), sent.Body["native_option"]));
        Assert.Null(sent.Body["providerOptions"]);
        Assert.Null(sent.Body["authorization"]);
    }

    [Theory]
    [InlineData(Chat)]
    [InlineData(Responses)]
    [InlineData(Messages)]
    public async Task Neuralwatt_only_bills_reported_request_cost(string route)
    {
        var native = JsonNode.Parse("""{"id":"a","model":"vendor/Model","created":1,"created_at":1,"status":"completed","output":[],"content":[],"choices":[],"metadata":{"gateway":{"cost":19,"meter":"original"}},"energy":{"energy_joules":4},"cost":{"cache_savings_usd":5,"allowance_remaining_usd":6}}""")!;
        await using var host = await Start(_ => FixtureHost.Json(native.ToJsonString()));
        foreach (var amount in new decimal?[] { null, -1, 0, 0.0012m })
        {
            native["cost"]!["request_cost_usd"] = amount;
            using var response = await host.PostAsync(route, GatewayTests.Request(route, "neuralwatt/vendor/Model", false).ToJsonString(), Key(Neuralwatt));
            var result = JsonNode.Parse(await GatewayTests.Success(response))!;
            Assert.Equal(amount >= 0 ? amount : null, (decimal?)result["metadata"]!["gateway"]!["cost"]);
            Assert.Equal("original", (string?)result["metadata"]!["gateway"]!["meter"]);
            Assert.Equal(4, (int?)result["energy"]!["energy_joules"]);
            Assert.Equal(5, (int?)result["cost"]!["cache_savings_usd"]);
        }
    }

    [Theory]
    [InlineData(Messages)]
    [InlineData(Responses)]
    public async Task Neuralwatt_native_terminal_events_preserve_measurements(string route)
    {
        const string energy = """{"energy_joules":42,"attribution_method":"native"}""";
        const string cost = """{"request_cost_usd":0.031,"cache_savings_usd":8}""";
        await using var host = await Start(_ => route == Messages ? new(HttpStatusCode.OK)
        {
            Content = new StringContent($$$"""
                data: {"type":"ping"}

                data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}

                : energy {{{energy}}}
                : cost {{{cost}}}
                data: {"type":"message_stop"}

                """ + "\n", Encoding.UTF8, "text/event-stream")
        } : FixtureHost.Sse($$$"""{"type":"response.completed","sequence_number":1,"response":{"id":"a","model":"vendor/Model","status":"completed","output":[],"energy":{{{energy}}},"cost":{{{cost}}}}}"""));
        using var response = await host.PostAsync(route, GatewayTests.Request(route, "neuralwatt/vendor/Model", true).ToJsonString(), Key(Neuralwatt));
        var last = GatewayTests.StreamParts(await GatewayTests.Success(response)).Last();
        var result = route == Messages ? last : last["response"]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(energy), result["energy"]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(cost), result["cost"]));
        Assert.Equal(0.031m, (decimal?)result["metadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task Neuralwatt_cancelled_responses_end_without_synthetic_completion()
    {
        await using var host = await Start(_ => FixtureHost.Sse("""{"type":"response.cancelled","sequence_number":1,"response":{"id":"a","status":"cancelled","metadata":{"gateway":{"cost":19}}}}"""));
        using var response = await host.PostAsync(Responses, GatewayTests.Request(Responses, "neuralwatt/vendor/Model", true).ToJsonString(), Key(Neuralwatt));
        var terminal = Assert.Single(GatewayTests.StreamParts(await GatewayTests.Success(response)));
        Assert.Equal("response.cancelled", (string?)terminal["type"]);
        Assert.Null(terminal["response"]!["metadata"]?["gateway"]?["cost"]);
    }

    [Fact]
    public async Task Neuralwatt_does_not_promote_echoed_stream_metadata_or_cache_savings()
    {
        await using var host = await Start(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                data: {"id":"a","model":"vendor/Model","choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}],"metadata":{"gateway":{"cost":15}},"providerMetadata":{"gateway":{"cost":17}}}

                : cost {"cache_savings_usd":42}
                data: [DONE]

                """ + "\n", Encoding.UTF8, "text/event-stream")
        });
        using var response = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "neuralwatt/vendor/Model", true).ToJsonString(), Key(Neuralwatt));
        var metadata = GatewayTests.Part(await GatewayTests.Success(response), "finish")["messageMetadata"]!["providerMetadata"]!;
        Assert.Null(metadata["gateway"]?["cost"]);
        Assert.Equal(42, (int?)metadata[Neuralwatt]!["raw"]!["cost"]!["cache_savings_usd"]);
    }

    [Fact]
    public async Task Neuralwatt_stream_keeps_the_native_usage_frame_and_applies_the_cost_comment()
    {
        await using var host = await Start(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                data: {"id":"turn","model":"vendor/Model","created":1,"choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}

                : keepalive

                data: {"id":"turn","model":"vendor/Model","created":1,"choices":[],"metadata":{"gateway":{"meter":"native"},"native":{"detail":7}},"usage":{"prompt_tokens":2,"completion_tokens":1,"total_tokens":3,"energy_joules":42}}

                : cost not-json
                : energy {"energy_joules":42}
                : cost {"request_cost_usd":"0.00042"}

                data: [DONE]

                """ + "\n", Encoding.UTF8, "text/event-stream")
        });
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "neuralwatt/vendor/Model", true).ToJsonString(), Key(Neuralwatt));
        var wire = await GatewayTests.Success(response);
        var usage = Assert.Single(GatewayTests.StreamParts(wire), part => part["usage"] is not null);
        Assert.Empty(usage["choices"]!.AsArray());
        Assert.Equal(42, (int?)usage["energy"]!["energy_joules"]);
        Assert.Equal(42, (int?)usage["usage"]!["energy_joules"]);
        Assert.Equal(0.00042m, (decimal?)usage["metadata"]!["gateway"]!["cost"]);
        Assert.Equal("native", (string?)usage["metadata"]!["gateway"]!["meter"]);
        Assert.Equal(7, (int?)usage["metadata"]!["native"]!["detail"]);

        using var vercel = await host.PostAsync(Vercel, GatewayTests.Request(Vercel, "neuralwatt/vendor/Model", true).ToJsonString(), Key(Neuralwatt));
        var finish = GatewayTests.Part(await GatewayTests.Success(vercel), "finish");
        Assert.Equal(0.00042m, (decimal?)finish["messageMetadata"]!["providerMetadata"]!["gateway"]!["cost"]);
        Assert.Equal(42, (int?)finish["messageMetadata"]!["providerMetadata"]![Neuralwatt]!["raw"]!["energy"]!["energy_joules"]);
    }

    [Fact]
    public async Task Neuralwatt_preserves_reported_cost_even_when_no_usage_frame_was_requested()
    {
        await using var host = await Start(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                data: {"id":"turn","model":"vendor/Model","created":1,"choices":[{"index":0,"delta":{"content":"hello"},"finish_reason":"stop"}]}

                : cost {"request_cost_usd":0.00042}

                data: [DONE]

                """ + "\n", Encoding.UTF8, "text/event-stream")
        });
        using var response = await host.PostAsync(Chat, GatewayTests.Request(Chat, "neuralwatt/vendor/Model", true).ToJsonString(), Key(Neuralwatt));
        var finish = Assert.Single(GatewayTests.StreamParts(await GatewayTests.Success(response)));
        Assert.Null(finish["usage"]);
        Assert.Equal(0.00042m, (decimal?)finish["metadata"]!["gateway"]!["cost"]);
    }

    [Fact]
    public async Task Neuralwatt_replays_its_native_reasoning_from_vercel_metadata()
    {
        await using var host = await Start(_ => FixtureHost.Sse("""
            {"id":"turn","model":"vendor/Model","created":1,"choices":[{"index":0,"delta":{"reasoning_content":"thinking","content":"hello"},"finish_reason":"stop"}]}
            """, "[DONE]"));
        var body = GatewayTests.Request(Vercel, "neuralwatt/vendor/Model", true);
        using var first = await host.PostAsync(Vercel, body.ToJsonString(), Key(Neuralwatt));
        var metadata = GatewayTests.Part(await GatewayTests.Success(first), "reasoning-end")["providerMetadata"]!;
        var assistant = JsonNode.Parse("""
            {"id":"answer","role":"assistant","parts":[{"type":"reasoning","text":"thinking"},{"type":"text","text":"hello"}]}
            """)!;
        assistant["parts"]![0]!["providerMetadata"] = metadata.DeepClone();
        body["messages"]!.AsArray().Add(assistant);
        body["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"continue"}]}"""));
        using var second = await host.PostAsync(Vercel, body.ToJsonString(), Key(Neuralwatt));
        await GatewayTests.Success(second);
        Assert.Equal("thinking", (string?)host.Requests.Last().Body!["messages"]![1]!["reasoning_content"]);
    }

    [Fact]
    public async Task OpenAdapter_keeps_media_formats_and_frames_batch_audio_using_existing_sse_contracts()
    {
        await using var host = await Start(request => request.Path switch
        {
            Speech => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            Transcription when request.RawBody!.Contains("\r\n\r\ntext\r\n", StringComparison.Ordinal)
                => new(HttpStatusCode.OK) { Content = new StringContent("hello as text") },
            Transcription => FixtureHost.Json("""{"text":"hello","language":"en","segments":[{"start":0.5,"end":1.25,"text":"hello"}],"native":{"trace":3}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });

        using var speech = await host.PostAsync("/api/speech", $$$$"""
            {"model":"openadapter/vendor/tts-1","text":"hello","voice":"v","outputFormat":"wav","providerOptions":{"openadapter":{"native":{{{{Native}}}}}}}
            """, Key(OpenAdapter));
        var spoken = await Read(speech);
        Assert.Equal("AQID", (string?)spoken["audio"]!["base64"]);
        Assert.Equal("wav", (string?)spoken["audio"]!["format"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), host.Requests.Last().Body!["native"]));

        using var speechSse = await host.PostAsync(Speech, """
            {"model":"openadapter/vendor/tts-1","input":"hello","voice":"v","stream_format":"sse"}
            """, Key(OpenAdapter));
        var frames = await GatewayTests.Success(speechSse);
        Assert.Equal("AQID", (string?)GatewayTests.Part(frames, "speech.audio.delta")["audio"]);
        Assert.NotNull(GatewayTests.Part(frames, "speech.audio.done"));
        Assert.Null(host.Requests.Last().Body!["stream_format"]);

        using var transcription = await host.PostAsync("/api/transcriptions", $$$$"""
            {"model":"openadapter/vendor/whisper-1","audio":"AQID","mediaType":"audio/wav","providerOptions":{"openadapter":{"native":{{{{Native}}}}}}}
            """, Key(OpenAdapter));
        var transcribed = await Read(transcription);
        Assert.Equal(0.5, (double?)transcribed["segments"]![0]!["startSecond"]);
        Assert.Equal(3, (int?)transcribed["providerMetadata"]![OpenAdapter]!["native"]!["trace"]);
        Assert.Contains("verbose_json", host.Requests.Last().RawBody);
        Assert.Contains("\"value\":7", host.Requests.Last().RawBody);

        using var plain = Form("text", stream: false);
        using var plainResponse = await host.PostFormAsync(Transcription, plain, Key(OpenAdapter));
        Assert.Equal("hello as text", await GatewayTests.Success(plainResponse));
        using var batch = Form("json", stream: true);
        using var transcriptSse = await host.PostFormAsync(Transcription, batch, Key(OpenAdapter));
        var transcriptFrames = await GatewayTests.Success(transcriptSse);
        Assert.Equal("hello", (string?)GatewayTests.Part(transcriptFrames, "transcript.text.done")["text"]);
        Assert.DoesNotContain("name=stream", host.Requests.Last().RawBody);
        Assert.DoesNotContain("name=\"stream\"", host.Requests.Last().RawBody);
        Assert.Contains("vendor/whisper-1", host.Requests.Last().RawBody);
        Assert.DoesNotContain("openadapter/vendor/whisper-1", host.Requests.Last().RawBody);
    }

    [Fact]
    public async Task OpenAdapter_exposes_inline_audio_and_transcripts_on_vercel_chat()
    {
        await using var host = await Start(request => request.Path switch
        {
            Speech => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            Transcription => FixtureHost.Json("""{"text":"hello from audio","native":{"trace":3}}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        var body = GatewayTests.Request(Vercel, "openadapter/vendor/tts-1", true);
        body["providerMetadata"] = JsonNode.Parse("""{"openadapter":{"voice":"bright","response_format":"wav"}}""");
        using var speech = await host.PostAsync(Vercel, body.ToJsonString(), Key(OpenAdapter));
        var spoken = await GatewayTests.Success(speech);
        Assert.Contains("synthesize_speech", spoken);
        Assert.Contains("audio/wav", spoken);
        Assert.Contains("AQID", spoken);
        Assert.Equal("bright", (string?)host.Requests.Last().Body!["voice"]);

        body = GatewayTests.Request(Vercel, "openadapter/vendor/whisper-1", true);
        body["messages"]![0]!["parts"] = JsonNode.Parse("""[{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]""");
        using var transcription = await host.PostAsync(Vercel, body.ToJsonString(), Key(OpenAdapter));
        var transcript = await GatewayTests.Success(transcription);
        Assert.Contains("transcribe_audio", transcript);
        Assert.Contains("hello from audio", transcript);
        Assert.Contains("trace", transcript);
        Assert.Equal(Transcription, host.Requests.Last().Path);
    }

    [Fact]
    public async Task OpenAdapter_passes_through_embedding_extensions()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"object":"list","model":"vendor/embed","data":[{"object":"embedding","embedding":[0.5,0.25],"index":0}],"usage":{"prompt_tokens":1,"total_tokens":1},"native":{"billing":2}}
            """));
        using var response = await host.PostAsync("/v1/embeddings", $$$$"""
            {"model":"openadapter/vendor/embed","input":["hello"],"providerOptions":{"openadapter":{"native":{{{{Native}}}}}}}
            """, Key(OpenAdapter));
        var result = await Read(response);
        Assert.Equal(0.5, (double?)result["data"]![0]!["embedding"]![0]);
        Assert.Equal(2, (int?)result["native"]!["billing"]);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("/v1/embeddings", sent.Path);
        Assert.Equal("vendor/embed", (string?)sent.Body!["model"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Native), sent.Body["native"]));
    }

    private static MultipartFormDataContent Form(string format, bool stream)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent("openadapter/vendor/whisper-1"), "model");
        form.Add(new StringContent(format), "response_format");
        if (stream) form.Add(new StringContent("true"), "stream");
        form.Add(new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("audio/wav") } }, "file", "audio.wav");
        return form;
    }

    private static (string, string) Key(string id) => ($"X-{id}-Key", $"fixture-{id}");
    private static async Task<JsonNode> Read(HttpResponseMessage response) => JsonNode.Parse(await GatewayTests.Success(response))!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> respond)
        => FixtureHost.StartAsync(respond, configure: services => services.AddNeuralwatt().AddPixserp().AddOpenAdapter(),
            additionalHttpClients: [Neuralwatt, Pixserp, OpenAdapter]);
}
