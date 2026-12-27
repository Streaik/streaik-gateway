using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Streaik.Providers.Flatseek;
using Streaik.Providers.KalpaLabs;
using Streaik.Providers.LevantoLabs;

namespace Streaik.Gateway.Tests;

public sealed class FlatseekKalpaLabsLevantoLabsTests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Web = "/api/chat";
    private const string Flat = "flatseek/org/native", Kalpa = "kalpalabs/kalpa-tts-1", Sage = "levantolabs/levanto-sage-v1.3";
    private const string Wav = "UklGRiYAAABXQVZFZm10IBAAAAABAAEAwF0AAIC7AAACABAAZGF0YQIAAAABAg==";
    private static readonly (string, string) KalpaKey = ("X-KalpaLabs-Key", "kalpa-fixture-secret");
    private static readonly (string, string) SageKey = ("X-LevantoLabs-Key", "sage-fixture-secret");

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task Flatseek_uses_public_chat_with_native_options(string route, bool stream)
    {
        await using var host = await Start(FixtureHost.Reply);
        var body = GatewayTests.Request(route, Flat, stream);
        var options = JsonNode.Parse("""{"future":{"nested":[1,null]},"model":"other","authorization":"do-not-forward","headers":{"x-test":"bad"}}""");
        if (route == Web) body["providerMetadata"] = new JsonObject { ["flatseek"] = options };
        else body["flatseek"] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), ("X-Flatseek-Key", "do-not-forward"));
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello", result);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(Chat, upstream.Path);
        Assert.Equal("chat.flatseek.io", upstream.Host);
        Assert.Equal("org/native", (string?)upstream.Body!["model"]);
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal(1, (int)upstream.Body["future"]!["nested"]![0]!);
        Assert.DoesNotContain("do-not-forward", upstream.Body.ToJsonString());
        Assert.False(upstream.Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Flatseek_discovers_both_public_catalog_shapes(bool enveloped)
    {
        const string data = """[{"id":"org/native","context_length":8192,"owned_by":"vendor"},{"id":"retired","active":false}]""";
        await using var host = await Start(_ => FixtureHost.Json(enveloped ? $$"""{"data":{{data}}}""" : data), keylessFlatseek: true);
        using var response = await host.GetAsync("/v1/models");
        var json = await GatewayTests.Success(response);
        Assert.Contains(Flat, json);
        Assert.Contains("8192", json);
        Assert.DoesNotContain("retired", json);
        var upstream = Assert.Single(host.Requests, r => r.Host == "chat.flatseek.io");
        Assert.Equal("/v1/models", upstream.Path);
        Assert.False(upstream.Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("/api/speech", "wav", "/v1/tts/asha", "future_response")]
    [InlineData("/api/speech", "pcm", "/v1/tts/asha/stream", "AQIDBA==")]
    [InlineData("/api/speech/stream", "pcm", "/v1/tts/asha/stream", "AQIDBA==")]
    [InlineData("/v1/audio/speech", "pcm", "/v1/tts/asha/stream", "speech.audio.delta")]
    public async Task KalpaLabs_preserves_named_voice_formats_and_native_options(string route, string format, string path, string expected)
    {
        await using var host = await Start(req => req.Path.EndsWith("/stream", StringComparison.Ordinal)
            ? new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) { Headers = { ContentType = new("audio/pcm") } } }
            : KalpaWav(false));
        var body = JsonNode.Parse("""{"voice":"ignored","providerOptions":{"kalpalabs":{"sample_rate":16000,"params":{"temperature":0.4,"future":["a"]}}}}""")!.AsObject();
        body["model"] = Kalpa + "/asha";
        if (route == "/v1/audio/speech") { body["input"] = "hello"; body["response_format"] = format; body["stream_format"] = "sse"; }
        else if (route.EndsWith("/stream", StringComparison.Ordinal)) { body["text"] = JsonNode.Parse("""[{"type":"text","text":"hel"},{"type":"text","text":"lo"}]"""); body["outputFormat"] = new JsonObject { ["type"] = format }; }
        else { body["text"] = "hello"; body["outputFormat"] = format; }
        using var response = await host.PostAsync(route, body.ToJsonString(), KalpaKey);
        Assert.Contains(expected, await GatewayTests.Success(response));
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(path, upstream.Path);
        Assert.Equal("Bearer " + KalpaKey.Item2, upstream.Headers["Authorization"]);
        Assert.Equal("hello", (string?)upstream.Body!["text"]);
        Assert.Equal(16000, (int)upstream.Body["sample_rate"]!);
        Assert.Equal("a", (string?)upstream.Body["params"]!["future"]![0]);
    }

    [Theory]
    [InlineData(Chat, false)]
    [InlineData(Chat, true)]
    [InlineData(Responses, false)]
    [InlineData(Responses, true)]
    [InlineData(Messages, false)]
    [InlineData(Messages, true)]
    [InlineData(Web, true)]
    public async Task KalpaLabs_chat_preserves_the_full_conversation_and_streams_audio(string route, bool stream)
    {
        await using var host = await Start(req => req.Path.EndsWith("/stream", StringComparison.Ordinal) ? KalpaSse() : KalpaWav(true));
        var body = GatewayTests.Request(route, Kalpa, stream);
        var field = route == Web ? "parts" : "content";
        var textType = route == Responses ? "input_text" : "text";
        var file = route switch
        {
            Chat => $$$"""{"type":"input_audio","input_audio":{"format":"wav","data":"{{{Wav}}}"}}""",
            Messages => $$$"""{"type":"document","source":{"type":"base64","media_type":"audio/wav","data":"{{{Wav}}}"}}""",
            Responses => $$"""{"type":"input_file","filename":"clip.wav","file_data":"data:audio/wav;base64,{{Wav}}"}""",
            _ => $$"""{"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,{{Wav}}"}"""
        };
        body[route == Responses ? "input" : "messages"] = JsonNode.Parse($$"""
            [{"id":"a","role":"user","{{field}}":[{"type":"{{textType}}","text":"first"},{{file}}]},
             {"id":"b","role":"assistant","{{field}}":[{"type":"{{(route == Responses ? "output_text" : "text")}}","text":"reply one"}]},
             {"id":"c","role":"user","{{field}}":[{"type":"{{textType}}","text":"second"}]}]
            """);
        var options = JsonNode.Parse("""{"params":{"future":true}}""");
        if (route == Web) body["providerMetadata"] = new JsonObject { ["kalpalabs"] = options };
        else body["kalpalabs"] = options;
        using var response = await host.PostAsync(route, body.ToJsonString(), KalpaKey);
        var result = await GatewayTests.Success(response);
        Assert.Contains("kalpa reply", result);
        Assert.Contains(stream ? "AQIDBA==" : Wav, result);
        Assert.Contains("future_response", result);
        Assert.DoesNotContain(KalpaKey.Item2, result);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(stream ? "/v1/converse/stream" : "/v1/converse", upstream.Path);
        var turns = upstream.Body!["conversation"]!.AsArray();
        Assert.Equal(4, turns.Count);
        Assert.Equal(Wav, (string?)turns[0]!["audio_wav_b64"]);
        Assert.Equal("reply one", (string?)turns[1]!["text"]);
        Assert.Equal("second", (string?)turns[2]!["text"]);
        Assert.Equal("1", (string?)turns[3]!["speaker"]);
        Assert.True((bool)upstream.Body["params"]!["future"]!);
    }

    [Fact]
    public async Task KalpaLabs_vercel_replays_streamed_audio_in_the_next_turn()
    {
        await using var host = await Start(_ => KalpaSse());
        var body = GatewayTests.Request(Web, Kalpa, true);
        using var first = await host.PostAsync(Web, body.ToJsonString(), KalpaKey);
        var wire = await GatewayTests.Success(first);
        var terminal = wire.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!)
            .Single(frame => (string?)frame["type"] == "tool-output-available" && (bool?)frame["preliminary"] != true);
        body["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = "kalpa reply" }, new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = "generate_speech",
                ["toolCallId"] = (string?)terminal["toolCallId"], ["state"] = "output-available", ["providerExecuted"] = true,
                ["input"] = new JsonObject(), ["output"] = terminal["output"]!.DeepClone() }) });
        body["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"again"}]}"""));
        using var second = await host.PostAsync(Web, body.ToJsonString(), KalpaKey);
        await GatewayTests.Success(second);
        var replay = (string?)host.Requests.Last().Body!["conversation"]![1]!["audio_wav_b64"];
        Assert.StartsWith("UklGR", replay);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Convert.FromBase64String(replay!)[44..]);
    }

    [Fact]
    public async Task LevantoLabs_maps_batched_predicate_choice_and_score_with_raw_metadata()
    {
        await using var host = await Start(_ => FixtureHost.Json("""
            {"model":"levanto-sage-v1.3","answers":{"p":{"type":"noul","noul":0.8},
              "c":{"type":"choice","choice":"option-1","probabilities":{"option-0":0.25,"option-1":0.75},"confidence":0.75},
              "s":{"type":"score","score":0.8,"probabilities":{"0":0.2,"1":0.8},"confidence":0.8}},
             "usage":{"input_tokens":20,"output_tokens":5},"future_response":{"details":[1,null]},"api_key":"sage-fixture-secret"}
            """));
        using var response = await host.PostAsync("/v1/decisions", $$"""
            {"model":"{{Sage}}","input":"sample","reasoning":"on","future_option":{"details":[2,null]},"questions":[
             {"type":"predicate","name":"p","instructions":"Is it ready?"},
             {"type":"choice","name":"c","instructions":"Pick","choices":[{"value":true,"description":"a"},{"value":"true","description":"b"}]},
             {"type":"score","name":"s","instructions":"Rate","levels":[{"label":"low"},{"label":"high"}]}]}
            """, SageKey);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("true", (string?)result["answers"]![1]!["choice"]);
        Assert.True((bool)result["answers"]![1]!["probabilities"]![0]!["value"]!);
        Assert.Equal(0.8, (double)result["answers"]![2]!["score"]!);
        Assert.Equal(25, (int)result["usage"]!["total_tokens"]!);
        Assert.Equal(1, (int)result["providerMetadata"]!["levantolabs"]!["future_response"]!["details"]![0]!);
        Assert.DoesNotContain(SageKey.Item2, result.ToJsonString());
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/v1/systemone", upstream.Path);
        Assert.Equal("Bearer " + SageKey.Item2, upstream.Headers["Authorization"]);
        Assert.Equal("on", (string?)upstream.Body!["reasoning"]);
        Assert.Equal("noul", (string?)upstream.Body["questions"]!["p"]!["type"]);
        Assert.Equal(2, (int)upstream.Body["future_option"]!["details"]![0]!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LevantoLabs_routes_images_or_grounding_to_Sage_Decide(bool image)
    {
        await using var host = await Start(_ =>
        {
            var response = FixtureHost.Json("""{"id":"p","result":{"answer":"yes","probability":0.91},"meta":{"model":"levanto-sage-v1.3","usage":{"input_tokens":3,"output_tokens":1}},"extra":{"citations":["sample"]}}""");
            response.Headers.TryAddWithoutValidation("X-Request-ID", "sage-request");
            response.Headers.TryAddWithoutValidation("Set-Cookie", "credential=secret");
            return response;
        });
        var body = JsonNode.Parse("""{"reasoning":"provider-default","questions":{"p":{"type":"boolean","instructions":"Is this valid?"}}}""")!.AsObject();
        body["model"] = Sage;
        body["state"] = JsonNode.Parse(image
            ? """[{"type":"text","text":"context"},{"type":"file","mediaType":"image/png","data":{"type":"data","data":"AQID"}}]"""
            : """[{"type":"json","value":{"evidence":"context"}}]""");
        if (!image) body["providerOptions"] = JsonNode.Parse("""{"levantolabs":{"grounding":{"trigger":"always","future":true}}}""");
        using var response = await host.PostAsync("/api/decisions", body.ToJsonString(), SageKey);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("0.91", wire);
        Assert.Contains("sample", wire);
        Assert.Contains("sage-request", wire);
        Assert.DoesNotContain("credential=secret", wire);
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/decide", upstream.Path);
        Assert.Equal("yesno", (string?)upstream.Body!["question"]!["kind"]);
        Assert.Equal("auto", (string?)upstream.Body["reasoning"]);
        if (image) { Assert.Equal("image", (string?)upstream.Body["content"]!["kind"]); Assert.Equal("context", (string?)upstream.Body["content"]!["text"]); }
        else { Assert.True((bool)upstream.Body["grounding"]!["future"]!); Assert.Equal("context", (string?)upstream.Body["content"]!["evidence"]); }
    }

    [Fact]
    public async Task Keyed_discovery_exposes_KalpaLabs_voice_variants_and_LevantoLabs_decision_models()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => FixtureHost.Json("""{"data":[{"id":"kalpa-tts-1","display_name":"Kalpa TTS","modes":["tts","converse"],"languages":["en","hi"],"speakers":["0","1"]},{"id":"unused","modes":["other"]}]}"""),
            "/v1/voices" => FixtureHost.Json("""{"data":[{"id":"asha","name":"Asha","gender":"female","models":["kalpa-tts-1"]},{"id":"other","models":["other-model"]}]}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.GetAsync("/v1/models", KalpaKey, SageKey);
        var data = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray();
        Assert.Equal("speech", (string?)Assert.Single(data, m => (string?)m!["id"] == Kalpa + "/asha")!["type"]);
        Assert.Equal("decision", (string?)Assert.Single(data, m => (string?)m!["id"] == Sage)!["type"]);
        Assert.Contains(data, m => (string?)m!["id"] == "levantolabs/sage-latest");
        Assert.DoesNotContain(data, m => ((string?)m!["id"])?.Contains("unused", StringComparison.Ordinal) == true);
        Assert.Equal(2, host.Requests.Count);
        Assert.All(host.Requests, req => Assert.Equal("Bearer " + KalpaKey.Item2, req.Headers["Authorization"]));
    }

    [Fact]
    public async Task Invalid_media_and_decision_inputs_are_rejected_before_upstream_calls()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Unexpected upstream call."));
        using var speech = await host.PostAsync("/api/speech/stream", $$$"""
            {"model":"{{{Kalpa}}}","text":[{"type":"text","text":"hi"}],"outputFormat":{"type":"wav"}}
            """, KalpaKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, speech.StatusCode);
        using var chat = await host.PostAsync(Chat, $$$"""
            {"model":"{{{Kalpa}}}","messages":[{"role":"user","content":[{"type":"input_audio","input_audio":{"format":"wav","data":"!"}} ]}]}
            """, KalpaKey);
        Assert.Equal(HttpStatusCode.BadRequest, chat.StatusCode);
        using var decision = await host.PostAsync("/v1/decisions", $$"""
            {"model":"{{Sage}}","input":"test","grounding":{"trigger":"always"},"questions":[
                {"type":"predicate","instructions":"One"},{"type":"predicate","instructions":"Two"}]}
            """, SageKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, decision.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Cancelling_KalpaLabs_speech_stream_cancels_the_upstream_read()
    {
        var source = new PausedStream("event: meta\ndata: {\"sample_rate\":24000}\n\n");
        await using var host = await Start(_ => new(HttpStatusCode.OK) { Content = new StreamContent(source) { Headers = { ContentType = new("text/event-stream") } } });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/speech/stream")
        {
            Content = new StringContent($$"""{"model":"{{Kalpa}}","text":[{"type":"text","text":"hello"}]}""", Encoding.UTF8, "application/json")
        };
        request.Headers.Add(KalpaKey.Item1, KalpaKey.Item2);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = host.Client.SendAsync(request, stop.Token);
        await source.Waiting.Task.WaitAsync(stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await source.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class PausedStream(string prefix) : MemoryStream(Encoding.UTF8.GetBytes(prefix))
    {
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return await base.ReadAsync(buffer, cancellationToken);
            Waiting.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            return 0;
        }
    }

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply, bool keylessFlatseek = false)
        => FixtureHost.StartAsync(reply, configure: services => services.AddFlatseek().AddKalpaLabs().AddLevantoLabs(),
            configureHost: builder => builder.Configuration["Providers:flatseek:AllowKeylessModelListing"] = keylessFlatseek.ToString(),
            additionalHttpClients: ["flatseek", "kalpalabs", "levantolabs"]);

    private static HttpResponseMessage KalpaWav(bool converse)
    {
        var audio = $$"""{"format":"wav","data_b64":"{{Wav}}","sample_rate":24000}""";
        return FixtureHost.Json(converse ? $$"""{"reply":{"text":"kalpa reply","audio":{{audio}}},"future_response":[1,null]}"""
            : $$"""{"audio":{{audio}},"future_response":[1,null]}""");
    }

    private static HttpResponseMessage KalpaSse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""
            event: meta
            data: {"sample_rate":24000,"meta_extra":true}

            event: audio
            data: {"pcm_b64":"AQIDBA=="}

            event: end
            data: {"sample_rate":24000,"text":"kalpa reply","usage":{"input_chars":5},"future_response":[1,null],"api_key":"kalpa-fixture-secret"}
            """, Encoding.UTF8, "text/event-stream")
    };
}
