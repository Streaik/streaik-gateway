using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;

namespace Streaik.Gateway.Tests;

public sealed class CastReaderTests
{
    private const string Model = "castreader/clone-v1";
    private static readonly (string Name, string Value) Key = ("X-CastReader-Key", "cr_live_key_fixture_secret");
    private static readonly byte[] Bytes = [1, 2, 3];

    [Fact]
    public async Task ModelsAndReadyVoicesUseAuthenticatedCursorDiscovery()
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => Catalog(),
            "/v1/voices?limit=100" => FixtureHost.Json("""{"data":[{"id":"voice_a","name":"Narrator","status":"ready"},{"id":"voice_b","status":"processing"}],"has_more":true,"next_cursor":"a+b/ c"}"""),
            "/v1/voices?limit=100&cursor=a%2Bb%2F%20c" => FixtureHost.Json("""{"data":[{"id":"voice_c","name":"Private","status":"ready"}],"has_more":false,"next_cursor":null}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.Empty(host.Requests);
        using var response = await host.GetAsync("/v1/models", Key);
        var result = await Json(response);
        var entries = result.GetProperty("data").EnumerateArray().ToArray();
        Assert.Collection(entries,
            model => { Assert.Equal(Model, model.GetProperty("id").GetString()); Assert.Equal("speech", model.GetProperty("type").GetString());
                Assert.Contains("8.00 USD per million normalized characters", model.GetProperty("description").GetString());
                Assert.DoesNotContain("realtime", model.GetRawText()); },
            voice => { Assert.Equal("castreader/voice_a", voice.GetProperty("id").GetString()); Assert.Equal("voice", voice.GetProperty("type").GetString()); },
            voice => Assert.Equal("castreader/voice_c", voice.GetProperty("id").GetString()));
        Assert.All(host.Requests, request => Assert.Equal("Bearer " + Key.Value, request.Headers["Authorization"]));
    }

    [Fact]
    public async Task MissingVoiceScopeDoesNotHideTheSpeechModel()
    {
        await using var host = await Start(request => request.Path == "/v1/models" ? Catalog()
            : FixtureHost.Json("""{"error":{"code":"scope_required","message":"Requires voices:read"}}""", HttpStatusCode.Forbidden));
        using var response = await host.GetAsync("/v1/models", Key);
        Assert.Equal(Model, Assert.Single((await Json(response)).GetProperty("data").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task NativeSpeechAcceptsNativeOptionsAndReturnsAudioAndOriginalHeaders()
    {
        await using var host = await Start(request => request.Path == "/v1/models" ? Catalog() : Audio("audio/mpeg", withUsage: true));
        using var response = await host.PostAsync("/v1/audio/speech", """
            {"model":"castreader/clone-v1","text":"Hello","voice_id":"voice_a","output_format":"mp3","language":"en","providerOptions":{"castreader":{"return_timestamps":true}}}
            """, ("Authorization", "Bearer " + Key.Value), ("Idempotency-Key", "example-direct:1"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/mpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Bytes, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("0.000024", Assert.Single(response.Headers.GetValues("X-Charged-USD")));
        Assert.Equal("/v1/requests/req_1/timestamps", Assert.Single(response.Headers.GetValues("X-Timestamps-URL")));
        Assert.True(response.Headers.CacheControl?.NoStore);
        var submit = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("/v1/audio/speech", submit.Path);
        Assert.Equal("example-direct:1", submit.Headers["Idempotency-Key"]);
        Assert.Equal("Bearer " + Key.Value, submit.Headers["Authorization"]);
        Assert.True(submit.Body!["return_timestamps"]!.GetValue<bool>());
        Assert.Equal("clone-v1", submit.Body["model"]!.GetValue<string>());
        Assert.Equal("voice_a", submit.Body["voice_id"]!.GetValue<string>());
        Assert.Null(submit.Body["providerOptions"]);
    }

    [Fact]
    public async Task RoutingCountsNormalizedCodePointsAndKeepsShortTextOnTheDirectRoute()
    {
        await using var host = await Start(request => request.Path == "/v1/models" ? Catalog(3) : Audio("audio/wav", withUsage: true));
        using var response = await host.PostAsync("/api/speech", """
            {"model":"castreader/clone-v1","text":"  e\u0301\r\n\ud83d\ude00 ","voice":"voice_a","language":"fr","outputFormat":"wav","speed":1}
            """, Key);
        var result = await Json(response);
        Assert.Equal("AQID", result.GetProperty("audio").GetProperty("base64").GetString());
        Assert.Equal("wav", result.GetProperty("audio").GetProperty("format").GetString());
        var metadata = result.GetProperty("providerMetadata");
        Assert.Equal(0.000024m, metadata.GetProperty("gateway").GetProperty("cost").GetDecimal());
        Assert.Equal(3, metadata.GetProperty("castreader").GetProperty("usage").GetProperty("billable_characters").GetInt32());
        var submit = Assert.Single(host.Requests, r => r.Method == "POST");
        Assert.Equal("/v1/audio/speech", submit.Path);
        Assert.Equal("fr", submit.Body!["language"]!.GetValue<string>());
        Assert.Equal("  e\u0301\r\n😀 ", submit.Body["text"]!.GetValue<string>());
        Assert.Equal(32, submit.Headers["Idempotency-Key"].Length);
    }

    [Fact]
    public async Task QueuedSpeechPollsOncePerIntervalAndDownloadsCompleteAudioWithoutResubmitting()
    {
        var count = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/models" => Catalog(3),
            "/v1/audio/jobs" => Job("queued", accepted: true),
            "/v1/audio/jobs/job_1" => Job(++count == 1 ? "running" : "succeeded"),
            "/v1/jobs/job_1/audio" => Audio("audio/wav"),
            _ => throw new InvalidOperationException(request.Path)
        }, new JobClock(autoPoll: true));
        using var response = await host.PostAsync("/api/speech", """
            {"model":"castreader/clone-v1","text":"Longer text","voice":"voice_a","outputFormat":"wav"}
            """, Key, ("Idempotency-Key", "example-queued:1"));
        var result = await Json(response);
        Assert.Equal("AQID", result.GetProperty("audio").GetProperty("base64").GetString());
        var metadata = result.GetProperty("providerMetadata");
        Assert.Equal(0.000088m, metadata.GetProperty("gateway").GetProperty("cost").GetDecimal());
        Assert.Equal("88", metadata.GetProperty("castreader").GetProperty("usage").GetProperty("charged_microusd").GetString());
        Assert.Equal("req_1", result.GetProperty("response").GetProperty("body").GetProperty("chunks")[0].GetProperty("requestId").GetString());
        Assert.Equal(new[] { "/v1/models", "/v1/audio/jobs", "/v1/audio/jobs/job_1", "/v1/audio/jobs/job_1", "/v1/jobs/job_1/audio" }, host.Requests.Select(r => r.Path));
        Assert.Equal("example-queued:1", Assert.Single(host.Requests, r => r.Method == "POST").Headers["Idempotency-Key"]);
        Assert.All(host.Requests.Where(r => r.Method == "GET"), r => Assert.False(r.Headers.ContainsKey("Idempotency-Key")));
    }

    [Fact]
    public async Task ChatReturnsFinalAudioThroughTheExistingProviderExecutedTool()
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => Catalog(), "/v1/audio/speech" => Audio("audio/mpeg"),
            _ => throw new InvalidOperationException(r.Path)
        });
        using var response = await host.PostAsync("/api/chat", """
            {"model":"castreader/clone-v1","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Hello"}]}],
             "providerMetadata":{"castreader":{"voice_id":"voice_a"}}}
            """, Key);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, wire);
        Assert.Contains("tool-output-available", wire);
        Assert.Contains("AQID", wire);
        Assert.Equal("voice_a", Assert.Single(host.Requests, r => r.Method == "POST").Body!["voice_id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("failed", HttpStatusCode.BadGateway)]
    [InlineData("cancelled", HttpStatusCode.Conflict)]
    [InlineData("expired", HttpStatusCode.Gone)]
    public async Task TerminalJobFailureNeverDownloadsOrRetries(string status, HttpStatusCode expected)
    {
        await using var host = await Start(r => r.Path switch
        {
            "/v1/models" => Catalog(3), "/v1/audio/jobs" => Job("queued", accepted: true),
            "/v1/audio/jobs/job_1" => Job(status), _ => throw new InvalidOperationException(r.Path)
        }, new JobClock(autoPoll: true));
        using var response = await host.PostAsync("/api/speech", LongSpeech, Key);
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(3, host.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadlineOrCallerCancellationStopsWaitingWithoutResubmitting(bool cancel)
    {
        var clock = new JobClock(autoPoll: false);
        await using var host = await Start(r => r.Path == "/v1/models" ? Catalog(3) : Job("queued", accepted: true), clock);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/speech") { Content = JsonContent.Create(JsonNode.Parse(LongSpeech)) };
        request.Headers.Add(Key.Name, Key.Value);
        var pending = host.Client.SendAsync(request, cts.Token);
        await clock.PollScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancel)
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        }
        else
        {
            clock.Expire!();
            using var response = await pending;
            Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        }
        Assert.Equal(new[] { "/v1/models", "/v1/audio/jobs" }, host.Requests.Select(r => r.Path));
    }

    [Theory]
    [InlineData("/api/speech/stream", "{\"model\":\"castreader/clone-v1\",\"text\":[{\"text\":\"hi\"}]}")]
    [InlineData("/v1/audio/speech", "{\"model\":\"castreader/clone-v1\",\"input\":\"hi\",\"voice\":\"voice_a\",\"stream_format\":\"sse\"}")]
    [InlineData("/v1/audio/speech", "{\"model\":\"castreader/clone-v1\",\"text\":\"hi\",\"voice_id\":\"voice_a\",\"stream\":true}")]
    public async Task StreamingDoesNotReachTheProvider(string route, string body)
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        using var response = await host.PostAsync(route, body, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task OverLimitTextAndRealtimeAreNotSentUpstream()
    {
        await using var host = await Start(r => throw new InvalidOperationException(r.Path));
        var body = JsonSerializer.Serialize(new { model = Model, voice = "voice_a", text = new string('a', 501) });
        using var oversized = await host.PostAsync("/api/speech", body, Key);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        using var realtime = await host.PostAsync("/v1/realtime/client_secrets", """{"session":{"model":"castreader/clone-v1"}}""", Key);
        Assert.False(realtime.IsSuccessStatusCode);
        Assert.Empty(host.Requests);
    }

    private const string LongSpeech = """{"model":"castreader/clone-v1","text":"Longer text","voice":"voice_a"}""";

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler, TimeProvider? clock = null)
        => FixtureHost.StartAsync(handler, configure: services =>
        {
            if (clock is not null) services.AddSingleton(clock);
            services.AddCastReader();
        }, additionalHttpClients: ["castreader"]);

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    private static HttpResponseMessage Catalog(int limit = 120) => FixtureHost.Json($$$"""
        {"data":[{"id":"clone-v1","revision":"cr-1","languages":["en","fr"],"formats":["mp3","wav"],"max_characters":{{{limit}}},"streaming":false,"price":{"currency":"usd","per_million_characters":"8.00","metering":"unicode-nfc-v1"}}]}
        """);

    private static HttpResponseMessage Job(string status, bool accepted = false) => FixtureHost.Json($$"""
        {"id":"job_1","status":"{{status}}","billableCharacters":11,"trialCharacters":0,"chargedMicrousd":"88","chunks":[{"ordinal":0,"requestId":"req_1"}]}
        """, accepted ? HttpStatusCode.Accepted : HttpStatusCode.OK);

    private static HttpResponseMessage Audio(string type, bool withUsage = false)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes) };
        response.Content.Headers.ContentType = new(type);
        if (withUsage)
        {
            response.Headers.Add("X-Billable-Characters", "3");
            response.Headers.Add("X-Trial-Characters", "1");
            response.Headers.Add("X-Charged-USD", "0.000024");
            response.Headers.Add("X-Timestamps-URL", "/v1/requests/req_1/timestamps");
        }
        return response;
    }

    private sealed class JobClock(bool autoPoll) : TimeProvider
    {
        public TaskCompletionSource PollScheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? Expire { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromSeconds(600)) Expire = () => callback(state);
            else if (dueTime == TimeSpan.FromSeconds(2))
            {
                PollScheduled.TrySetResult();
                if (autoPoll) return base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(1), period);
            }
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
    }
}
