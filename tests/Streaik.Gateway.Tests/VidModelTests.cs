using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using static Streaik.Gateway.Tests.FixtureHost;
using static Streaik.Gateway.Tests.GatewayTests;

namespace Streaik.Gateway.Tests;

public sealed class VidModelTests
{
    private static readonly (string Name, string Value) Key = ("X-VidModel-Key", "vm-fixture");
    private const string Video = "/openapi/v1/aigc/video-generation/tasks";
    private const string Image = "/openapi/v1/aigc/image-generation/tasks";
    private const string Query = "/openapi/v1/tasks/3822608622070754916";
    private const string Pending = """{"taskId":"3822608622070754916","taskStatus":"PENDING"}""";
    private const string Running = """{"taskId":"3822608622070754916","taskStatus":"RUNNING"}""";
    private const string ImageRequest = """{"model":"vidmodel/vidgen1.0-facesync-image","prompt":"portrait"}""";
    private const string Source = """[{"type":"referenceVideo","url":"https://media.example/source.mp4"}]""";

    private sealed class Clock(bool pause = false) : TimeProvider
    {
        public readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Waiting.TrySetResult();
            return base.CreateTimer(callback, state, pause ? Timeout.InfiniteTimeSpan : TimeSpan.Zero, period);
        }
    }

    private static Task<FixtureHost> Host(Func<UpstreamRequest, HttpResponseMessage> reply, Clock? clock = null)
        => StartAsync(reply, configure: services =>
        {
            services.AddStreaikReferences();
            services.AddSingleton<TimeProvider>(clock ?? new Clock());
        }, vidModelOpenInferHetaf: true);

    private static HttpResponseMessage Media(string type, string bytes)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes(bytes)) { Headers = { ContentType = new(type) } } };

    [Fact]
    public async Task Discovery_uses_only_the_generation_spec()
    {
        await using var host = await Host(r => throw new InvalidOperationException(r.Path));
        using var response = await host.GetAsync("/v1/models", Key);
        var models = JsonNode.Parse(await Success(response))!["data"]!.AsArray()
            .Where(item => ((string)item!["id"]!).StartsWith("vidmodel/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(17, models.Length);
        Assert.Equal(10, models.Count(m => (string?)m!["type"] == "video"));
        Assert.Equal(7, models.Count(m => (string?)m!["type"] == "image"));
        Assert.DoesNotContain(models, m => !((string)m!["id"]!).StartsWith("vidmodel/vid", StringComparison.Ordinal));
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("vidgen2.0-i2v")]
    [InlineData("vidgen2.0-video-extend")]
    [InlineData("vidvox2.0-i2v")]
    [InlineData("vidvox2.0-turbo-i2v")]
    [InlineData("vidvox2.0-r2v")]
    [InlineData("vidvox2.0-turbo-r2v")]
    [InlineData("vidvox2.0-t2v")]
    [InlineData("vidvox2.0-turbo-t2v")]
    [InlineData("vidvox2.0-video-edit")]
    [InlineData("vidvox2.0-turbo-video-edit")]
    public async Task Video_schemas_and_protected_polling(string model)
    {
        var polls = 0;
        await using var host = await Host(r => r.Path switch
        {
            Video => Json(Pending),
            Query when ++polls == 1 => Json(Running),
            Query => Json("""{"taskId":"3822608622070754916","taskStatus":"SUCCEEDED","videoUrl":"https://cdn.example/v.mp4?sig=private"}"""),
            "/v.mp4?sig=private" => Media("video/mp4", "abc"),
            _ => throw new InvalidOperationException(r.Path)
        });
        var input = new JsonObject { ["model"] = "vidmodel/" + model, ["prompt"] = "motion", ["duration"] = 10, ["generateAudio"] = true };
        var options = new JsonObject { ["callbackUrl"] = "https://callback.example/job" };
        if (model.EndsWith("-i2v", StringComparison.Ordinal)) input["image"] = JsonNode.Parse("""{"type":"url","url":"https://media.example/in.png"}""");
        if (model.EndsWith("-r2v", StringComparison.Ordinal) || model.EndsWith("-video-edit", StringComparison.Ordinal)) options["media"] = JsonNode.Parse(Source);
        if (model.EndsWith("-extend", StringComparison.Ordinal))
        {
            options["sourceTaskId"] = 3822608622070754916L;
            options["partialAudio"] = false;
        }
        input["providerOptions"] = new JsonObject { ["vidmodel"] = options };
        using var started = await host.PostAsync("/api/videos", input.ToJsonString(), Key);
        var operation = (string)JsonNode.Parse(await Success(started))!["operation"]!;
        Assert.DoesNotContain("3822608622070754916", operation);
        var body = Assert.Single(host.Requests).Body!;
        Assert.Equal(model, (string?)body["model"]);
        Assert.Equal("https://callback.example/job", (string?)body["callbackUrl"]);
        Assert.Null(body["generateAudio"]);
        if (model.StartsWith("vidgen", StringComparison.Ordinal))
        {
            Assert.True((bool?)body["outputAudio"]);
            Assert.Null(body["resolution"]);
            Assert.Null(body["ratio"]);
            if (options.ContainsKey("sourceTaskId"))
            {
                Assert.Equal(3822608622070754916L, (long?)body["sourceTaskId"]);
                Assert.False((bool?)body["partialAudio"]);
                Assert.Null(body["media"]);
            }
        }
        else
        {
            Assert.Equal("720p", (string?)body["resolution"]);
            Assert.Null(body["outputAudio"]);
            if (model.EndsWith("-edit", StringComparison.Ordinal)) { Assert.Null(body["duration"]); Assert.Null(body["ratio"]); }
            else Assert.Equal("adaptive", (string?)body["ratio"]);
        }
        if (model.EndsWith("-i2v", StringComparison.Ordinal)) Assert.Equal("firstFrame", (string?)body["media"]![0]!["type"]);
        if (model.EndsWith("-t2v", StringComparison.Ordinal)) Assert.Null(body["media"]);
        if (options.ContainsKey("media")) Assert.True(JsonNode.DeepEquals(options["media"], body["media"]));
        using var pending = await host.GetAsync("/api/videos/" + operation, Key);
        Assert.Contains("RUNNING", await Success(pending));
        using var completed = await host.GetAsync("/api/videos/" + operation, Key);
        var result = await Success(completed);
        Assert.Contains("YWJj", result);
        Assert.DoesNotContain("sig=private", result);
        Assert.All(host.Requests.Take(3), r => Assert.Equal("Bearer vm-fixture", r.Headers["Authorization"]));
        Assert.False(host.Requests.Last().Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData("vidgen1.0-facesync-image", "768:1152")]
    [InlineData("vidgen1.0-portraitlive-image", "768:1152")]
    [InlineData("vidgen1.0-skinreal-image", "768:1152")]
    [InlineData("vidgen1.0-stylesync-image", "896:1152")]
    [InlineData("vidgen1.0-image-edit", null)]
    [InlineData("vidvox1.0-image-edit", null)]
    [InlineData("vidvox1.0-image-edit-pro", null)]
    public async Task Image_schemas_poll_and_deliver_all_outputs(string model, string? size)
    {
        var polls = 0;
        await using var host = await Host(r => r.Path switch
        {
            Image => Json(Pending), Query when ++polls == 1 => Json(Running),
            Query => Json("""{"taskId":"3822608622070754916","taskStatus":"SUCCEEDED","imageUrls":["https://cdn.example/1.jpg","https://cdn.example/2.jpg"]}"""),
            "/1.jpg" => Media("image/jpeg", "abc"), "/2.jpg" => Media("image/jpeg", "def"),
            _ => throw new InvalidOperationException(r.Path)
        });
        var input = new JsonObject { ["model"] = "vidmodel/" + model, ["prompt"] = "portrait", ["n"] = 4 };
        if (size == null) input["images"] = JsonNode.Parse("""[{"image_url":"https://media.example/ref.jpg"}]""");
        else input["vidmodel"] = JsonNode.Parse("""{"media":[{"type":"faceImage","url":"https://media.example/ref.jpg"}]}""");
        if (model.StartsWith("vidvox", StringComparison.Ordinal)) input["vidmodel"] = new JsonObject { ["resolution"] = "2K" };
        using var response = await host.PostAsync(size == null ? "/v1/images/edits" : "/v1/images/generations", input.ToJsonString(), Key);
        var wire = await Success(response);
        Assert.Contains("YWJj", wire);
        Assert.Contains("ZGVm", wire);
        var sent = host.Requests.First().Body!;
        Assert.Equal(model, (string?)sent["model"]);
        Assert.Equal(4, (int?)sent["resultCount"]);
        Assert.Equal(size, (string?)sent["size"]);
        Assert.Equal(model.StartsWith("vidvox", StringComparison.Ordinal) ? "2K" : null, (string?)sent["resolution"]);
        Assert.Equal(size == null ? "referenceImage" : "faceImage", (string?)sent["media"]![0]!["type"]);
        Assert.Equal(2, polls);
        Assert.All(host.Requests.Where(r => r.Host == "api.vidmodel.ai"), r => Assert.Equal("Bearer vm-fixture", r.Headers["Authorization"]));
        Assert.All(host.Requests.Where(r => r.Host == "cdn.example"), r => Assert.DoesNotContain(r.Headers.Keys, k => k.Contains("Key") || k == "Authorization"));
    }

    [Theory]
    [InlineData("seedance2.0-t2v", "{}")]
    [InlineData("kling-v3-t2v", "{}")]
    [InlineData("wan-2.7-t2v", "{}")]
    [InlineData("vidgen2.0-video-extend", "{}")]
    [InlineData("vidvox2.0-video-edit", "{}")]
    [InlineData("vidvox2.0-r2v", "{\"duration\":20,\"media\":" + Source + "}")]
    [InlineData("vidvox2.0-t2v", "{\"callbackUrl\":\"http://example.org\"}")]
    [InlineData("vidvox2.0-i2v", "{\"media\":" + Source + "}")]
    [InlineData("vidgen1.0-stylesync-image", "{\"size\":\"768:1152\"}")]
    [InlineData("vidgen1.0-facesync-image", "{\"resultCount\":2}")]
    public async Task Invalid_requests_never_submit(string model, string options)
    {
        await using var host = await Host(r => throw new InvalidOperationException(r.Path));
        using var response = await host.PostAsync(model.Contains("image") ? "/v1/images/generations" : "/api/videos",
            $$$"""{"model":"vidmodel/{{{model}}}","prompt":"test","providerOptions":{"vidmodel":{{{options}}}}}""", Key);
        Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("FAILED")]
    [InlineData("UNKNOWN")]
    [InlineData("SUCCEEDED")]
    public async Task Failed_unknown_and_missing_outputs_stop_immediately(string state)
    {
        await using var host = await Host(r => r.Path == Image ? Json(Pending)
            : Json($$"""{"taskId":"3822608622070754916","taskStatus":"{{state}}","errorCode":"FileUnavailable","errorMsg":"bad input"}"""));
        using var response = await host.PostAsync("/v1/images/generations", ImageRequest, Key);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(2, host.Requests.Count);
        if (state == "FAILED") Assert.Contains("FileUnavailable", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Chat_video_extension_replays_task_digits_without_rounding()
    {
        await using var host = await Host(r => r.Path switch
        {
            Video => Json(Pending),
            Query => Json("""{"taskId":"3822608622070754916","taskStatus":"SUCCEEDED","videoUrl":"https://cdn.example/v.mp4"}"""),
            "/v.mp4" => Media("video/mp4", "abc"),
            _ => throw new InvalidOperationException(r.Path)
        });
        var input = Request("/api/chat", "vidmodel/vidgen2.0-video-extend", true);
        input["providerMetadata"] = JsonNode.Parse("""{"vidmodel":{"sourceTaskId":"3822608622070754915","outputAudio":true,"partialAudio":true}}""");
        using var response = await host.PostAsync("/api/chat", input.ToJsonString(), Key);
        var wire = await Success(response);
        Assert.Contains("generate_video", wire);
        Assert.Contains("YWJj", wire);
        var sent = host.Requests.First().Body!;
        Assert.Equal(3822608622070754915L, (long?)sent["sourceTaskId"]);
        Assert.True((bool?)sent["partialAudio"]);
    }

    [Fact]
    public async Task Rejected_creation_surfaces_the_native_error_without_polling()
    {
        await using var host = await Host(_ => Json("""{"errorCode":"InvalidParameter","errorMsg":"invalid face image"}""", HttpStatusCode.BadRequest));
        using var response = await host.PostAsync("/v1/images/generations", ImageRequest, Key);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Contains("invalid face image", await response.Content.ReadAsStringAsync());
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task Polling_is_bounded_even_when_tasks_never_complete()
    {
        await using var host = await Host(_ => Json(Pending));
        using var response = await host.PostAsync("/v1/images/generations", ImageRequest, Key);
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal(150, host.Requests.Count(r => r.Path == Query));
    }

    [Fact]
    public async Task Caller_cancellation_interrupts_the_poll_delay()
    {
        var clock = new Clock(true);
        await using var host = await Host(_ => Json(Pending), clock);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/images/generations") { Content = new StringContent(ImageRequest, Encoding.UTF8, "application/json") };
        request.Headers.Add(Key.Name, Key.Value);
        using var cancellation = new CancellationTokenSource();
        var pending = host.Client.SendAsync(request, cancellation.Token);
        await clock.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(2, host.Requests.Count);
    }
}
