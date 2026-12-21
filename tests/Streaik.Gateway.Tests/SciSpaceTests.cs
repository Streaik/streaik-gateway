using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Xunit;

namespace Streaik.Gateway.Tests;

public sealed class SciSpaceTests
{
    private const string Model = "scispace/agent", Task = "/v1/tasks/task_test";
    private static readonly (string, string) Key = ("X-SciSpace-Key", "scispace-fixture-key");
    private static readonly string Output = JsonNode.Parse("""
        {"text":"The findings [1] [2]","citations":[{"type":"paper","index":1,"label":"[1]","title":"Study","doi":"10.1234/fixture"},
          {"type":"file","index":2,"label":"[2]","file_id":"file_existing","path":"/input.pdf","page":7}],
          "artifacts":[{"id":"file_report","scope_id":"task_test","path":"/report.csv","name":"report.csv","mime_type":"text/csv","size_bytes":3}]}
        """)!.ToJsonString();

    [Fact]
    public async Task Models_require_a_key_without_a_billable_discovery_request()
    {
        await using var host = await Start(_ => throw new InvalidOperationException("Discovery is local."));
        using var anonymous = await host.GetAsync("/v1/models");
        Assert.DoesNotContain(Model, await GatewayTests.Success(anonymous));
        using var keyed = await host.GetAsync("/v1/models", Key);
        var models = JsonNode.Parse(await GatewayTests.Success(keyed))!["data"]!.AsArray();
        var model = Assert.Single(models, model => (string?)model?["id"] == Model)!;
        Assert.Equal("language", (string?)model["type"]);
        Assert.Equal("agent", (string?)Assert.Single(model["tags"]!.AsArray()));
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("/api/chat")]
    [InlineData("/v1/responses")]
    [InlineData("/v1/messages")]
    [InlineData("/v1/chat/completions")]
    public async Task Bridges_stream_only_the_final_answer_and_keep_run_metadata(string route)
    {
        await using var host = await Start(request => request.Path switch
        {
            "/v1/tasks" => Created(1),
            Task + "/events" => Events(Run(1)),
            "/v1/files/file_report/content" => new() { Content = new StringContent("a,b", Encoding.UTF8, "text/csv") },
            _ => throw new InvalidOperationException(request.Path)
        });
        var payload = route switch
        {
            "/api/chat" => """{"model":"scispace/agent","messages":[{"id":"u1","role":"user","parts":[{"type":"text","text":"Question"}]}]}""",
            "/v1/responses" => """{"model":"scispace/agent","stream":true,"input":"Question"}""",
            "/v1/messages" => """{"model":"scispace/agent","stream":true,"max_tokens":800,"messages":[{"role":"user","content":"Question"}]}""",
            _ => """{"model":"scispace/agent","stream":true,"stream_options":{"include_usage":true},"messages":[{"role":"user","content":"Question"}]}"""
        };
        using var response = await host.PostAsync(route, payload, Key);
        var stream = await GatewayTests.Success(response);
        Assert.Contains("The findings [1] [2]", stream);
        Assert.Contains("doi.org/10.1234/fixture", stream);
        Assert.Contains("scispace_task", stream);
        Assert.Contains("scispace_artifact", stream);
        Assert.Contains("YSxi", stream);
        Assert.Contains("0.125", stream);
        Assert.Contains("progress-only", stream);
        foreach (var frame in stream.Split('\n').Where(line => line.StartsWith("data: {")).Select(line => JsonNode.Parse(line[6..])!))
        {
            var answer = (string?)frame["type"] switch
            {
                "text-delta" or "response.output_text.delta" => (string?)frame["delta"],
                "content_block_delta" when (string?)frame["delta"]?["type"] == "text_delta" => (string?)frame["delta"]?["text"],
                _ => frame["choices"] is JsonArray { Count: > 0 } choices ? (string?)choices[0]?["delta"]?["content"] : null
            };
            Assert.NotEqual("progress-only", answer);
        }
        Assert.DoesNotContain(Key.Item2, stream);
        Assert.All(host.Requests, request =>
        {
            Assert.Equal(Key.Item2, request.Headers["api-key"]);
            Assert.Equal("2026-10-19", request.Headers["SciSpace-Version"]);
            Assert.Equal("api.scispace.com", request.Host);
        });
    }

    [Fact]
    public async Task Uploads_go_before_creation_and_only_temporary_files_are_cleaned_up()
    {
        var uploads = 0;
        var index = 0;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/files" => FixtureHost.Json($$"""{"id":"file_temp{{++uploads}}"}"""),
            "/v1/tasks" => Created(++index),
            Task => Snapshot(Run(index), "completed"),
            "/v1/files/file_report/content" => FixtureHost.Json("{}", HttpStatusCode.NotFound),
            "/v1/files/file_temp1" or "/v1/files/file_temp2" => new(HttpStatusCode.OK),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/responses", """
          {"model":"scispace/agent","input":[{"role":"user","content":[{"type":"input_text","text":"Compare"},
          {"type":"input_file","filename":"../notes.csv","file_data":"data:text/csv;base64,YSxi"},
          {"type":"input_file","filename":"notes.csv","file_data":"data:text/csv;base64,YSxi"}]}],
          "scispace":{"input":{"parameters":{"citation_style":"apa"}},"sources":[{"type":"files","ids":["file_existing"]}],"metadata":{"group":"fixture"}}}
          """, Key);
        var result = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal(0.125m, (decimal?)result["metadata"]?["gateway"]?["cost"]);
        Assert.Equal(12, (int?)result["usage"]?["total_tokens"]);
        Assert.Contains("artifact_download_unavailable", result.ToJsonString());
        var receipt = LatestReceipt(result);
        var next = new JsonObject { ["model"] = Model, ["input"] = new JsonArray(receipt.DeepClone(), new JsonObject { ["role"] = "user", ["content"] = "Follow up" }) };
        using var invalid = await host.PostAsync("/v1/responses", next.ToJsonString(), (Key.Item1, "another-key"));
        Assert.Equal(HttpStatusCode.Forbidden, invalid.StatusCode);
        using var follow = await host.PostAsync("/v1/responses", next.ToJsonString(), Key);
        Assert.Contains("The findings", await GatewayTests.Success(follow));
        var calls = host.Requests.ToArray();
        Assert.Equal(2, uploads);
        foreach (var upload in calls.Take(2))
        {
            Assert.StartsWith("multipart/form-data", upload.ContentType);
            Assert.True(upload.RawBody!.IndexOf("name=path", StringComparison.Ordinal) < upload.RawBody.IndexOf("name=file", StringComparison.Ordinal));
            Assert.Contains("/streaik/", upload.RawBody);
            Assert.DoesNotContain("../notes.csv", upload.RawBody);
        }
        Assert.NotEqual(calls[0].RawBody!.Split('\n').Single(line => line.StartsWith("/streaik/")), calls[1].RawBody!.Split('\n').Single(line => line.StartsWith("/streaik/")));
        var writes = calls.Where(request => request.Path == "/v1/tasks").Select(request => request.Body!).ToArray();
        Assert.Equal("apa", (string?)writes[0]["input"]?["parameters"]?["citation_style"]);
        var sources = Assert.Single(writes[0]["sources"]!.AsArray())!;
        Assert.Equal(3, sources["ids"]!.AsArray().Count);
        Assert.Equal("task_test", (string?)writes[1]["task_id"]);
        Assert.Equal("Follow up", (string?)writes[1]["input"]?["query"]);
        Assert.Null(writes[1]["sources"]);
        Assert.Equal(2, calls.Count(request => request.Method == "DELETE"));
        Assert.DoesNotContain(calls, request => request.Path.EndsWith("/stop") || request.Method == "DELETE" && request.Path.EndsWith("file_existing"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconnect_uses_event_cursor_and_falls_back_to_the_matching_run(bool expired)
    {
        var opened = 0;
        const string progress = """{"type":"event","seq":4,"method":"tools","params":{"namespace":[],"data":{"event":"tool-started","tool_name":"paper lookup"}}}""";
        await using var host = await Start(request => request.Path switch
        {
            "/v1/tasks" => Created(1),
            Task + "/events" when ++opened == 1 => FixtureHost.Sse(progress),
            Task + "/events" => Resume(request),
            Task => Snapshot(Run(1), "completed"),
            "/v1/files/file_report/content" => new(HttpStatusCode.NotFound),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/responses", """{"model":"scispace/agent","stream":true,"input":"Question"}""", Key);
        var stream = await GatewayTests.Success(response);
        Assert.Single(stream.Split('\n'), line => line.Contains("paper lookup"));
        Assert.Contains("response.completed", stream);
        Assert.Single(host.Requests, request => request.Path == "/v1/tasks");
        Assert.DoesNotContain(host.Requests, request => request.Path.EndsWith("/stop"));

        HttpResponseMessage Resume(FixtureHost.UpstreamRequest request)
        {
            Assert.Equal("4", request.Headers["Last-Event-ID"]);
            return expired ? new(HttpStatusCode.Gone) : FixtureHost.Sse(progress, Terminal(Run(1), 5));
        }
    }

    [Fact]
    public async Task Closing_the_client_stream_does_not_stop_or_delete_inputs_for_a_running_task()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var host = await Start(request => request.Path switch
        {
            "/v1/files" => FixtureHost.Json("""{"id":"file_temp1"}"""),
            "/v1/tasks" => Created(1),
            Task + "/events" => FixtureHost.Sse("""{"type":"event","seq":1,"method":"lifecycle","params":{"namespace":[],"data":{"event":"running"}}}"""),
            Task => Snapshot(Run(1, "running"), "running"),
            _ => throw new InvalidOperationException(request.Method + " " + request.Path)
        });
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses");
            request.Headers.Add(Key.Item1, Key.Item2);
            request.Content = new StringContent("""
                {"model":"scispace/agent","stream":true,"input":[{"role":"user","content":[{"type":"input_text","text":"Question"},
                  {"type":"input_file","filename":"data.csv","file_data":"data:text/csv;base64,YSxi"}]}]}
                """, Encoding.UTF8, "application/json");
            using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
            var received = false;
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
                if (line.Contains("\"active\":true")) { received = true; break; }
            Assert.True(received);
        }
        finally { await host.DisposeAsync(); }
        Assert.Single(host.Requests, request => request.Path == "/v1/tasks");
        Assert.DoesNotContain(host.Requests, request => request.Method == "DELETE" || request.Path.EndsWith("/stop"));
    }

    [Fact]
    public async Task Explicit_stop_uses_active_receipt_and_rejects_a_stale_run()
    {
        var upstreamRun = 1;
        await using var host = await Start(request => request.Path switch
        {
            "/v1/tasks" => Created(1),
            Task + "/events" => Events(Run(1, "cancelled")),
            Task => Snapshot(Run(upstreamRun, "running"), "running"),
            Task + "/stop" => Snapshot(Run(1, "cancelled"), "cancelled"),
            "/v1/files/file_report/content" => new(HttpStatusCode.NotFound),
            _ => throw new InvalidOperationException(request.Path)
        });
        using var response = await host.PostAsync("/v1/responses", """{"model":"scispace/agent","stream":true,"input":"Question"}""", Key);
        var stream = await GatewayTests.Success(response);
        var active = stream.Split('\n').Where(line => line.StartsWith("data: {")).Select(line => JsonNode.Parse(line[6..]))
            .First(frame => (bool?)frame?["item"]?["output"]?["active"] == true)!["item"]!["output"]!["receipt"]!;
        Assert.Contains("response.incomplete", stream);
        Assert.Contains("The findings", stream);
        Assert.DoesNotContain(host.Requests, request => request.Path.EndsWith("/stop"));
        var control = new JsonObject { ["model"] = Model, ["scispace"] = new JsonObject { ["session_reference"] = active.DeepClone(),
            ["session_input"] = new JsonObject { ["cancel"] = true, ["submission_id"] = Guid.NewGuid().ToString() } } };
        using var stop = await host.PostAsync("/v1/responses", control.ToJsonString(), Key);
        Assert.True((bool?)JsonNode.Parse(await GatewayTests.Success(stop))?["accepted"]);
        upstreamRun = 2;
        using var stale = await host.PostAsync("/v1/responses", control.ToJsonString(), Key);
        Assert.False((bool?)JsonNode.Parse(await GatewayTests.Success(stale))?["accepted"]);
        Assert.Single(host.Requests, request => request.Path.EndsWith("/stop"));
    }

    private static JsonNode LatestReceipt(JsonNode response) => response["output"]!.AsArray().Last(part => (string?)part?["name"] == "scispace_task")!;
    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> handler)
        => FixtureHost.StartAsync(handler, configure: services => services.AddSciSpace().AddStreaikReferences(), additionalHttpClients: ["scispace"]);
    private static HttpResponseMessage Created(int index) => FixtureHost.Json($$"""{"id":"task_test","index":{{index}},"status":"queued"}""");
    private static HttpResponseMessage Snapshot(string run, string status) => FixtureHost.Json($$"""{"id":"task_test","status":"{{status}}","usage":{"cost":19,"total_tokens":900},"runs":{"data":[{{run}}] } }""");
    private static string Run(int index, string status = "completed") => $$"""{"id":"run_{{index}}","task_id":"task_test","index":{{index}},"status":"{{status}}","stop_reason":"{{(status == "cancelled" ? "cancelled" : "end_turn")}}","usage":{"input_tokens":8,"output_tokens":4,"total_tokens":12,"cost":0.125,"unit":"USD"},"output":{{Output}}}""";
    private static string Terminal(string run, int seq = 2) => $$"""{"type":"event","seq":{{seq}},"method":"lifecycle","params":{"namespace":[],"data":{"event":"completed","run":{{run}} } } }""";
    private static HttpResponseMessage Events(string run) => FixtureHost.Sse(
        """{"type":"event","seq":1,"method":"messages","params":{"namespace":[],"data":{"event":"content-block-delta","delta":{"type":"text-delta","text":"progress-only"}}}}""",
        Terminal(run));
}
