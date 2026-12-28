using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers;
using Streaik.Tools;

namespace Streaik.Gateway.Tests;

public sealed class HostedToolTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hosted_Responses_prunes_an_internal_round_only_if_the_tool_call_survives(bool callAfterCompaction)
    {
        var rounds = 0;
        var checkpoint = new { type = "compaction", id = "cmp_hosted", encrypted_content = "opaque" };
        var update = new { type = "configuration_update", reasoning = new { effort = "high" } };
        var clock = new { type = "function_call", id = "fc_clock", call_id = "call_clock", name = HostedToolTurn.CurrentDateTime, arguments = "{}" };
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var input = request.Body!["input"]!.AsArray();
            if (++rounds == 1)
            {
                Assert.Single(input);
                object[] output = callAfterCompaction ? [checkpoint, update, clock] : [clock, checkpoint, update];
                return FixtureHost.Json(JsonSerializer.Serialize(new { id = "resp_hosted_compaction", model = "test", status = "completed", output }));
            }
            Assert.Equal(callAfterCompaction ? 4 : 5, input.Count);
            Assert.Equal(callAfterCompaction ? "compaction" : "user", (string?)input[0]![callAfterCompaction ? "type" : "role"]);
            Assert.Equal(clock.call_id, (string?)input[^1]!["call_id"]);
            Assert.Contains("utcNow", (string?)input[^1]!["output"]);
            return FixtureHost.Reply(request);
        }, services => services.AddStreaikHostedTools());

        using var response = await host.PostAsync("/v1/responses", """
            {"model":"openai/test","input":[{"role":"user","content":"What time is it?"}],
             "context_management":[{"type":"compaction","compact_threshold":1000}],
             "tools":[{"type":"date_time","name":"date_time","require_approval":"never"}]}
            """, Key);
        var output = JsonNode.Parse(await GatewayTests.Success(response))!["output"]!.AsArray();
        Assert.Equal("cmp_hosted", (string?)output[0]!["id"]);
        Assert.Equal("configuration_update", (string?)output[1]!["type"]);
        Assert.Equal(2, rounds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_Responses_program_resumes_a_gateway_tool_and_replays_the_signed_result(bool stream)
    {
        var rounds = 0;
        var caller = new { type = "program", caller_id = "call_program" };
        var program = new { type = "program", id = "cm_clock", call_id = "call_program", code = "text(await tools.get_current_date_time({}));", fingerprint = "opaque" };
        var clock = new { type = "function_call", id = "fc_clock", call_id = "call_clock", name = HostedToolTurn.CurrentDateTime,
            arguments = "{}", status = "completed", caller };
        var programOutput = new { type = "program_output", id = "cmo_clock", call_id = "call_program", result = "done", status = "completed" };
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var body = request.Body!;
            Assert.False((bool?)body["store"]);
            Assert.Null(body["previous_response_id"]);
            Assert.Null(body["streaik_mcp_history"]);
            var tool = Assert.Single(body["tools"]!.AsArray(), item => (string?)item?["name"] == clock.name)!;
            Assert.Equal("programmatic", (string?)Assert.Single(tool["allowed_callers"]!.AsArray()));
            switch (++rounds)
            {
                case 1: return Complete(program, clock);
                case 2:
                case 3:
                    var input = body["input"]!.AsArray();
                    var parent = Assert.Single(input, item => (string?)item?["type"] == "program")!;
                    var call = Assert.Single(input, item => (string?)item?["type"] == "function_call")!;
                    var output = Assert.Single(input, item => (string?)item?["type"] == "function_call_output")!;
                    Assert.True(input.IndexOf(parent) < input.IndexOf(call) && input.IndexOf(call) < input.IndexOf(output));
                    Assert.Equal("cm_clock", (string?)parent["id"]);
                    Assert.Equal("fc_clock", (string?)call["id"]);
                    Assert.Equal("call_clock", (string?)output["call_id"]);
                    Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(caller), output["caller"]));
                    Assert.Contains("utcNow", (string?)output["output"]);
                    return Complete(programOutput);
                default: throw new InvalidOperationException("Unexpected tool replay round.");
            }
        }, services => services.AddStreaikHostedTools());

        var request = JsonNode.Parse("""
            {"model":"openai/test","input":[{"role":"user","content":"What time is it?"}],
             "tools":[{"type":"programmatic_tool_calling"},{"type":"date_time","name":"date_time","allowed_callers":["programmatic"],"require_approval":"never"}]}
            """)!;
        request["stream"] = stream;
        using var first = await host.PostAsync("/v1/responses", request.ToJsonString(), Key);
        var wire = await GatewayTests.Success(first);
        var completed = stream ? GatewayTests.Part(wire, "response.completed")["response"]! : JsonNode.Parse(wire)!;
        var items = completed["output"]!.AsArray();
        Assert.Equal(new[] { "program", "mcp_call", "program_output" }, items.Select(item => (string?)item?["type"]));
        foreach (var item in items) request["input"]!.AsArray().Add(item!.DeepClone());
        request["streaik_mcp_history"] = completed["metadata"]!["streaik_mcp_history"]!.DeepClone();
        using var replay = await host.PostAsync("/v1/responses", request.ToJsonString(), Key);
        await GatewayTests.Success(replay);
        Assert.Equal(3, rounds);

        HttpResponseMessage Complete(params object[] output)
        {
            var json = JsonSerializer.Serialize(new { id = $"resp_clock_{rounds}", @object = "response", model = "test", status = "completed", output });
            return stream ? FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{json}}}""") : FixtureHost.Json(json);
        }
    }

    private static readonly (string Name, string Value) Key = ("x-openai-key", "fixture-key");
    private static readonly Uri Endpoint = new("https://inventory.example.test/mcp");
    [Theory]
    [InlineData("Development", "127.0.0.1", null, true)]
    [InlineData("Development", "::1", "http://localhost:3000", true)]
    [InlineData("Development", "127.0.0.1", "https://external.example.com", false)]
    [InlineData("Development", "192.168.1.9", null, false)]
    [InlineData("Production", "127.0.0.1", null, false)]
    public async Task Sample_setup_limits_loopback_to_local_development_requests(string environment, string remote, string? origin, bool loopback)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.Services.AddStreaikPublicHostedTools();
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        if (origin is not null) context.Request.Headers.Origin = origin;
        accessor.HttpContext = context;
        try
        {
            var access = scope.ServiceProvider.GetRequiredService<HostedToolAccess>();
            Assert.Equal(loopback, await access.AuthorizeMcp!("local", new Uri("http://localhost:8123/mcp"), ToolCaller.Direct, default) is not null);
            var grant = await access.AuthorizeMcp("public", Endpoint, ToolCaller.Direct, default);
            Assert.NotNull(grant);
            Assert.True(grant.AllowAllRequestHeaders);
            Assert.True(grant.AllowRequestAuthorization);
            Assert.Empty(grant.AllowedRequestHeaders);
            Assert.Null(await access.AuthorizeMcp("private", new Uri("https://192.168.1.9/mcp"), ToolCaller.Direct, default));
        }
        finally { accessor.HttpContext = null; }
    }

    [Fact]
    public async Task Hosted_skill_references_use_the_selected_provider_credential_without_rebinding_bearer_auth()
    {
        var reader = new SkillReader();
        await using var host = await FixtureHost.StartAsync(configure: services =>
        {
            services.AddStreaikPublicHostedTools();
            services.AddKeyedSingleton<ISkillReadProvider>("anthropic", reader);
        });
        const string body = """
            {"model":"openai/test","input":"hello","tools":[{"name":"skills","type":"skills","skills":[
              {"type":"skill_reference","skill_id":"anthropic/fixture","version":"1"}]}]}
            """;
        using var rejected = await host.PostAsync("/v1/responses", body, ("Authorization", "Bearer inference-only"));
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal(0, reader.Downloads);
        using var accepted = await host.PostAsync("/v1/responses", body, Key, ("X-Anthropic-Key", "skill-only"));
        Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
        Assert.Equal(1, reader.Downloads);
        Assert.Contains("\"activate_skill\"", host.Requests.Last().Body!["tools"]!.ToJsonString());
    }

    private sealed class SkillReader : ISkillReadProvider
    {
        public int Downloads { get; private set; }
        public IAsyncEnumerable<ProviderSkill> ListSkillsAsync(CancellationToken ct) => AsyncEnumerable.Empty<ProviderSkill>();
        public IAsyncEnumerable<ProviderSkillVersion> ListSkillVersionsAsync(string skillId, CancellationToken ct) => AsyncEnumerable.Empty<ProviderSkillVersion>();

        public Task<byte[]> DownloadSkillAsync(string skillId, string? version, CancellationToken ct)
        {
            Assert.Equal("fixture", skillId);
            Assert.Equal("1", version);
            Downloads++;
            using var memory = new MemoryStream();
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = new StreamWriter(archive.CreateEntry("fixture/SKILL.md").Open()))
                entry.Write("---\nname: fixture\ndescription: Fixture skill\n---\nRead me.");
            return Task.FromResult(memory.ToArray());
        }
    }

    [Fact]
    public async Task Hosted_plugins_register_skills_but_never_forward_the_archive_to_inference()
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var manifest = new StreamWriter(archive.CreateEntry("plugin.json").Open()))
                manifest.Write("""{"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"fixture"}""");
            using var skill = new StreamWriter(archive.CreateEntry("skills/example/SKILL.md").Open());
            skill.Write("---\nname: example\ndescription: Fixture skill\n---\nRead me.");
        }
        var data = Convert.ToBase64String(memory.ToArray());
        await using var host = await FixtureHost.StartAsync(configure: services => services.AddStreaikPublicHostedTools());
        var body = JsonSerializer.Serialize(new { model = "openai/test", input = "hello", tools = new[]
        {
            new { name = "plugins", type = "plugins", plugins = new[] { new { type = "base64", media_type = "application/zip", data } } }
        } });
        using var response = await host.PostAsync("/v1/responses", body, Key);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var upstream = host.Requests.Last().Body!.ToJsonString();
        Assert.Contains("activate_skill", upstream);
        Assert.Contains("fixture/example", upstream);
        Assert.DoesNotContain(data, upstream);
    }

    [Fact]
    public async Task Hosted_plugin_MCP_uses_a_safe_alias_and_resumes_with_the_original_tool_name()
    {
        const string label = "fixture/region.us:reports";
        const string callId = "call_plugin_report";
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var manifest = new StreamWriter(archive.CreateEntry("plugin.json").Open()))
                manifest.Write("""{"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"fixture"}""");
            using var mcp = new StreamWriter(archive.CreateEntry("mcp.json").Open());
            mcp.Write($$$"""
                {"$schema":"https://agent-plugins.org/schemas/1.0.0/mcp.schema.json","mcpServers":{
                  "region.us:reports":{"type":"streamable-http","url":"{{{Endpoint}}}"}
                }}
                """);
        }
        var data = Convert.ToBase64String(memory.ToArray());
        var calls = 0;
        string? alias = null;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.DoesNotContain(data, request.RawBody!);
            var tool = Assert.Single(request.Body!["tools"]!.AsArray())!;
            Assert.Equal("function", (string?)tool["type"]);
            var name = tool["name"]!.GetValue<string>();
            Assert.Matches(@"\A[A-Za-z0-9_-]{1,64}\z", name);
            if (alias is null)
            {
                alias = name;
                return FixtureHost.Json(Result(new { type = "function_call", id = "fc_plugin_report", call_id = callId, name, arguments = "{\"country\":\"Poland\"}" }));
            }

            Assert.Equal(alias, name);
            var input = request.Body["input"]!.AsArray();
            var call = Assert.Single(input, item => (string?)item?["type"] == "function_call")!;
            var output = Assert.Single(input, item => (string?)item?["type"] == "function_call_output")!;
            Assert.Equal(alias, (string?)call["name"]);
            Assert.Equal(callId, (string?)output["call_id"]);
            Assert.Contains("Found", (string?)output["output"]);
            return FixtureHost.Reply(request);
        }, configure: services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((server, endpoint, _, _) => ValueTask.FromResult(
                server == label && endpoint == Endpoint ? new McpEndpointAccess { ToolNames = new HashSet<string> { "lookup" } } : null),
                CreateMcpHandler: _ => new McpFixture(() => Interlocked.Increment(ref calls), observeCall: parameters =>
                {
                    Assert.Equal("lookup", parameters.GetProperty("name").GetString());
                    Assert.Equal("Poland", parameters.GetProperty("arguments").GetProperty("country").GetString());
                })));
        });
        var body = new JsonObject
        {
            ["model"] = "openai/test",
            ["input"] = JsonNode.Parse("""[{"role":"user","content":[{"type":"input_text","text":"Look up a report"}]}]"""),
            ["tools"] = JsonSerializer.SerializeToNode(new[]
            {
                new { name = "plugins", type = "plugins", plugins = new[] { new { type = "base64", media_type = "application/zip", data } } }
            })
        };
        using var first = await host.PostAsync("/v1/responses", body.ToJsonString(), Key);
        var response = JsonNode.Parse(await GatewayTests.Success(first))!;
        var pending = Assert.Single(response["output"]!.AsArray())!;
        Assert.Equal("mcp_approval_request", (string?)pending["type"]);
        Assert.Equal(label, (string?)pending["server_label"]);
        Assert.Equal("lookup", (string?)pending["name"]);
        Assert.Equal(0, calls);

        var history = body["input"]!.AsArray();
        history.Add(pending.DeepClone());
        history.Add(new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = (string?)pending["id"], ["approve"] = true });
        body["streaik_mcp_approvals"] = response["metadata"]!["streaik_mcp_approvals"]!.DeepClone();
        using var resumed = await host.PostAsync("/v1/responses", body.ToJsonString(), Key);
        var result = JsonNode.Parse(await GatewayTests.Success(resumed))!;
        var completed = Assert.Single(result["output"]!.AsArray(), item => (string?)item?["type"] == "mcp_call")!;
        Assert.Equal("completed", (string?)completed["status"]);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("always", false)]
    [InlineData("never", true)]
    public async Task Date_time_approval_on_responses_binds_the_call_and_honors_the_decision(string? policy, bool approve)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var input = request.Body!["input"]!.ToJsonString();
            if (input.Contains("clock-call", StringComparison.Ordinal))
            {
                Assert.Contains(approve ? "utcNow" : "declined", input);
                Assert.DoesNotContain("mcp_approval_response", input);
                return FixtureHost.Reply(request);
            }
            Assert.Equal(HostedToolTurn.CurrentDateTime, (string?)Assert.Single(request.Body["tools"]!.AsArray())!["name"]);
            return FixtureHost.Json(Result(new { type = "function_call", id = "fc_clock", call_id = "clock-call", name = HostedToolTurn.CurrentDateTime, arguments = "{}" }));
        }, services => services.AddStreaikHostedTools());
        var body = JsonNode.Parse("""{"model":"openai/test","input":[{"role":"user","content":"What time is it?"}],"tools":[{"name":"date_time","type":"date_time"}]}""")!.AsObject();
        if (policy is not null) body["tools"]![0]!["require_approval"] = policy;
        using var first = await host.PostAsync("/v1/responses", body.ToJsonString(), Key);
        var result = JsonNode.Parse(await GatewayTests.Success(first))!;
        if (policy == "never")
        {
            Assert.Equal(2, host.Requests.Count);
            Assert.DoesNotContain("mcp_approval_request", result.ToJsonString());
            return;
        }
        Assert.Single(host.Requests);
        var pending = Assert.Single(result["output"]!.AsArray())!;
        Assert.Equal("mcp_approval_request", (string?)pending["type"]);
        var input = body["input"]!.AsArray();
        var edited = pending.DeepClone();
        edited["arguments"] = "{\"edited\":true}";
        input.Add(edited);
        input.Add(new JsonObject { ["type"] = "mcp_approval_response", ["approval_request_id"] = (string?)pending["id"], ["approve"] = approve });
        body["streaik_mcp_approvals"] = result["metadata"]!["streaik_mcp_approvals"]!.DeepClone();
        using var tampered = await host.PostAsync("/v1/responses", body.ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.Forbidden, tampered.StatusCode);
        Assert.Single(host.Requests);
        input[1] = pending.DeepClone();
        using var resumed = await host.PostAsync("/v1/responses", body.ToJsonString(), Key);
        var final = JsonNode.Parse(await GatewayTests.Success(resumed))!;
        var done = Assert.Single(final["output"]!.AsArray(), item => (string?)item?["type"] == "mcp_call")!;
        Assert.Equal(approve ? "completed" : "failed", (string?)done["status"]);
        Assert.Equal(2, host.Requests.Count);
    }

    private const string ResourceSearchOnlyChat = """{"model":"openai/test","id":"one","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],"tools":[{"name":"resource_search","inputSchema":{"type":"object","resource_search":{}}}]}""";

    [Theory]
    [InlineData("/v1/responses", """{"model":"openai/test","input":"hello","tools":[{"name":"mcp","type":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp"}]}""")]
    [InlineData("/api/chat", """{"model":"openai/test","id":"one","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],"tools":[{"name":"mcp","inputSchema":{"type":"object","mcp":{"server_label":"inventory","server_url":"https://inventory.example.test/mcp"}}}]}""")]
    [InlineData("/api/chat", ResourceSearchOnlyChat)]
    public async Task Named_hosted_tools_fail_closed_when_disabled(string route, string body)
    {
        await using var host = await FixtureHost.StartAsync();
        using var result = await host.PostAsync(route, body, Key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Api_chat_with_hosting_enabled_does_not_forward_resource_search_without_resource_read()
    {
        await using var host = await FixtureHost.StartAsync(configure: services => services.AddStreaikHostedTools());
        using var result = await host.PostAsync("/api/chat", ResourceSearchOnlyChat, Key);
        Assert.Contains("hello", await GatewayTests.Success(result));
        var upstream = Assert.Single(host.Requests);
        Assert.Equal("/v1/responses", upstream.Path);
        Assert.Null(upstream.Body!["tools"]);
    }

    private static JsonObject McpRequest(string route, string? execution, string model = "openai/test")
    {
        var descriptor = new JsonObject
        {
            ["server_label"] = "inventory", ["server_url"] = Endpoint.AbsoluteUri, ["allowed_tools"] = new JsonArray("lookup"),
            ["headers"] = new JsonObject { ["Authorization"] = "Bearer mcp-only", ["X-Region"] = "eu" }
        };
        if (execution is not null) descriptor["execution"] = execution;
        if (route == "/api/chat") return new JsonObject
        {
            ["model"] = model, ["id"] = "chat-provider-mcp",
            ["messages"] = JsonNode.Parse("""[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}]"""),
            ["tools"] = new JsonArray(new JsonObject
            { ["name"] = "mcp", ["inputSchema"] = new JsonObject { ["type"] = "object", ["mcp"] = descriptor } })
        };
        descriptor["type"] = "mcp";
        descriptor["name"] = "mcp";
        return new JsonObject { ["model"] = model, ["input"] = "hello", ["tools"] = new JsonArray(descriptor) };
    }

    [Theory]
    [InlineData("/api/chat", "groq", "openai/gpt-oss-20b", "api.groq.com", "/openai/v1/chat/completions", "reasoning")]
    [InlineData("/v1/responses", "groq", "openai/gpt-oss-20b", "api.groq.com", "/openai/v1/responses", null)]
    [InlineData("/api/chat", "cerebras", "gpt-oss-120b", "api.cerebras.ai", "/v1/chat/completions", "reasoning")]
    [InlineData("/api/chat", "deepseek", "deepseek-flash", "api.deepseek.com", "/chat/completions", "reasoning_content")]
    [InlineData("/api/chat", "together", "zai-org/GLM-5.3", "api.together.ai", "/v1/chat/completions", "reasoning_content")]
    [InlineData("/v1/responses", "deepseek", "deepseek-flash", "api.deepseek.com", "/responses", null)]
    [InlineData("/v1/responses", "together", "zai-org/GLM-5.3", "api.together.ai", "/v1/responses", null)]
    public async Task Hosted_MCP_runs_locally_and_uses_the_ingress_transport(string route, string provider, string model,
        string upstreamHost, string path, string? reasoningField)
    {
        var web = route == "/api/chat";
        var replayReasoning = provider is "deepseek" or "together";
        var key = ($"x-{provider}-key", "inference-fixture-key");
        const string callId = "call_lookup";
        var calls = 0;
        var rounds = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(upstreamHost, request.Host);
            if (provider == "together" && request.Path.StartsWith("/v2/supported-models?", StringComparison.Ordinal))
                return FixtureHost.Json("""{"object":"list","data":[]}""");
            Assert.Equal(path, request.Path);
            Assert.Equal(web, request.Stream);
            Assert.Equal("Bearer inference-fixture-key", request.Headers["Authorization"]);
            Assert.False(request.Headers.ContainsKey("X-Region"));
            Assert.Contains(Endpoint.AbsoluteUri, request.RawBody!);
            Assert.Contains("modelContextProtocolServer", request.RawBody!);
            Assert.DoesNotContain("mcp-only", request.RawBody!);
            var body = request.Body!;
            Assert.Equal(model, (string?)body["model"]);
            Assert.Null(body["include"]);
            Assert.Null(body[web ? "input" : "messages"]);
            Assert.False((bool?)body["parallel_tool_calls"]);
            if (web && provider != "groq")
            {
                Assert.False((bool?)body["future_setting"]?["enabled"]);
                Assert.Null(body["n"]);
                Assert.Equal("auto", (string?)body["tool_choice"]);
            }
            var tool = Assert.Single(body["tools"]!.AsArray())!;
            Assert.Equal("function", (string?)tool["type"]);
            var function = web ? tool["function"]! : tool;
            var name = (string?)function["name"];
            Assert.Equal("lookup", name);
            Assert.Equal("object", (string?)function["parameters"]?["type"]);
            var history = body[web ? "messages" : "input"]!.AsArray();
            switch (Interlocked.Increment(ref rounds))
            {
                case 1:
                    if (!web)
                    {
                        var functionCall = new { type = "function_call", id = "fc_lookup", call_id = callId, name, arguments = "{\"country\":\"Poland\"}", status = "completed" };
                        if (!replayReasoning) return FixtureHost.Json(Result(functionCall));
                        var result = JsonNode.Parse(Result(functionCall))!;
                        result["output"]!.AsArray().Insert(0, JsonNode.Parse("""{"type":"reasoning","id":"rs_lookup","summary":[],"content":[{"type":"reasoning_text","text":"Look up Poland"}]}"""));
                        return FixtureHost.Json(result.ToJsonString());
                    }
                    Assert.Equal("medium", (string?)body["reasoning_effort"]);
                    return FixtureHost.Sse(
                        $$$$"""{"id":"chatcmpl_tool","choices":[{"index":0,"delta":{"role":"assistant","{{{{reasoningField}}}}":"Look up Poland"}}]}""",
                        $$$$"""{"id":"chatcmpl_tool","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"{{{{callId}}}}","type":"function","function":{"name":"{{{{name}}}}","arguments":"{\"country\":\"Poland\"}"}}]},"finish_reason":"tool_calls"}]}""",
                        "[DONE]");
                case 2 when web:
                    Assert.Equal("assistant", (string?)history[^2]?["role"]);
                    Assert.Equal(callId, (string?)history[^2]?["tool_calls"]?[0]?["id"]);
                    if (replayReasoning) Assert.Equal("Look up Poland", (string?)history[^2]?[reasoningField!]);
                    Assert.Equal(name, (string?)history[^2]?["tool_calls"]?[0]?["function"]?["name"]);
                    Assert.Equal("{\"country\":\"Poland\"}", (string?)history[^2]?["tool_calls"]?[0]?["function"]?["arguments"]);
                    Assert.Equal("tool", (string?)history[^1]?["role"]);
                    Assert.Equal(callId, (string?)history[^1]?["tool_call_id"]);
                    Assert.Contains("Found", (string?)history[^1]?["content"]);
                    break;
                case 2:
                    Assert.Equal("function_call", (string?)history[^2]?["type"]);
                    Assert.Equal(callId, (string?)history[^2]?["call_id"]);
                    if (replayReasoning) Assert.Equal("Look up Poland", (string?)history[^3]?["content"]?[0]?["text"]);
                    Assert.Equal("function_call_output", (string?)history[^1]?["type"]);
                    Assert.Equal(callId, (string?)history[^1]?["call_id"]);
                    Assert.Contains("Found", (string?)history[^1]?["output"]);
                    return FixtureHost.Reply(request with { Path = "/v1/responses" });
                case 3 when web:
                    Assert.DoesNotContain(callId, history.ToJsonString());
                    Assert.Equal("Poland found", (string?)history[^2]?["content"]);
                    if (replayReasoning) Assert.Equal("Found the result", (string?)history[^2]?[reasoningField!]);
                    Assert.Equal("Follow up", (string?)history[^1]?["content"]);
                    break;
                default: throw new InvalidOperationException("Unexpected hosted tool round.");
            }
            return FixtureHost.Sse(
                $$$$"""{"id":"chatcmpl_answer","choices":[{"index":0,"delta":{"role":"assistant","{{{{reasoningField}}}}":"Found the result","content":"Poland found"},"finish_reason":"stop"}]}""",
                provider == "groq" ? """{"id":"chatcmpl_answer","choices":[],"x_groq":{"usage":{"prompt_tokens":8,"completion_tokens":4,"total_tokens":12}}}"""
                    : """{"id":"chatcmpl_answer","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":4,"total_tokens":12}}""", "[DONE]");
        }, configure: services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(PublicMcpAccess.Create(allowLoopback: false, allowRequestCredentials: true) with
            {
                CreateMcpHandler = _ => new McpFixture(() => Interlocked.Increment(ref calls), observe: request =>
                {
                    Assert.Equal(Endpoint, request.RequestUri);
                    Assert.Equal("Bearer mcp-only", request.Headers.Authorization?.ToString());
                }, toolList: """{"tools":[{"name":"lookup","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},{"name":"update","inputSchema":{"type":"object"}}]}""")
            });
        }, compatibleChat: true);

        var body = McpRequest(route, null, $"{provider}/{model}");
        var descriptor = web ? body["tools"]![0]!["inputSchema"]!["mcp"]! : body["tools"]![0]!;
        descriptor["allowed_tools"] = new JsonObject { ["read_only"] = true };
        descriptor["require_approval"] = "never";
        if (web) body["reasoning"] = "medium";
        if (web && provider != "groq") body["providerMetadata"] = new JsonObject
        {
            [provider] = JsonNode.Parse("""{"parallel_tool_calls":true,"n":2,"stream":false,"tools":[],"tool_choice":"none","future_setting":{"enabled":false}}""")
        };
        using var response = await host.PostAsync(route, body.ToJsonString(), key);
        var wire = await GatewayTests.Success(response);
        Assert.Equal(2, rounds);
        Assert.Equal(1, calls);
        if (!web)
        {
            Assert.Contains("hello", wire);
            return;
        }

        var input = GatewayTests.Part(wire, "tool-input-available");
        var output = GatewayTests.Part(wire, "tool-output-available");
        Assert.True((bool?)input["providerExecuted"]);
        Assert.Equal(callId, (string?)input["toolCallId"]);
        Assert.Equal(callId, (string?)output["toolCallId"]);
        Assert.Contains("Found", output["output"]!.ToJsonString());
        Assert.Contains("Poland found", wire);
        Assert.Contains("Found the result", wire);
        Assert.Contains("\"promptTokens\":8", wire);
        Assert.DoesNotContain("Look up Poland", wire);

        var messages = body["messages"]!.AsArray();
        var activity = (JsonObject)input.DeepClone();
        activity["type"] = "dynamic-tool";
        activity["state"] = "output-available";
        activity["output"] = output["output"]!.DeepClone();
        var thought = new JsonObject { ["type"] = "reasoning", ["text"] = "Found the result",
            ["providerMetadata"] = GatewayTests.Part(wire, "reasoning-end")["providerMetadata"]!.DeepClone() };
        messages.Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(activity, thought,
            JsonNode.Parse("""{"type":"text","text":"Poland found"}""")) });
        messages.Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"Follow up"}]}"""));
        using var followUp = await host.PostAsync(route, body.ToJsonString(), key);
        Assert.Contains("Poland found", await GatewayTests.Success(followUp));
        Assert.Equal(3, rounds);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("/api/chat", "groq")]
    [InlineData("/v1/responses", "groq")]
    [InlineData("/api/chat", "cerebras")]
    [InlineData("/api/chat", "deepseek")]
    [InlineData("/v1/responses", "deepseek")]
    [InlineData("/api/chat", "together")]
    [InlineData("/v1/responses", "together")]
    public async Task Unsupported_provider_routes_do_not_forward_provider_executed_MCP_descriptors(string route, string provider)
    {
        await using var host = await FixtureHost.StartAsync(compatibleChat: true);
        using var response = await host.PostAsync(route, McpRequest(route, "server", $"{provider}/test").ToJsonString(), ($"x-{provider}-key", "fixture-key"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("/api/chat", null)]
    [InlineData("/v1/responses", null)]
    [InlineData("/api/chat", "client")]
    [InlineData("/v1/responses", "client")]
    public async Task Hosted_MCP_forwards_explicit_headers_to_the_MCP_endpoint_only(string route, string? execution)
    {
        var calls = 0;
        await using var host = await FixtureHost.StartAsync(configure: services =>
        {
            services.AddStreaikPublicHostedTools();
            var access = PublicMcpAccess.Create(allowLoopback: false, allowRequestCredentials: true);
            services.AddSingleton(access with { CreateMcpHandler = _ => new McpFixture(() => { }, observe: outgoing =>
            {
                calls++;
                Assert.Equal(Endpoint, outgoing.RequestUri);
                Assert.Equal("Bearer mcp-only", outgoing.Headers.GetValues("Authorization").Single());
                Assert.Equal("eu", outgoing.Headers.GetValues("X-Region").Single());
                Assert.False(outgoing.Headers.Contains(Key.Name));
            }) });
        });
        using var result = await host.PostAsync(route, McpRequest(route, execution).ToJsonString(), Key);
        await GatewayTests.Success(result);
        Assert.True(calls > 0);
        var body = host.Requests.Single().Body!.ToJsonString();
        Assert.Contains("\"name\":\"lookup\"", body);
        Assert.DoesNotContain("mcp-only", body);
        Assert.DoesNotContain("X-Region", body);
    }

    [Theory]
    [InlineData("/api/chat", false)]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/responses", false)]
    [InlineData("/v1/responses", true)]
    public async Task Provider_MCP_forwards_the_native_descriptor_without_a_local_harness(string route, bool readOnly)
    {
        await using var host = await FixtureHost.StartAsync(configure: services => services.AddSingleton(
            new HostedToolAccess((_, _, _, _) => throw new InvalidOperationException("Must not authorize an MCP connection."))));
        var request = McpRequest(route, "server");
        var descriptor = route == "/api/chat" ? request["tools"]![0]!["inputSchema"]!["mcp"]! : request["tools"]![0]!;
        if (readOnly) descriptor["allowed_tools"] = JsonNode.Parse("""{"read_only":true,"tool_names":["lookup"]}""");
        using var result = await host.PostAsync(route, request.ToJsonString(), Key);
        await GatewayTests.Success(result);
        var outbound = host.Requests.Single().Body!;
        var tool = Assert.Single(outbound["tools"]!.AsArray())!;
        Assert.Equal("mcp", (string?)tool["type"]);
        Assert.Equal("inventory", (string?)tool["server_label"]);
        Assert.Equal(Endpoint.AbsoluteUri, (string?)tool["server_url"]);
        Assert.True(JsonNode.DeepEquals(descriptor["allowed_tools"], tool["allowed_tools"]));
        Assert.Equal("Bearer mcp-only", (string?)tool["headers"]!["Authorization"]);
        Assert.Equal("eu", (string?)tool["headers"]!["X-Region"]);
        Assert.Null(tool["execution"]);
        Assert.Null(tool["name"]);
    }

    [Fact]
    public async Task Responses_rejects_native_MCP_read_only_when_provider_cannot_forward_the_filter()
    {
        await using var host = await FixtureHost.StartAsync();
        using var response = await host.PostAsync("/v1/responses", """
            {"model":"anthropic/test","input":"Look up inventory","tools":[{"type":"mcp","server_label":"inventory",
              "server_url":"https://inventory.example.test/mcp","allowed_tools":{"read_only":true}}]}
            """, ("x-anthropic-key", "inference-only"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("MCP read-only filter", await response.Content.ReadAsStringAsync());
        Assert.Empty(host.Requests);
    }

    [Theory]
    [InlineData("/api/chat")]
    [InlineData("/v1/responses")]
    public async Task Anthropic_provider_MCP_maps_bearer_auth_and_rejects_unrepresentable_headers(string route)
    {
        await using var host = await FixtureHost.StartAsync();
        var request = McpRequest(route, "server", "anthropic/test");
        var descriptor = route == "/api/chat" ? request["tools"]![0]!["inputSchema"]!["mcp"]! : request["tools"]![0]!;
        request[route == "/api/chat" ? "maxOutputTokens" : "max_output_tokens"] = 256;
        var key = ("x-anthropic-key", "inference-only");
        var version = ("anthropic-version", "2023-06-01");
        using var unsupported = await host.PostAsync(route, request.ToJsonString(), key, version);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Empty(host.Requests);

        descriptor["headers"]!.AsObject().Remove("X-Region");
        using var forwarded = await host.PostAsync(route, request.ToJsonString(), key, version);
        await GatewayTests.Success(forwarded);
        var upstream = Assert.Single(host.Requests);
        Assert.EndsWith("/v1/messages", upstream.Path);
        Assert.Contains("mcp-client-2026-11-21", upstream.Headers["anthropic-beta"]);
        var endpoint = Assert.Single(upstream.Body!["mcp_servers"]!.AsArray())!;
        Assert.Equal(Endpoint.AbsoluteUri, (string?)endpoint["url"]);
        Assert.Equal("mcp-only", (string?)endpoint["authorization_token"]);
        var toolset = Assert.Single(upstream.Body["tools"]!.AsArray())!;
        Assert.Equal("mcp_toolset", (string?)toolset["type"]);
        Assert.True((bool?)toolset["configs"]!["lookup"]!["enabled"]);
    }

    [Theory]
    [InlineData("/api/chat", true, false, false)]
    [InlineData("/api/chat", true, true, false)]
    [InlineData("/api/chat", true, false, true)]
    [InlineData("/v1/responses", true, false, false)]
    [InlineData("/v1/responses", true, true, false)]
    [InlineData("/v1/responses", false, true, false)]
    public async Task Anthropic_hosted_MCP_preserves_native_rounds_and_keeps_credentials_separate(string route, bool stream, bool mixed, bool attach)
    {
        const string providerUrl = "https://provider.example.test/mcp";
        const string listingBeta = "mcp-client-2026-09-15";
        const string filesBeta = "files-api-2025-04-14";
        const string artifact = "/v1/files/file_hosted";
        var chat = route == "/api/chat";
        var calls = 0;
        await using var host = await FixtureHost.StartAsync(upstream =>
        {
            if (attach && upstream.Path == "/v1/files") return FixtureHost.Json("""{"id":"file_input"}""");
            if (chat && upstream.Path == artifact) return FixtureHost.Json("""{"filename":"early-round.csv","downloadable":true}""");
            if (chat && upstream.Path == artifact + "/content") return new(HttpStatusCode.OK) { Content = new StringContent("total\n42\n") };
            Assert.Equal("/v1/messages", upstream.Path);
            var body = upstream.Body!;
            Assert.Equal(512, (int?)body["max_tokens"]);
            Assert.Equal("2026-10-21", upstream.Headers["anthropic-version"]);
            Assert.Contains(Endpoint.AbsoluteUri, upstream.RawBody!);
            Assert.Contains("modelContextProtocolServer", upstream.RawBody!);
            Assert.DoesNotContain("mcp-only", upstream.RawBody!);
            Assert.DoesNotContain("X-Region", upstream.RawBody!);
            Assert.Null(body["include"]);
            if (route == "/api/chat")
            {
                Assert.Equal("adaptive", (string?)body["thinking"]!["type"]);
                Assert.Equal("medium", (string?)body["output_config"]!["effort"]);
            }
            var tools = body["tools"]!.AsArray();
            var function = Assert.Single(tools, tool => ((string?)tool?["name"]) == "lookup")!;
            Assert.NotNull(function["input_schema"]);
            Assert.True((bool?)body["tool_choice"]!["disable_parallel_tool_use"]);
            if (mixed)
            {
                Assert.Equal(listingBeta, upstream.Headers["anthropic-beta"]);
                var endpoint = Assert.Single(body["mcp_servers"]!.AsArray())!;
                Assert.Equal(providerUrl, (string?)endpoint["url"]);
                Assert.Equal("upstream-only", (string?)endpoint["authorization_token"]);
                Assert.Equal("upstream", (string?)Assert.Single(tools, tool => (string?)tool?["type"] == "mcp_toolset")!["mcp_server_name"]);
            }
            else Assert.Null(body["mcp_servers"]);

            var messages = body["messages"]!.AsArray();
            if (attach)
            {
                var upload = Assert.Single(messages[0]!["content"]!.AsArray(), block => (string?)block?["type"] == "container_upload")!;
                Assert.Equal("file_input", (string?)upload["file_id"]);
                Assert.Contains(filesBeta, upstream.Headers["anthropic-beta"].Split(','));
            }
            if (messages.Count == 1)
            {
                var blocks = new List<string>();
                if (mixed)
                {
                    blocks.Add("""{"type":"mcp_tool_listing","mcp_server_name":"upstream","tools":[{"name":"status","input_schema":{"type":"object"}}]}""");
                    blocks.Add("""{"type":"mcp_tool_use","id":"mcptoolu_fixture","name":"status","server_name":"upstream","input":{}}""");
                    blocks.Add("""{"type":"mcp_tool_result","tool_use_id":"mcptoolu_fixture","is_error":false,"content":[{"type":"text","text":"Upstream result"}]}""");
                }
                if (chat)
                {
                    blocks.Add("""{"type":"server_tool_use","id":"srvtoolu_code","name":"bash_code_execution","input":{}}""");
                    blocks.Add("""{"type":"bash_code_execution_tool_result","tool_use_id":"srvtoolu_code","content":{"type":"bash_code_execution_result","stdout":"","stderr":"","return_code":0,"content":[{"type":"bash_code_execution_output","file_id":"file_hosted"}]}}""");
                }
                blocks.Add("""{"type":"thinking","thinking":"fixture thinking","signature":"fixture signature"}""");
                blocks.Add($$$"""{"type":"tool_use","id":"toolu_gateway","name":{{{function["name"]!.ToJsonString()}}},"input":{}}""");
                return AnthropicMcpFixtureReply(stream, "tool_use", blocks);
            }

            Assert.Equal(3, messages.Count);
            var assistant = messages[1]!["content"]!.AsArray();
            string[] expected = [.. (mixed ? new[] { "mcp_tool_listing", "mcp_tool_use", "mcp_tool_result" } : []),
                .. (chat ? new[] { "server_tool_use", "bash_code_execution_tool_result" } : []), "thinking", "tool_use"];
            Assert.Equal(expected, assistant.Select(block => (string?)block!["type"]));
            Assert.Equal("fixture signature", (string?)assistant[^2]!["signature"]);
            if (mixed) Assert.Equal("mcptoolu_fixture", (string?)assistant[2]!["tool_use_id"]);
            var result = Assert.Single(messages[2]!["content"]!.AsArray())!;
            Assert.Equal("tool_result", (string?)result["type"]);
            Assert.Equal("toolu_gateway", (string?)result["tool_use_id"]);
            Assert.Contains("Found", result["content"]!.ToJsonString());
            return FixtureHost.Reply(upstream);
        }, services =>
        {
            services.AddStreaikPublicHostedTools();
            var access = PublicMcpAccess.Create(allowLoopback: false, allowRequestCredentials: true);
            services.AddSingleton(access with { CreateMcpHandler = endpoint =>
            {
                Assert.Equal(Endpoint, endpoint);
                return new McpFixture(() => calls++, observe: outgoing =>
                {
                    Assert.Equal("Bearer mcp-only", outgoing.Headers.GetValues("Authorization").Single());
                    Assert.Equal("eu", outgoing.Headers.GetValues("X-Region").Single());
                    Assert.False(outgoing.Headers.Contains("x-api-key"));
                });
            } });
        });

        var request = McpRequest(route, "client", "anthropic/test");
        JsonNode Descriptor(JsonNode entry) => chat ? entry["inputSchema"]!["mcp"]! : entry;
        Descriptor(request["tools"]![0]!)["require_approval"] = "never";
        if (chat)
        {
            request["providerMetadata"] = JsonNode.Parse("""{"anthropic":{"max_tokens":512}}""");
            request["reasoning"] = "medium";
            if (attach)
            {
                request["providerMetadata"]!["anthropic"]!["tools"] = JsonNode.Parse("""[{"type":"code_execution_20260521","name":"code_execution"}]""");
                request["messages"]![0]!["parts"]!.AsArray().Add(JsonNode.Parse("""
                    {"type":"file","filename":"notes.txt","mediaType":"text/plain","url":"data:text/plain;base64,bm90ZXM="}
                    """));
            }
        }
        else
        {
            request["max_output_tokens"] = 512;
            request["stream"] = stream;
        }
        var headers = new List<(string, string)> { ("x-anthropic-key", "inference-only"), ("anthropic-version", "2026-10-21") };
        if (mixed)
        {
            var tool = McpRequest(route, "server")["tools"]![0]!.DeepClone();
            var descriptor = Descriptor(tool);
            descriptor["server_label"] = "upstream";
            descriptor["server_url"] = providerUrl;
            descriptor["headers"] = new JsonObject { ["Authorization"] = "Bearer upstream-only" };
            request["tools"]!.AsArray().Add(tool);
            headers.Add(("anthropic-beta", listingBeta));
        }
        using var response = await host.PostAsync(route, request.ToJsonString(), headers.ToArray());
        var wire = await GatewayTests.Success(response);
        Assert.Contains("hello", wire);
        if (mixed)
        {
            Assert.Contains("mcptoolu_fixture", wire);
            Assert.Contains(chat ? "mcp_tool_listing" : "mcp_list_tools", wire);
        }
        Assert.Equal(1, calls);
        Assert.Equal(2, host.Requests.Count(item => item.Path == "/v1/messages"));
        if (attach) Assert.Single(host.Requests, item => item.Path == "/v1/files" && item.Method == "POST");
        if (chat)
        {
            Assert.Contains("download_file", wire);
            Assert.Contains("early-round.csv", wire);
            Assert.Single(host.Requests, item => item.Path == artifact + "/content");
        }
    }

    [Theory]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/responses", false)]
    public async Task Google_provider_MCP_and_gateway_MCP_keep_execution_and_history_separate(string route, bool stream)
    {
        const string model = "google/gemini-3.8-flash";
        const string remoteUrl = "https://upstream.example.test/mcp";
        var localCalls = 0;
        var rounds = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal("/v1beta/interactions", request.Path);
            var tools = request.Body!["tools"]!.AsArray();
            var remote = Assert.Single(tools, tool => (string?)tool?["type"] == "mcp_server")!;
            Assert.Equal(remoteUrl, (string?)remote["url"]);
            var function = Assert.Single(tools, tool => ((string?)tool?["name"]) == "lookup")!;
            Assert.Null(function["headers"]);
            var input = request.Body["input"]!.AsArray();
            var steps = ++rounds == 1 ? $$$"""
                [{"type":"mcp_server_tool_call","id":"remote_1","name":"status","server_name":"upstream","arguments":{},"signature":"remote-call"},
                 {"type":"mcp_server_tool_result","call_id":"remote_1","name":"status","server_name":"upstream","signature":"remote-result","result":[{"type":"text","text":"Provider result"}]},
                 {"type":"function_call","id":"local_1","name":{{{function["name"]!.ToJsonString()}}},"arguments":{},"signature":"local-call"}]
                """ : """[{"type":"model_output","content":[{"type":"text","text":"Finished mixed turn"}]}]""";
            if (rounds == 2)
            {
                Assert.Equal(new[] { "user_input", "mcp_server_tool_call", "mcp_server_tool_result", "function_call", "function_result" }, input.Select(step => (string?)step?["type"]));
                Assert.Equal("remote-result", (string?)input[2]!["signature"]);
                Assert.Equal("local-call", (string?)input[3]!["signature"]);
                Assert.Equal("local_1", (string?)input[4]!["call_id"]);
                Assert.Contains("Found", input[4]!["result"]?.ToJsonString());
            }
            var result = new JsonObject { ["id"] = "native-round", ["status"] = rounds == 1 ? "requires_action" : "completed", ["steps"] = JsonNode.Parse(steps) };
            return stream ? FixtureHost.Sse(new JsonObject { ["event_type"] = "interaction.completed", ["interaction"] = result }.ToJsonString())
                : FixtureHost.Json(result.ToJsonString());
        }, services =>
        {
            services.AddStreaikPublicHostedTools();
            var access = PublicMcpAccess.Create(allowLoopback: false, allowRequestCredentials: true);
            services.AddSingleton(access with { CreateMcpHandler = endpoint =>
            {
                Assert.Equal(Endpoint, endpoint);
                return new McpFixture(() => localCalls++);
            } });
        }, liveProviders: true);
        var body = McpRequest(route, "client", model);
        if (route != "/api/chat") body["stream"] = stream;
        var remoteTool = McpRequest(route, "server", model)["tools"]![0]!.DeepClone();
        JsonNode Options(JsonNode tool) => route == "/api/chat" ? tool["inputSchema"]!["mcp"]! : tool;
        Options(body["tools"]![0]!)["require_approval"] = "never";
        Options(remoteTool)["server_label"] = "upstream";
        Options(remoteTool)["server_url"] = remoteUrl;
        Options(remoteTool)["allowed_tools"] = new JsonArray("status");
        body["tools"]!.AsArray().Add(remoteTool);
        using var response = await host.PostAsync(route, body.ToJsonString(), ("x-google-key", "gemini-test"));
        Assert.Contains("Finished mixed turn", await GatewayTests.Success(response));
        Assert.Equal(1, localCalls);
        Assert.Equal(2, rounds);
    }

    private static HttpResponseMessage AnthropicMcpFixtureReply(bool stream, string stop, IReadOnlyList<string> blocks)
    {
        if (!stream) return FixtureHost.Json($$$"""
            {"type":"message","id":"msg_mcp","model":"upstream-revision","role":"assistant","content":[{{{string.Join(",", blocks)}}}],"stop_reason":"{{{stop}}}","usage":{"input_tokens":10,"output_tokens":3}}
            """);
        var events = new List<string> { FixtureHost.MessageStart };
        for (var index = 0; index < blocks.Count; index++)
        {
            events.Add($$"""{"type":"content_block_start","index":{{index}},"content_block":{{blocks[index]}}}""");
            events.Add($$"""{"type":"content_block_stop","index":{{index}}}""");
        }
        events.Add($$$"""{"type":"message_delta","delta":{"stop_reason":"{{{stop}}}"},"usage":{"output_tokens":3}}""");
        events.Add(FixtureHost.MessageStop);
        return FixtureHost.Sse(events.ToArray());
    }

    [Theory]
    [InlineData("/api/chat", true)]
    [InlineData("/v1/responses", true)]
    [InlineData("/v1/responses", false)]
    public async Task Anthropic_provider_MCP_replays_new_beta_listings_and_results_without_local_execution(string route, bool stream)
    {
        const string listing = """{"type":"mcp_tool_listing","mcp_server_name":"inventory","tools":[{"name":"lookup","input_schema":{"type":"object"}}]}""";
        const string invocation = """{"type":"mcp_tool_use","id":"mcptoolu_lookup","name":"lookup","server_name":"inventory","input":{}}""";
        const string result = """{"type":"mcp_tool_result","tool_use_id":"mcptoolu_lookup","is_error":false,"content":[{"type":"text","text":"Upstream result"},{"type":"image","source":{"type":"base64","media_type":"image/png","data":"aW1hZ2U="}}]}""";
        await using var host = await FixtureHost.StartAsync(upstream =>
        {
            Assert.Equal("other-beta,mcp-client-2026-11-21", upstream.Headers["anthropic-beta"]);
            var messages = upstream.Body!["messages"]!.AsArray();
            if (messages.Count == 1) return AnthropicMcpFixtureReply(stream, "end_turn", [listing, invocation, result]);
            var assistant = messages[1]!["content"]!.AsArray();
            Assert.Equal(new[] { "mcp_tool_listing", "mcp_tool_use", "mcp_tool_result" }, assistant.Select(block => (string?)block!["type"]));
            Assert.Equal("lookup", (string?)assistant[0]!["tools"]![0]!["name"]);
            Assert.Equal("mcptoolu_lookup", (string?)assistant[1]!["id"]);
            Assert.Equal("mcptoolu_lookup", (string?)assistant[2]!["tool_use_id"]);
            Assert.Equal("Upstream result", (string?)assistant[2]!["content"]![0]!["text"]);
            Assert.Equal("aW1hZ2U=", (string?)assistant[2]!["content"]![1]!["source"]!["data"]);
            return FixtureHost.Reply(upstream);
        }, services => services.AddSingleton(new HostedToolAccess((_, _, _, _) =>
            throw new InvalidOperationException("Provider MCP must not open a gateway MCP session."))));

        var request = McpRequest(route, "server", "anthropic/test");
        var chat = route == "/api/chat";
        var descriptor = chat ? request["tools"]![0]!["inputSchema"]!["mcp"]! : request["tools"]![0]!;
        descriptor["headers"]!.AsObject().Remove("X-Region");
        request[chat ? "maxOutputTokens" : "max_output_tokens"] = 512;
        if (!chat) request["stream"] = stream;
        (string, string)[] headers = [("x-anthropic-key", "inference-only"), ("anthropic-version", "2026-10-21"),
            ("anthropic-beta", chat ? "other-beta" : "other-beta,mcp-client-2025-11-20,mcp-client-2026-11-21,mcp-client-2026-09-15")];
        using var first = await host.PostAsync(route, request.ToJsonString(), headers);
        var wire = await GatewayTests.Success(first);
        if (chat)
        {
            var input = GatewayTests.Part(wire, "tool-input-available");
            var output = GatewayTests.Part(wire, "tool-output-available");
            var metadata = GatewayTests.Part(wire, "message-metadata")["messageMetadata"]!;
            Assert.True((bool?)input["providerExecuted"]);
            request["messages"]!.AsArray().Add(new JsonObject
            {
                ["id"] = "a", ["role"] = "assistant", ["metadata"] = metadata.DeepClone(),
                ["parts"] = new JsonArray(new JsonObject
                {
                    ["type"] = "dynamic-tool", ["state"] = "output-available", ["providerExecuted"] = true,
                    ["toolCallId"] = input["toolCallId"]!.DeepClone(), ["toolName"] = input["toolName"]!.DeepClone(),
                    ["input"] = input["input"]!.DeepClone(), ["output"] = output["output"]!.DeepClone(),
                    ["callProviderMetadata"] = input["providerMetadata"]!.DeepClone(), ["resultProviderMetadata"] = output["providerMetadata"]!.DeepClone()
                })
            });
            request["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"follow up"}]}"""));
        }
        else
        {
            var response = stream ? GatewayTests.Part(wire, "response.completed")["response"]! : JsonNode.Parse(wire)!;
            var output = response["output"]!.AsArray();
            Assert.Equal(new[] { "mcp_list_tools", "mcp_call" }, output.Select(item => (string?)item!["type"]));
            request["input"] = new JsonArray(JsonNode.Parse("""{"role":"user","content":"hello"}"""),
                output[0]!.DeepClone(), output[1]!.DeepClone(), JsonNode.Parse("""{"role":"user","content":"follow up"}"""));
        }
        using var replayed = await host.PostAsync(route, request.ToJsonString(), headers);
        Assert.Contains("hello", await GatewayTests.Success(replayed));
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Provider_MCP_API_Chat_replays_execution_approvals_upstream_only(bool approved)
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Body!["input"]!.AsArray().Any(item => (string?)item?["type"] == "mcp_approval_response")) return FixtureHost.Reply(request);
            return FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{Result(new
                { type = "mcp_approval_request", id = "native_approval", server_label = "inventory", name = "lookup", arguments = "{\"sku\":\"A-1\"}" })}}}""");
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((_, _, _, _) => throw new InvalidOperationException("Must not authorize an MCP connection.")));
        });
        var request = McpRequest("/api/chat", "server");
        using var first = await host.PostAsync("/api/chat", request.ToJsonString(), Key);
        var wire = await GatewayTests.Success(first);
        Assert.DoesNotContain("mcp-only", wire);
        var call = GatewayTests.Part(wire, "tool-input-available");
        Assert.Equal("streaik_hosted_mcp_approval", (string?)call["toolName"]);
        var approval = GatewayTests.Part(wire, "tool-approval-request");
        Assert.Null(approval["approvalDescriptor"]!["output"]);
        var decision = new JsonObject
        {
            ["type"] = "dynamic-tool", ["toolName"] = call["toolName"]!.DeepClone(), ["toolCallId"] = call["toolCallId"]!.DeepClone(),
            ["providerExecuted"] = true, ["input"] = call["input"]!.DeepClone(), ["state"] = "approval-responded",
            ["toolMetadata"] = call["toolMetadata"]!.DeepClone(),
            ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = approved }
        };
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(decision) });
        using var resumed = await host.PostAsync("/api/chat", request.ToJsonString(), Key);
        await GatewayTests.Success(resumed);
        var input = host.Requests.Last().Body!["input"]!.AsArray();
        var forwarded = Assert.Single(input, item => (string?)item?["type"] == "mcp_approval_response")!;
        Assert.Equal("native_approval", (string?)forwarded["approval_request_id"]);
        Assert.Equal(approved, (bool?)forwarded["approve"]);
        Assert.Contains(input, item => (string?)item?["type"] == "mcp_approval_request" && (string?)item?["id"] == "native_approval");
    }

    [Theory]
    [InlineData("/api/chat")]
    [InlineData("/v1/responses")]
    public async Task Hosted_MCP_authentication_failure_stops_the_turn(string path)
    {
        await using var host = await FixtureHost.StartAsync(FixtureHost.Reply, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(
                new() { ToolNames = new HashSet<string> { "lookup" } }),
                CreateMcpHandler: _ => new ProtectedMcpFixture()));
        });
        const string descriptor = """
            "server_label":"inventory","server_url":"https://inventory.example.test/mcp"
            """;
        var body = path == "/api/chat" ? $$$$"""
            {"model":"openai/test","id":"auth","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Find it"}]}],
              "tools":[{"name":"mcp","inputSchema":{"type":"object","mcp":{ {{{{descriptor}}}} }}}]}
            """ : $$$$"""
            {"model":"openai/test","input":"Find it","tools":[{"type":"mcp","name":"mcp", {{{{descriptor}}}} }]}
            """;

        using var response = await host.PostAsync(path, body, Key);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("A hosted tool service rejected the request.", wire);
        Assert.DoesNotContain("private remote details", wire);
        Assert.Empty(host.Requests);
    }

    private sealed class ProtectedMcpFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("private remote details") };
            response.Headers.WwwAuthenticate.ParseAdd("Bearer");
            return Task.FromResult(response);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nested_API_Chat_MCP_uses_hosted_execution_without_browser_approval(bool allowUnreviewedResults)
    {
        var invoked = 0;
        var endpoint = new Uri("https://mcp.aihappey.net/github-restcountries");
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var tools = request.Body!["tools"]!.AsArray();
            var function = Assert.Single(tools, tool => ((string?)tool?["name"]) == "lookup")!;
            Assert.Contains(tools, tool => (string?)tool?["name"] == "search_resources");
            Assert.DoesNotContain(tools, tool => (string?)tool?["name"] is "mcp" or "resource_search");
            Assert.DoesNotContain(endpoint.AbsoluteUri, tools.ToJsonString());

            var output = request.Body["input"]!.AsArray().SingleOrDefault(item => (string?)item?["type"] == "function_call_output");
            if (output is not null)
            {
                Assert.Contains("Found", (string?)output["output"]);
                return FixtureHost.Reply(request);
            }
            var result = Result(new { type = "function_call", call_id = "call_fixture", name = (string?)function["name"], arguments = "{}" });
            return FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{result}}}""");
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((label, url, _, _) => ValueTask.FromResult(
                label == "github-restcountries" && url == endpoint ? new McpEndpointAccess
                {
                    ToolNames = new HashSet<string> { "lookup" }, AllowUnreviewedResults = allowUnreviewedResults
                } : null), CreateMcpHandler: _ => new McpFixture(() => invoked++)));
        });

        using var response = await host.PostAsync("/api/chat", """
            {
              "id":"test-mcp-001","model":"openai/test",
              "messages":[{"id":"msg-001","role":"user","parts":[{"type":"text","text":"Use the MCP server to find documentation about streaming responses."}]}],
              "tools":[
                {"name":"mcp","inputSchema":{"type":"object","mcp":{
                  "server_label":"github-restcountries","server_url":"https://mcp.aihappey.net/github-restcountries",
                  "defer_loading":false,"require_approval":"never"
                }}},
                {"name":"resource_search","inputSchema":{"type":"object","resource_search":{}}},
                {"name":"resource_read","inputSchema":{"type":"object","resource_read":{}}}
              ]
            }
            """, Key);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.Equal(allowUnreviewedResults ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("tool-approval-request", wire);
        Assert.Equal(allowUnreviewedResults ? 1 : 0, invoked);
        Assert.Equal(allowUnreviewedResults ? 2 : 1, host.Requests.Count);
        if (allowUnreviewedResults)
        {
            var call = GatewayTests.Part(wire, "tool-input-available");
            var result = GatewayTests.Part(wire, "tool-output-available");
            Assert.Equal("call_fixture", (string?)call["toolCallId"]);
            Assert.Equal("call_fixture", (string?)result["toolCallId"]);
            Assert.Equal("lookup", (string?)call["toolName"]);
            Assert.True((bool?)call["providerExecuted"]);
            Assert.True((bool?)result["providerExecuted"]);
            Assert.Equal("Found", (string?)result["output"]!["content"]![0]!["text"]);
        }
        else Assert.DoesNotContain("tool-input-available", wire);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    public async Task OpenAI_hosted_MCP_deferral_does_not_enable_or_disable_either_search(bool native, bool streaik, bool empty, bool clientScope)
    {
        var invokes = 0;
        var body = GatewayTests.Request("/api/chat", "openai/test", true);
        body["tools"] = JsonNode.Parse("""
            [{"name":"mcp","inputSchema":{"type":"object","mcp":{"server_label":"inventory",
              "server_url":"https://inventory.example.test/mcp","defer_loading":true,"require_approval":"never"}}},
             {"name":"browser","defer_loading":true,"inputSchema":{"type":"object"}}]
            """);
        if (empty) body["tools"]![1]!["defer_loading"] = false;
        if (streaik) body["tools"]!.AsArray().Add(JsonNode.Parse("""{"name":"tool_search","inputSchema":{"type":"object","tool_search":{}}}"""));
        if (native) body["providerMetadata"] = JsonNode.Parse("""{"openai":{"tools":[{"type":"tool_search","execution":"server"}]}}""");
        if (clientScope) body["providerMetadata"]!["openai"]!["tools"]!.AsArray().Add(JsonNode.Parse("""
            {"type":"namespace","name":"client","description":"Client tools","tools":[{"type":"function","name":"lookup","parameters":{"type":"object"}}]}
            """));

        await using var host = await FixtureHost.StartAsync(request =>
        {
            var tools = request.Body!["tools"]!.AsArray();
            Assert.Equal(native, tools.Any(tool => (string?)tool?["type"] == "tool_search" && (string?)tool?["execution"] == "server"));
            Assert.Equal(streaik, tools.Any(tool => (string?)tool?["name"] == "client_tool_search"));
            Assert.Equal(!empty, (bool?)Assert.Single(tools, tool => (string?)tool?["name"] == "browser")!["defer_loading"]);
            Assert.DoesNotContain(Endpoint.AbsoluteUri, tools.ToJsonString());
            var hosted = tools.Where(tool => ((string?)tool?["name"]) == "lookup").ToArray();
            if (empty) Assert.Empty(hosted);
            else Assert.True((bool?)Assert.Single(hosted)!["defer_loading"]);
            if (!native || empty) return FixtureHost.Reply(request);
            var input = request.Body["input"]!.AsArray();
            if (input.Any(item => (string?)item?["type"] == "function_call_output"))
            {
                Assert.Contains(input, item => (string?)item?["type"] == "tool_search_call");
                Assert.Contains(input, item => (string?)item?["type"] == "tool_search_output");
                return FixtureHost.Reply(request);
            }

            var items = new object[] {
                new { type = "tool_search_call", id = "tsc_inventory", execution = "server", status = "completed", arguments = new { paths = new[] { "inventory" } } },
                new { type = "tool_search_output", id = "tso_inventory", execution = "server", status = "completed", tools = hosted },
                new { type = "function_call", call_id = "lookup_resolved", name = (string?)hosted[0]!["name"], arguments = "{}", @namespace = clientScope ? "client" : null }
            };
            var completed = JsonSerializer.Serialize(new { id = "resp_tools", @object = "response", model = "test", status = "completed", output = items });
            return FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{completed}}}""");
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((label, url, _, _) => ValueTask.FromResult(
                label == "inventory" && url == Endpoint ? new McpEndpointAccess
                { ToolNames = empty ? new HashSet<string>() : new HashSet<string> { "lookup" }, AllowUnreviewedResults = true } : null),
                CreateMcpHandler: _ => new McpFixture(() => invokes++)));
        });
        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), Key);
        var wire = await GatewayTests.Success(response);
        Assert.Equal(native && !empty && !clientScope ? 1 : 0, invokes);
        if (clientScope) Assert.Equal("lookup_resolved", (string?)GatewayTests.Part(wire, "tool-approval-request")["toolCallId"]);
        if (native && !empty)
        {
            Assert.Contains("tsc_inventory", wire);
            Assert.Contains("tso_inventory", wire);
            Assert.Contains("responsesReplay", wire);
            if (!clientScope) Assert.DoesNotContain("lookup_resolved", wire.Split('\n').FirstOrDefault(line => line.Contains("responsesReplay", StringComparison.Ordinal)));
        }
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "provider_search_scope")]
    [InlineData(true, "")]
    [InlineData(true, "provider_search_scope")]
    public async Task Deferred_OpenAI_MCP_lookup_executes_on_the_followup_and_replays_without_dispatch(bool apiChat, string scope)
    {
        var route = apiChat ? "/api/chat" : "/v1/responses";
        var body = GatewayTests.Request(route, "openai/test", true);
        if (apiChat)
        {
            body["providerMetadata"] = JsonNode.Parse("""{"openai":{"tools":[{"type":"tool_search"}]}}""");
            body["tools"] = JsonNode.Parse("""[{"name":"mcp","inputSchema":{"type":"object","mcp":{"server_label":"inventory","server_url":"https://inventory.example.test/mcp","defer_loading":true,"require_approval":"never"}}}]""");
        }
        else
        {
            body["input"] = JsonNode.Parse("""[{"role":"user","content":"Find tools for country information."}]""");
            body["tools"] = JsonNode.Parse("""[{"type":"tool_search"},{"type":"mcp","name":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp","defer_loading":true,"require_approval":"never"}]""");
        }

        var invokes = 0;
        var rounds = 0;
        var allowUnreviewed = true;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var upstream = request.Body!;
            var input = upstream["input"]!.AsArray();
            Assert.False((bool?)upstream["store"]);
            Assert.Null(upstream["previous_response_id"]);
            Assert.Null(upstream["streaik_mcp_history"]);
            var lookup = Assert.Single(upstream["tools"]!.AsArray(), tool => ((string?)tool?["name"]) == "lookup")!;
            Assert.True((bool?)lookup["defer_loading"]);
            if (++rounds == 1)
            {
                return Complete("resp_discovery", new { type = "tool_search_call", id = "tsc_countries", execution = "server", status = "completed", arguments = new { paths = new[] { (string?)lookup["name"] } } },
                    new { type = "tool_search_output", id = "tso_countries", execution = "server", status = "completed", tools = new[] { lookup } });
            }
            Assert.Equal(new[] { "tsc_countries", "tso_countries" }, input.Where(item => ((string?)item?["type"])?.StartsWith("tool_search_", StringComparison.Ordinal) == true)
                .Select(item => (string?)item?["id"]));
            if (rounds is 2 or 5)
                return Complete("resp_call", new { type = "function_call", id = "fc_poland", call_id = "call_poland", name = (string?)lookup["name"], @namespace = scope,
                    status = "completed", arguments = """{"cca":"PL"}""" });

            var call = Assert.Single(input, item => (string?)item?["type"] == "function_call");
            var result = Assert.Single(input, item => (string?)item?["type"] == "function_call_output");
            Assert.Equal("fc_poland", (string?)call!["id"]);
            Assert.Equal(scope, (string?)call["namespace"]);
            Assert.Equal("call_poland", (string?)result!["call_id"]);
            Assert.Contains("Warsaw", result["output"]!.ToJsonString());
            Assert.True(input.IndexOf(call) < input.IndexOf(result));
            if (rounds == 4) Assert.True(input.IndexOf(result) < input.Count - 1);
            return Complete($"resp_answer_{rounds}", new { type = "message", id = $"msg_answer_{rounds}", role = "assistant", status = "completed", phase = "final_answer",
                content = new[] { new { type = "output_text", text = "Poland's capital is Warsaw.", annotations = Array.Empty<object>() } } });
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(new()
            {
                ToolNames = new HashSet<string> { "lookup" }, AllowUnreviewedResults = allowUnreviewed
            }), CreateMcpHandler: _ => new McpFixture(() => invokes++, toolResult: """{"content":[{"type":"text","text":"Warsaw"}]}""",
                observeCall: data => Assert.Equal("PL", data.GetProperty("arguments").GetProperty("cca").GetString()))));
        });

        using var first = await host.PostAsync(route, body.ToJsonString(), Key);
        var discovery = await GatewayTests.Success(first);
        Assert.Equal(0, invokes);
        AddAssistant(discovery);
        AddUser("poland");
        using var second = await host.PostAsync(route, body.ToJsonString(), Key, (HostedToolActivity.ResponsesHeader, "1"));
        var fetched = await GatewayTests.Success(second);
        Assert.Contains("Warsaw", fetched);
        Assert.DoesNotContain("tool-approval-request", fetched);
        Assert.DoesNotContain("mcp_approval_request", fetched);
        Assert.Equal(1, invokes);
        Assert.Equal(3, rounds);
        if (!apiChat) Assert.Contains(HostedToolActivity.ResponsesEvent, fetched);

        var saved = body.DeepClone();
        AddAssistant(fetched);
        AddUser("What was the capital again?");
        using var third = await host.PostAsync(route, body.ToJsonString(), Key);
        Assert.Contains("Warsaw", await GatewayTests.Success(third));
        Assert.Equal(4, rounds);
        Assert.Equal(1, invokes);

        var marker = apiChat ? body["messages"]!.AsArray()[^2]!["parts"]![0]!["resultProviderMetadata"]!["openai"]!["nativeItem"]!
            : body["input"]!.AsArray().Single(item => (string?)item?["type"] == "mcp_call")!;
        marker["output"] = "tampered result";
        using var rejected = await host.PostAsync(route, body.ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.Equal(4, rounds);

        allowUnreviewed = false;
        using var notAuthorized = await host.PostAsync(route, saved.ToJsonString(), Key);
        Assert.DoesNotContain("tool-approval-request", await notAuthorized.Content.ReadAsStringAsync());
        Assert.Equal(5, rounds);
        Assert.Equal(1, invokes);

        static HttpResponseMessage Complete(string id, params object[] output)
        {
            var result = JsonSerializer.Serialize(new { id, @object = "response", model = "test", status = "completed", output });
            return FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{result}}}""");
        }

        void AddAssistant(string wire)
        {
            if (!apiChat)
            {
                var result = GatewayTests.Part(wire, "response.completed")["response"]!;
                foreach (var item in result["output"]!.AsArray()) body["input"]!.AsArray().Add(item!.DeepClone());
                if (result["metadata"]?["streaik_mcp_history"] is { } receipts) body["streaik_mcp_history"] = receipts.DeepClone();
                return;
            }
            var input = GatewayTests.Part(wire, "tool-input-available");
            var output = GatewayTests.LastToolOutput(wire, input["toolCallId"]!.GetValue<string>());
            if (rounds == 1)
            {
                Assert.Equal("tool_search", (string?)input["toolName"]);
                Assert.NotNull(output["providerMetadata"]?["openai"]?["responsesReplay"]?["items"]);
            }
            Assert.Equal((string?)input["toolCallId"], (string?)output["toolCallId"]);
            Assert.True((bool?)input["providerExecuted"]);
            Assert.True((bool?)output["providerExecuted"]);
            var part = new JsonObject { ["type"] = "dynamic-tool", ["toolName"] = input["toolName"]!.DeepClone(),
                ["toolCallId"] = input["toolCallId"]!.DeepClone(), ["providerExecuted"] = true, ["state"] = "output-available",
                ["input"] = input["input"]!.DeepClone(), ["output"] = output["output"]!.DeepClone(),
                ["toolMetadata"] = input["toolMetadata"]?.DeepClone(), ["callProviderMetadata"] = input["providerMetadata"]?.DeepClone(),
                ["resultProviderMetadata"] = output["providerMetadata"]!.DeepClone() };
            body["messages"]!.AsArray().Add(new JsonObject { ["id"] = $"assistant_{rounds}", ["role"] = "assistant", ["parts"] = new JsonArray(part) });
        }

        void AddUser(string text)
        {
            if (apiChat) body["messages"]!.AsArray().Add(new JsonObject { ["id"] = $"user_{rounds}", ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) });
            else body["input"]!.AsArray().Add(new JsonObject { ["role"] = "user", ["content"] = text });
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task OpenAI_client_search_loads_gateway_hosted_MCP_tools(bool apiChat, bool stream)
    {
        var route = apiChat ? "/api/chat" : "/v1/responses";
        var body = GatewayTests.Request(route, "openai/test", stream);
        var search = JsonNode.Parse("""{"type":"tool_search","execution":"client","description":"Search for tools","parameters":{"type":"object","properties":{"goal":{"type":"string"}},"required":["goal"],"additionalProperties":false}}""");
        if (apiChat)
        {
            body["providerMetadata"] = new JsonObject { ["openai"] = new JsonObject { ["tools"] = new JsonArray(search) } };
            body["tools"] = JsonNode.Parse("""
                [{"name":"mcp","inputSchema":{"type":"object","mcp":{"server_label":"inventory","server_url":"https://inventory.example.test/mcp","defer_loading":true,"require_approval":"never"}}},
                {"name":"tool_search","inputSchema":{"type":"object","tool_search":{}}}]
                """);
        }
        else
        {
            body["input"] = JsonNode.Parse("""[{"role":"user","content":"Use tools to look up Poland."}]""");
            body["tools"] = JsonNode.Parse("""
                [{"type":"mcp","name":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp","defer_loading":true,"require_approval":"never"},
                {"type":"tool_search","name":"tool_search"}]
                """);
            body["tools"]!.AsArray().Add(search);
        }

        var rounds = 0;
        var invokes = 0;
        var searchCall = JsonNode.Parse("""{"type":"tool_search_call","id":"tsc_lookup","execution":"client","call_id":"call_search","status":"completed","arguments":{"goal":"lookup"}}""");
        Exception? upstreamFailure = null;
        HttpResponseMessage Upstream(FixtureHost.UpstreamRequest request)
        {
            if (request.Body is null) return FixtureHost.Json("""{"data":[],"has_more":false}""");
            var upstream = request.Body!;
            var tools = upstream["tools"]!.AsArray();
            Assert.True(JsonNode.DeepEquals(search, Assert.Single(tools, tool => (string?)tool?["type"] == "tool_search")));
            Assert.DoesNotContain(tools, tool => (string?)tool?["name"] is "client_tool_search" or "lookup");
            Assert.DoesNotContain("to load deferred tools", (string?)upstream["instructions"] ?? "");
            var input = upstream["input"]!.AsArray();
            Assert.False((bool?)upstream["store"]);
            Assert.Null(upstream["previous_response_id"]);
            if (++rounds == 1) return Reply(searchCall!);

            Assert.True(JsonNode.DeepEquals(searchCall, input[1]));
            var loaded = input[2]!;
            Assert.Equal("tool_search_output", (string?)loaded["type"]);
            Assert.Equal("client", (string?)loaded["execution"]);
            Assert.Equal("call_search", (string?)loaded["call_id"]);
            Assert.Equal("completed", (string?)loaded["status"]);
            var lookup = Assert.Single(loaded["tools"]!.AsArray())!;
            Assert.Equal("lookup", (string?)lookup["name"]);
            Assert.Equal("function", (string?)lookup["type"]);
            Assert.True((bool?)lookup["defer_loading"]);
            Assert.Equal("object", (string?)lookup["parameters"]?["type"]);
            Assert.DoesNotContain(Endpoint.AbsoluteUri, tools.ToJsonString());
            Assert.DoesNotContain(Endpoint.AbsoluteUri, loaded.ToJsonString());
            if (rounds == 2)
            {
                Assert.Equal(0, invokes);
                return Reply(JsonNode.Parse("""{"type":"function_call","id":"fc_poland","call_id":"call_poland","name":"lookup","namespace":"lookup","status":"completed","arguments":"{\"cca\":\"PL\"}"}""")!);
            }
            Assert.Equal("fc_poland", (string?)input[3]?["id"]);
            Assert.Equal("lookup", (string?)input[3]?["namespace"]);
            Assert.Equal("function_call_output", (string?)input[4]?["type"]);
            Assert.Equal("call_poland", (string?)input[4]?["call_id"]);
            Assert.Contains("Warsaw", input[4]!["output"]!.ToJsonString());
            if (rounds == 5) return Reply(searchCall!);
            return Reply(JsonNode.Parse("""{"type":"message","id":"msg_poland","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Poland's capital is Warsaw.","annotations":[]}]}""")!);
        }
        await using var host = await FixtureHost.StartAsync(request =>
        {
            try { return Upstream(request); }
            catch (Exception error) { upstreamFailure = error; throw; }
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(new()
            {
                ToolNames = new HashSet<string> { "lookup" }, AllowUnreviewedResults = true
            }), CreateMcpHandler: _ => new McpFixture(() => invokes++, toolResult: """{"content":[{"type":"text","text":"Warsaw"}]}""",
                toolList: """{"tools":[{"name":"lookup","inputSchema":{"type":"object"}},{"name":"lookup_private","inputSchema":{"type":"object"}}]}""",
                observeCall: data => Assert.Equal("PL", data.GetProperty("arguments").GetProperty("cca").GetString()))));
        });

        using var response = await host.PostAsync(route, body.ToJsonString(), Key);
        Assert.Null(upstreamFailure);
        var wire = await GatewayTests.Success(response);
        Assert.Contains("capital is Warsaw.", wire);
        Assert.DoesNotContain("tool-approval-request", wire);
        Assert.Equal(3, rounds);
        Assert.Equal(1, invokes);

        if (apiChat)
        {
            var parts = GatewayTests.StreamParts(wire).Where(part => (string?)part["type"] == "tool-input-available").ToArray();
            Assert.All(parts, part => Assert.True((bool?)part["providerExecuted"]));
            Assert.Contains(parts, part => (string?)part["toolName"] == "tool_search" && (string?)part["toolCallId"] == "call_search");
            var historyParts = parts.Select(part =>
            {
                var result = GatewayTests.LastToolOutput(wire, (string)part["toolCallId"]!);
                return (JsonNode)new JsonObject { ["type"] = "dynamic-tool", ["state"] = "output-available",
                    ["toolCallId"] = part["toolCallId"]!.DeepClone(), ["toolName"] = part["toolName"]!.DeepClone(), ["providerExecuted"] = true,
                    ["input"] = part["input"]?.DeepClone(), ["output"] = result["output"]?.DeepClone(),
                    ["callProviderMetadata"] = part["providerMetadata"]?.DeepClone(), ["resultProviderMetadata"] = result["providerMetadata"]?.DeepClone() };
            }).ToArray();
            body["messages"]!.AsArray().Add(new JsonObject { ["id"] = "answer", ["role"] = "assistant", ["parts"] = new JsonArray(historyParts) });
            body["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"next","role":"user","parts":[{"type":"text","text":"What was the capital?"}]}"""));
        }
        else
        {
            var answer = stream ? GatewayTests.Part(wire, "response.completed")["response"]! : JsonNode.Parse(wire)!;
            foreach (var item in answer["output"]!.AsArray()) body["input"]!.AsArray().Add(item!.DeepClone());
            body["streaik_mcp_history"] = answer["metadata"]!["streaik_mcp_history"]!.DeepClone();
            body["input"]!.AsArray().Add(JsonNode.Parse("""{"role":"user","content":"What was the capital?"}"""));
        }
        using var followUp = await host.PostAsync(route, body.ToJsonString(), Key);
        Assert.Null(upstreamFailure);
        Assert.Contains("capital is Warsaw.", await GatewayTests.Success(followUp));
        Assert.Equal(4, rounds);
        Assert.Equal(1, invokes);

        using var duplicate = await host.PostAsync(route, body.ToJsonString(), Key);
        Assert.Null(upstreamFailure);
        Assert.Equal(HttpStatusCode.BadGateway, duplicate.StatusCode);
        Assert.Contains("invalid hosted tool search call", await duplicate.Content.ReadAsStringAsync());
        Assert.Equal(5, rounds);
        Assert.Equal(1, invokes);

        HttpResponseMessage Reply(JsonNode item)
        {
            var result = JsonSerializer.Serialize(new { id = $"resp_{rounds}", @object = "response", model = "test", status = "completed", output = new[] { item } });
            return stream ? FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{result}}}""") : FixtureHost.Json(result);
        }
    }

    [Fact]
    public async Task Anthropic_explicit_hosted_search_returns_references_to_deferred_MCP_tools()
    {
        var round = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Body is null)
                return FixtureHost.Json("""{"data":[],"has_more":false}""");
            if (++round == 1)
                return AnthropicMcpFixtureReply(true, "tool_use", ["""{"type":"tool_use","id":"search_1","name":"client_tool_search","input":{"goal":"lookup"}}"""]);
            return AnthropicMcpFixtureReply(true, "end_turn", ["""{"type":"text","text":"Found a tool"}"""]);
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(new()
                { ToolNames = new HashSet<string> { "lookup" } }), CreateMcpHandler: _ => new McpFixture(() => throw new InvalidOperationException("Search does not invoke the tool."))));
        }, liveProviders: true);

        var body = GatewayTests.Request("/api/chat", "anthropic/test", true);
        body["maxOutputTokens"] = 256;
        body["tools"] = JsonNode.Parse("""
            [{"name":"mcp","inputSchema":{"type":"object","mcp":{"server_label":"inventory",
              "server_url":"https://inventory.example.test/mcp","defer_loading":true}}},
             {"name":"tool_search","inputSchema":{"type":"object","tool_search":{}}}]
            """);
        using var response = await host.PostAsync("/api/chat", body.ToJsonString(), ("x-anthropic-key", "fixture"), ("anthropic-version", "2023-06-01"));
        Assert.Contains("Found a tool", await GatewayTests.Success(response));
        Assert.True(round == 2, string.Join("\n", host.Requests.Select(request => $"{request.Path}: {request.Body}")));
        var continuation = host.Requests.Last(request => request.Body is not null);
        var upstream = continuation.Body!;
        var hosted = Assert.Single(upstream["tools"]!.AsArray(), tool => ((string?)tool?["name"]) == "lookup")!;
        Assert.True((bool?)hosted["defer_loading"]);
        Assert.Contains("advanced-tool-use-2025-11-20", continuation.Headers["anthropic-beta"]);
        var result = upstream["messages"]!.AsArray().Last()!["content"]!.AsArray()[0]!;
        Assert.True(result["content"] is JsonArray, result.ToJsonString());
        var reference = Assert.Single(result["content"]!.AsArray())!;
        Assert.Equal("tool_reference", (string?)reference["type"]);
        Assert.Equal((string?)hosted["name"], (string?)reference["tool_name"]);
    }

    private const string HostedMediaResult = """
        {"content":[{"type":"text","text":"Found"},{"type":"image","mimeType":"image/png","data":"c3RyZWFr"},
          {"type":"resource_link","uri":"https://example.test/video.mp4","name":"Video","mimeType":"video/mp4"}],"structuredContent":{"count":1}}
        """;

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task Hosted_activity_reaches_the_client_before_the_tool_returns(bool relay, bool fail, bool toolError)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Body!["input"]!.AsArray().FirstOrDefault(item => (string?)item?["type"] == "function_call_output") is { } output)
            {
                var inference = (string?)output["output"];
                if (toolError) Assert.Contains("The inventory item is out of stock.", inference);
                else
                {
                    Assert.Contains("Image returned by tool; payload omitted.", inference);
                    Assert.Contains("https://example.test/video.mp4", inference);
                    Assert.Contains("\"count\":1", inference);
                    Assert.DoesNotContain("c3RyZWFr", inference);
                }
                return FixtureHost.Reply(request);
            }
            var name = (string?)Assert.Single(request.Body["tools"]!.AsArray())!["name"];
            var result = Result(new { type = "function_call", call_id = "call_live", name, arguments = "{\"sku\":\"A-1\"}" });
            return FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{result}}}""");
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((label, url, _, _) => ValueTask.FromResult(
                label == "inventory" && url == Endpoint ? new McpEndpointAccess { ToolNames = new HashSet<string> { "lookup" }, AllowUnreviewedResults = true } : null),
                CreateMcpHandler: _ => new McpFixture(() => entered.TrySetResult(), async ct =>
                {
                    await release.Task.WaitAsync(ct);
                    if (fail) throw new HttpRequestException("Private downstream failure details");
                }, toolResult: toolError ? """{"isError":true,"content":[{"type":"text","text":"The inventory item is out of stock."}]}""" : HostedMediaResult)));
        });
        const string body = """
            {"model":"openai/test","id":"live","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],
             "tools":[{"name":"mcp","inputSchema":{"type":"object","mcp":{"server_label":"inventory","server_url":"https://inventory.example.test/mcp","defer_loading":false,"require_approval":"never"}}}]}
            """;
        const string native = """
            {"model":"openai/test","input":"hello","stream":true,"tools":[{"type":"mcp","name":"mcp",
              "server_label":"inventory","server_url":"https://inventory.example.test/mcp","defer_loading":false,"require_approval":"never"}]}
            """;
        using var request = new HttpRequestMessage(HttpMethod.Post, relay ? "/v1/responses" : "/api/chat")
        {
            Content = new StringContent(relay ? native : body, System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add(Key.Item1, Key.Item2);
        if (relay) request.Headers.Add(HostedToolActivity.ResponsesHeader, "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                Assert.Fail($"{response.StatusCode}: {await response.Content.ReadAsStringAsync(timeout.Token)}");
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
            var expected = relay ? HostedToolActivity.ResponsesEvent : "tool-input-available";
            JsonNode? call = null;
            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (!line.StartsWith("data: {", StringComparison.Ordinal)) continue;
                var frame = JsonNode.Parse(line[6..])!;
                if ((string?)frame["type"] == expected) { call = frame; break; }
            }
            Assert.NotNull(call);
            var data = relay ? call["activity"]! : call;
            Assert.Equal("call_live", (string?)data[relay ? "callId" : "toolCallId"]);
            Assert.Equal("A-1", (string?)data["input"]!["sku"]);
            await entered.Task.WaitAsync(timeout.Token);
            Assert.Single(host.Requests); // The follow-up model request cannot start until the tool returns.
            release.SetResult();
            var rest = await reader.ReadToEndAsync(timeout.Token);
            Assert.DoesNotContain("tool-approval-request", rest);
            if (fail || toolError)
            {
                var output = relay ? GatewayTests.Part(rest, HostedToolActivity.ResponsesEvent)["activity"]! : GatewayTests.Part(rest, "tool-output-error");
                Assert.Equal("call_live", (string?)output[relay ? "callId" : "toolCallId"]);
                if (!relay) Assert.True((bool?)output["providerExecuted"]);
                var diagnostic = toolError ? "The inventory item is out of stock." : "Could not communicate with the hosted tool service.";
                Assert.Contains(diagnostic, (string?)output[relay ? "error" : "errorText"]);
                Assert.DoesNotContain("Private downstream failure details", rest);
                if (fail) Assert.Contains(diagnostic, GatewayTests.Part(rest, "error").ToJsonString());
                if (!relay) Assert.Contains("[DONE]", rest);
                Assert.Equal(fail ? 1 : 2, host.Requests.Count);
            }
            else
            {
                Assert.Contains(relay ? HostedToolActivity.ResponsesEvent : "tool-output-available", rest);
                Assert.Contains("Found", rest);
                Assert.Contains("c3RyZWFr", rest);
                Assert.Equal(2, host.Requests.Count);
            }
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData("""{"name":"mcp","inputSchema":{"type":"object","mcp":null}}""")]
    [InlineData("""{"name":"mcp","inputSchema":{"type":"object","resource_search":{}}}""")]
    [InlineData("""{"name":"mcp","inputSchema":{"type":"object","mcp":{},"resource_search":{}}}""")]
    [InlineData("""{"name":"mcp","inputSchema":{"type":"object","x-streaik":{}}}""")]
    [InlineData("""{"name":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp"}""")]
    public async Task Malformed_hosted_descriptors_do_not_fall_through_to_browser_tools(string descriptor)
    {
        await using var host = await FixtureHost.StartAsync();
        using var response = await host.PostAsync("/api/chat", $$"""
            {"model":"openai/test","id":"one","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],"tools":[{{descriptor}}]}
            """, Key);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Native_mcp_and_an_ordinary_function_named_mcp_still_pass_through()
    {
        await using var host = await FixtureHost.StartAsync();
        using var native = await host.PostAsync("/v1/responses", """
            {"model":"openai/test","input":"hello","tools":[{"type":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp"}]}
            """, Key);
        native.EnsureSuccessStatusCode();
        using var chat = await host.PostAsync("/api/chat", """
            {"model":"openai/test","id":"one","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}],"tools":[{"name":"mcp","inputSchema":{"type":"object"}}]}
            """, Key);
        chat.EnsureSuccessStatusCode();
        var tools = host.Requests.Where(request => request.Body?["tools"] is JsonArray).Select(request => request.Body!["tools"]![0]!).ToArray();
        Assert.Equal("mcp", (string?)tools[0]["type"]);
        Assert.Equal("function", (string?)tools[1]["type"]);
        Assert.Equal("mcp", (string?)tools[1]["name"]);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Hosted_Responses_approval_resumes_on_another_instance(bool approve, bool stream)
    {
        var invoked = 0;
        var keys = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
        void Configure(IServiceCollection services)
        {
            services.AddStreaikHostedTools();
            services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(keys);
            services.AddSingleton(new HostedToolAccess((label, endpoint, _, _) => ValueTask.FromResult(
                label == "inventory" && endpoint == Endpoint ? new McpEndpointAccess { ToolNames = new HashSet<string> { "lookup" } } : null),
                CreateMcpHandler: _ => new McpFixture(() => invoked++, toolResult: HostedMediaResult)));
        }
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var function = Assert.Single(request.Body!["tools"]!.AsArray(), tool => (string?)tool?["name"] == "lookup_inventory")!["name"]!.GetValue<string>();
            var result = Result(new { type = "function_call", id = "fc_fixture", call_id = "call_fixture", name = function, arguments = "{\"country\":\"Poland\"}" });
            return stream ? FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{result}}}""") : FixtureHost.Json(result);
        }, Configure);
        await using var replica = await FixtureHost.StartAsync(request =>
        {
            Assert.Null(request.Body?["streaik_mcp_approvals"]);
            var input = request.Body!["input"]!.AsArray();
            Assert.DoesNotContain(input, item => ((string?)item?["type"])?.StartsWith("mcp_approval_", StringComparison.Ordinal) == true);
            var call = Assert.Single(input, item => (string?)item?["type"] == "function_call")!;
            var output = Assert.Single(input, item => (string?)item?["type"] == "function_call_output")!;
            Assert.Equal("call_fixture", (string?)call["call_id"]);
            Assert.Equal("lookup_inventory", (string?)call["name"]);
            Assert.Equal("call_fixture", (string?)output["call_id"]);
            Assert.Equal(approve, ((string?)output["output"])!.Contains("Found", StringComparison.Ordinal));
            Assert.DoesNotContain("c3RyZWFr", (string?)output["output"]);
            if (approve) Assert.Contains("payload omitted", (string?)output["output"]);
            return FixtureHost.Reply(request);
        }, Configure);

        const string tools = """[{"type":"mcp","name":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp","require_approval":"always"},{"type":"function","name":"lookup","parameters":{"type":"object"}}]""";
        const string original = """{"role":"user","content":[{"type":"input_text","text":"look up an item"}]}""";
        using var first = await host.PostAsync("/v1/responses", $$"""{"model":"openai/test","stream":{{stream.ToString().ToLowerInvariant()}},"input":[{{original}}],"tools":{{tools}}}""", Key);
        var body = await GatewayTests.Success(first);
        var response = stream ? GatewayTests.Part(body, "response.completed")["response"]! : JsonNode.Parse(body)!;
        var pending = response["output"]!.AsArray().Single()!;
        Assert.Equal("mcp_approval_request", (string?)pending["type"]);
        Assert.Equal("lookup", (string?)pending["name"]);
        Assert.Null(pending["output"]);
        if (stream) Assert.Equal((string?)pending["id"], (string?)GatewayTests.Part(body, "response.output_item.done")["item"]!["id"]);
        Assert.DoesNotContain("lookup_inventory", body);
        Assert.Equal(0, invoked);

        var proof = response["metadata"]!["streaik_mcp_approvals"];
        var continuation = JsonNode.Parse($$"""{"model":"openai/test","input":[{{original}},{{pending.ToJsonString()}},{"type":"mcp_approval_response","approval_request_id":{{pending["id"]!.ToJsonString()}},"approve":{{approve.ToString().ToLowerInvariant()}}}],"tools":{{tools}},"streaik_mcp_approvals":{{proof!.ToJsonString()}}}""")!;
        var tampered = continuation.DeepClone();
        tampered["input"]![1]!["arguments"] = "{}";
        using var altered = await replica.PostAsync("/v1/responses", tampered.ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.Forbidden, altered.StatusCode);
        using var wrongCaller = await replica.PostAsync("/v1/responses", continuation.ToJsonString(), (Key.Name, "another-key"));
        Assert.Equal(HttpStatusCode.Forbidden, wrongCaller.StatusCode);
        Assert.Equal(0, invoked);

        using var resumed = await replica.PostAsync("/v1/responses", continuation.ToJsonString(), Key);
        var resumedResponse = JsonNode.Parse(await GatewayTests.Success(resumed))!;
        var completed = resumedResponse["output"]!.AsArray().Single(item => (string?)item?["type"] == "mcp_call")!;
        Assert.Equal((string?)pending["id"], (string?)completed["approval_request_id"]);
        Assert.Equal(approve ? "completed" : "failed", (string?)completed["status"]);
        if (approve) Assert.Contains("c3RyZWFr", (string?)completed["output"]);
        Assert.Equal(approve ? 1 : 0, invoked);

        completed.AsObject().Remove("approval_request_id");
        var historyProof = resumedResponse["metadata"]!["streaik_mcp_history"]!;
        using var replay = await replica.PostAsync("/v1/responses", $$"""{"model":"openai/test","input":[{{original}},{{completed.ToJsonString()}}],"tools":{{tools}},"streaik_mcp_history":{{historyProof.ToJsonString()}}}""", Key);
        await GatewayTests.Success(replay);
        Assert.Equal(approve ? 1 : 0, invoked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Native_Responses_forwards_a_real_approval_with_inline_context(bool approve)
    {
        var dispatches = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var decision = request.Body?["input"]?.AsArray().FirstOrDefault(item => (string?)item?["type"] == "mcp_approval_response");
            if (decision is null) return FixtureHost.Json(Result(new { type = "mcp_approval_request", id = "native_approval", server_label = "inventory", name = "lookup", arguments = "{}" }));
            Assert.Equal("native_approval", (string?)decision["approval_request_id"]);
            Assert.Contains(request.Body!["input"]!.AsArray(), item => (string?)item?["type"] == "mcp_approval_request" && (string?)item?["id"] == "native_approval");
            Assert.Null(request.Body["streaik_mcp_approvals"]);
            if ((bool?)decision["approve"] == true) dispatches++;
            return FixtureHost.Reply(request);
        }, configure: services => services.AddStreaikReferences(), configureApp: Identify);
        const string tools = """[{"type":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp"}]""";
        const string original = """{"role":"user","content":[{"type":"input_text","text":"look up an item"}]}""";
        var continuation = JsonNode.Parse($$"""{"model":"openai/test","input":[{{original}},{"type":"mcp_approval_response","approval_request_id":"native_approval","approve":{{(approve ? "true" : "false")}}}],"tools":{{tools}}}""")!;
        using var unknown = await host.PostAsync("/v1/responses", continuation.ToJsonString(), Key);
        Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
        using var first = await host.PostAsync("/v1/responses", $$"""{"model":"openai/test","input":[{{original}}],"tools":{{tools}}}""", Key);
        var response = JsonNode.Parse(await GatewayTests.Success(first))!;
        var item = response["output"]![0]!;
        Assert.Equal("native_approval", (string?)item["id"]);
        Assert.Equal("{}", (string?)item["arguments"]);
        Assert.Equal(0, dispatches);
        continuation["input"]!.AsArray().Insert(1, item.DeepClone());
        continuation["streaik_mcp_approvals"] = response["metadata"]!["streaik_mcp_approvals"]!.DeepClone();
        using var resumed = await host.PostAsync("/v1/responses", continuation.ToJsonString(), Key);
        Assert.True(resumed.IsSuccessStatusCode, await resumed.Content.ReadAsStringAsync());
        Assert.Equal(approve ? 1 : 0, dispatches);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Hosted_API_Chat_resumes_across_instances_and_replays_results_without_execution(bool approve, bool signed)
    {
        const string pairedBytes = "YSxiDQoxLDI=";
        const string onlyBytes = "AQIDBA==";
        const string resources = """
            {"content":[{"type":"text","text":"Found"},
              {"type":"resource","resource":{"uri":"fixture://report.csv","mimeType":"text/csv","text":"a,b\r\n1,2"}},
              {"type":"resource","resource":{"uri":"fixture://report.csv","mimeType":"text/csv","blob":"YSxiDQoxLDI="}},
              {"type":"resource","resource":{"uri":"fixture://only.bin","mimeType":"application/octet-stream","blob":"AQIDBA=="}}]}
            """;
        var invoked = 0;
        var authorized = true;
        Task<FixtureHost> Start() => FixtureHost.StartAsync(request =>
        {
            if (request.Body!["input"]!.AsArray().Any(item => (string?)item?["type"] == "function_call_output"))
                return FixtureHost.Reply(request);
            var name = (string?)request.Body["tools"]![0]!["name"];
            var result = Result(new { type = "function_call", call_id = "call_review", name, arguments = "{\"country\":\"Poland\"}" });
            return FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{result}}}""");
        }, services =>
        {
            services.AddStreaikHostedTools();
            if (signed) services.AddSingleton(new Streaik.Vercel.Security.ToolApprovalSigner("local-test-signing-key"));
            services.AddSingleton(new HostedToolAccess((label, url, _, _) => ValueTask.FromResult(
                authorized && label == "inventory" && url == Endpoint ? new McpEndpointAccess { ToolNames = new HashSet<string> { "lookup" } } : null),
                CreateMcpHandler: _ => new McpFixture(() => invoked++, toolResult: resources)));
        });
        await using var host = await Start();
        await using var resumeHost = await Start();
        var request = JsonNode.Parse("""
            {"model":"openai/test","id":"chat-review","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Poland"}]}],
              "tools":[{"name":"mcp","inputSchema":{"type":"object","mcp":{"server_label":"inventory",
                "server_url":"https://inventory.example.test/mcp","defer_loading":false,"require_approval":"always"}}}]}
            """)!;
        using var first = await host.PostAsync("/api/chat", request.ToJsonString(), Key);
        var wire = await GatewayTests.Success(first);
        var call = GatewayTests.Part(wire, "tool-input-available");
        var approval = GatewayTests.Part(wire, "tool-approval-request");
        Assert.True((bool?)call["providerExecuted"]);
        Assert.Equal("Poland", (string?)call["input"]!["country"]);
        Assert.Null(approval["approvalDescriptor"]!["output"]);
        Assert.Equal(signed, approval["signature"] is not null);
        Assert.DoesNotContain("tool-output-available", wire);
        Assert.DoesNotContain("Found", host.Requests.Single().Body!.ToJsonString());
        Assert.Equal(0, invoked);

        var decision = HostedDecision(call, approval, approve);
        decision["output"] = "client-selected result";
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(decision) });
        if (signed)
        {
            using var wrongCaller = await resumeHost.PostAsync("/api/chat", request.ToJsonString(), (Key.Name, "different-credential"));
            Assert.False(wrongCaller.IsSuccessStatusCode);
            decision["input"]!["country"] = "tampered";
            using var tampered = await resumeHost.PostAsync("/api/chat", request.ToJsonString(), Key);
            Assert.False(tampered.IsSuccessStatusCode);
            decision["input"] = call["input"]!.DeepClone();
            decision["approval"]!.AsObject().Remove("signature");
            using var unsigned = await resumeHost.PostAsync("/api/chat", request.ToJsonString(), Key);
            Assert.False(unsigned.IsSuccessStatusCode);
            decision["approval"]!["signature"] = approval["signature"]!.DeepClone();
        }
        if (approve)
        {
            authorized = false;
            using var denied = await resumeHost.PostAsync("/api/chat", request.ToJsonString(), Key);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            authorized = true;
        }
        Assert.Equal(0, invoked);
        using var resumed = await resumeHost.PostAsync("/api/chat", request.ToJsonString(), Key);
        var completed = await GatewayTests.Success(resumed);
        var input = resumeHost.Requests.Last().Body!["input"]!.AsArray();
        var forwarded = Assert.Single(input, item => (string?)item?["type"] == "function_call_output")!;
        if (approve)
        {
            var modelOutput = (string)forwarded["output"]!;
            Assert.Contains("Found", modelOutput);
            Assert.Contains("payload omitted", modelOutput);
            Assert.DoesNotContain(onlyBytes, modelOutput);
            Assert.DoesNotContain(pairedBytes, modelOutput);
            Assert.Contains(pairedBytes, completed);
            Assert.Contains(onlyBytes, completed);
        }
        else Assert.Equal("The user declined to run the MCP tool.", (string?)forwarded["output"]);
        Assert.DoesNotContain("client-selected result", input.ToJsonString());
        Assert.Equal(approve ? 1 : 0, invoked);
        var receipt = GatewayTests.Part(completed, "tool-input-available");
        Assert.Equal("streaik_hosted_mcp_result", (string?)receipt["toolName"]);
        receipt["type"] = "dynamic-tool";
        receipt["state"] = "output-available";
        receipt["output"] = GatewayTests.Part(completed, "tool-output-available")["output"]!.DeepClone();
        decision.Parent!.AsArray().Add(receipt);
        request["messages"]!.AsArray().Add(JsonNode.Parse("""{"id":"u2","role":"user","parts":[{"type":"text","text":"Continue"}]}"""));
        using var next = await host.PostAsync("/api/chat", request.ToJsonString(), Key);
        await GatewayTests.Success(next);
        Assert.Contains(host.Requests.Last().Body!["input"]!.AsArray(), item => (string?)item?["type"] == "function_call_output");
        Assert.DoesNotContain(pairedBytes, host.Requests.Last().Body!.ToJsonString());
        Assert.DoesNotContain(onlyBytes, host.Requests.Last().Body!.ToJsonString());
        Assert.Equal(approve ? 1 : 0, invoked);
    }

    [Fact]
    public async Task API_Chat_resumes_an_approved_built_in_tool()
    {
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var input = request.Body!["input"]!.ToJsonString();
            if (input.Contains("clock-api-call", StringComparison.Ordinal))
            {
                Assert.Contains("utcNow", input);
                return FixtureHost.Reply(request);
            }
            var result = Result(new { type = "function_call", call_id = "clock-api-call", name = HostedToolTurn.CurrentDateTime, arguments = "{}" });
            return FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{result}}}""");
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new Streaik.Vercel.Security.ToolApprovalSigner("local-test-signing-key"));
        });
        var request = JsonNode.Parse("""
            {"model":"openai/test","id":"clock-chat","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"What time is it?"}]}],
             "tools":[{"name":"date_time","inputSchema":{"type":"object","date_time":{}}}]}
            """)!;
        using var first = await host.PostAsync("/api/chat", request.ToJsonString(), Key);
        var wire = await GatewayTests.Success(first);
        var decision = HostedDecision(GatewayTests.Part(wire, "tool-input-available"), GatewayTests.Part(wire, "tool-approval-request"), true);
        Assert.DoesNotContain("utcNow", wire);
        Assert.Single(host.Requests);
        request["messages"]!.AsArray().Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(decision) });
        using var resumed = await host.PostAsync("/api/chat", request.ToJsonString(), Key);
        Assert.Contains("utcNow", await GatewayTests.Success(resumed));
        Assert.Equal(2, host.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Turning_off_resources_preserves_completed_hosted_receipts_but_rejects_pending_approval(bool explicitClient)
    {
        var reads = 0;
        const string output = "Signed resource contents";
        await using var host = await FixtureHost.StartAsync(request =>
        {
            var input = request.Body!["input"]!.ToJsonString();
            if (input.Contains(output, StringComparison.Ordinal)) return FixtureHost.Reply(request);
            var result = Result(new { type = "function_call", call_id = "read-api-call", name = HostedToolTurn.ResourceRead,
                arguments = """{"server_label":"docs","uri":"docs://reference"}""" });
            return FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{result}}}""");
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new Streaik.Vercel.Security.ToolApprovalSigner("local-test-signing-key"));
            services.AddSingleton(new HostedToolAccess((_, _, _, _) => ValueTask.FromResult<McpEndpointAccess?>(new() { AllowResources = true }),
                CreateMcpHandler: _ => new McpFixture(() => { }, readResource: () =>
                {
                    reads++;
                    return $$"""{"contents":[{"uri":"docs://reference","text":"{{output}}"}]}""";
                })));
        });
        var request = JsonNode.Parse("""
            {"model":"openai/test","id":"resource-replay","messages":[{"id":"u","role":"user","parts":[{"type":"text","text":"Read the reference"}]}],
             "tools":[{"name":"mcp","inputSchema":{"type":"object","mcp":{"server_label":"docs","server_url":"https://docs.example.test/mcp"}}},
                      {"name":"resource_search","inputSchema":{"type":"object","resource_search":{}}},
                      {"name":"resource_read","inputSchema":{"type":"object","resource_read":{}}}]}
            """)!;
        var tools = request["tools"]!.AsArray();
        var descriptor = tools[^1]!;
        if (explicitClient) descriptor["inputSchema"]!["resource_read"]!["execution"] = "client";
        using var first = await host.PostAsync("/api/chat", request.ToJsonString(), Key);
        var wire = await GatewayTests.Success(first);
        var decision = HostedDecision(GatewayTests.Part(wire, "tool-input-available"), GatewayTests.Part(wire, "tool-approval-request"), true);
        var history = request["messages"]!.AsArray();
        history.Add(new JsonObject { ["id"] = "a", ["role"] = "assistant", ["parts"] = new JsonArray(decision) });
        tools.Remove(descriptor);
        using var blocked = await host.PostAsync("/api/chat", request.ToJsonString(), Key);
        Assert.False(blocked.IsSuccessStatusCode);
        Assert.Equal(0, reads);

        tools.Add(descriptor);
        using var approved = await host.PostAsync("/api/chat", request.ToJsonString(), Key);
        var completed = await GatewayTests.Success(approved);
        var receipt = GatewayTests.Part(completed, "tool-input-available");
        Assert.Equal("streaik_hosted_mcp_result", (string?)receipt["toolName"]);
        receipt["type"] = "dynamic-tool";
        receipt["state"] = "output-available";
        receipt["output"] = GatewayTests.Part(completed, "tool-output-available")["output"]!.DeepClone();
        decision.Parent!.AsArray().Add(receipt);
        tools.Remove(descriptor);
        using var replayed = await host.PostAsync("/api/chat", request.ToJsonString(), Key);
        await GatewayTests.Success(replayed);
        var replay = host.Requests.Last().Body!;
        Assert.Contains(output, replay["input"]!.ToJsonString());
        Assert.DoesNotContain("read_resource", replay["tools"]?.ToJsonString() ?? "");
        Assert.Equal(1, reads);
    }

    private static JsonObject HostedDecision(JsonNode call, JsonNode approval, bool approved) => new()
    {
        ["type"] = "dynamic-tool", ["toolName"] = call["toolName"]!.DeepClone(), ["toolCallId"] = call["toolCallId"]!.DeepClone(),
        ["state"] = "approval-responded", ["providerExecuted"] = true, ["input"] = call["input"]!.DeepClone(),
        ["toolMetadata"] = call["toolMetadata"]!.DeepClone(),
        ["approval"] = new JsonObject { ["id"] = approval["approvalId"]!.DeepClone(), ["approved"] = approved,
            ["signature"] = approval["signature"]?.DeepClone() }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Converted_API_Chat_approval_only_dispatches_after_permission(bool approve)
    {
        var invoked = 0;
        var rounds = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (++rounds != 1) return FixtureHost.Reply(request);
            return FixtureHost.Sse($$"""{"type":"response.completed","sequence_number":0,"response":{{Result(new
                { type = "mcp_approval_request", id = "native_approval", server_label = "inventory", name = "lookup", arguments = "{\"sku\":\"A-1\"}" })}}}""");
        }, configure: services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((label, endpoint, _, _) => ValueTask.FromResult(
                label == "inventory" && endpoint == Endpoint ? new McpEndpointAccess { ToolNames = new HashSet<string> { "lookup" } } : null),
                CreateMcpHandler: _ => new McpFixture(() => invoked++)));
        }, configureApp: Identify);
        const string provider = """
            "providerMetadata":{"openai":{"tools":[{"type":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp","allowed_tools":["lookup"]}]}}
            """;
        const string user = """{"id":"u","role":"user","parts":[{"type":"text","text":"hello"}]}""";
        using var first = await host.PostAsync("/api/chat", $$"""{"model":"openai/test","id":"chat-1","messages":[{{user}}],{{provider}}}""", Key);
        var sse = await first.Content.ReadAsStringAsync();
        Assert.True(first.IsSuccessStatusCode, sse);
        var approvalEvent = sse.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line[6..])!)
            .Single(part => (string?)part["type"] == "tool-approval-request");
        Assert.Equal("A-1", (string?)GatewayTests.Part(sse, "tool-input-available")["input"]!["sku"]);
        Assert.Null(approvalEvent["approvalDescriptor"]!["output"]);
        Assert.Equal(0, invoked);
        var decision = HostedDecision(GatewayTests.Part(sse, "tool-input-available"), approvalEvent, approve);
        decision["output"] = "client-selected result";
        var messages = JsonSerializer.Serialize(new[] { new { id = "assistant", role = "assistant", parts = new[] { decision } } });
        using var resumed = await host.PostAsync("/api/chat", $$"""{"model":"openai/test","id":"chat-1","messages":[{{user}},{{messages[1..^1]}}],{{provider}}}""", Key);
        Assert.True(resumed.IsSuccessStatusCode, await resumed.Content.ReadAsStringAsync());
        var replay = Assert.Single(host.Requests.Last().Body!["input"]!.AsArray(), item => (string?)item?["type"] == "mcp_call")!;
        Assert.Equal("mcp_call", (string?)replay["type"]);
        var forwarded = replay["output"]?.GetValue<string>();
        if (approve) Assert.Contains("Found", forwarded);
        else Assert.Null(forwarded);
        Assert.Equal(approve ? 1 : 0, invoked);
    }

    private static void Identify(WebApplication app) => app.Use(async (context, next) =>
    {
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "fixture-user")], "fixture"));
        await next(context);
    });

    [Theory]
    [InlineData("language", "decision", 0.9, false)]
    [InlineData("decision", "language", 0.1, false)]
    [InlineData("language", "decision", 0.9, true)]
    public async Task Hosted_search_uses_the_override_and_never_retries_a_dispatched_decision(string firstType, string secondType, double probability, bool fail)
    {
        JsonNode? searchResult = null;
        var calls = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Path == "/v1/models") return FixtureHost.Json($$"""
                {"data":[{"id":"gpt-6-luna","type":"{{firstType}}"},{"id":"gpt-6-luna","type":"{{secondType}}"}]}
                """);
            if (request.Path == "/v1/decisions")
            {
                Assert.Equal("gpt-6-luna", (string?)request.Body!["model"]);
                var question = Assert.Single(request.Body["questions"]!.AsArray())!;
                Assert.Contains("lookup", (string?)question["instructions"]);
                Assert.DoesNotContain("https://inventory", question.ToJsonString());
                return fail ? new HttpResponseMessage(HttpStatusCode.BadGateway) : FixtureHost.Json(JsonSerializer.Serialize(new
                {
                    model = "gpt-6-luna", answers = new[] { new { type = "predicate", name = (string?)question["name"], probability } },
                    usage = new { input_tokens = 12, output_tokens = 0, total_tokens = 12 },
                }));
            }
            Assert.Equal("/v1/responses", request.Path);
            Assert.Equal("test", (string?)request.Body!["model"]);
            if (calls++ == 0) return FixtureHost.Json(Result(new { type = "function_call", call_id = "search",
                name = "client_tool_search", arguments = "{\"goal\":\"lookup\"}" }));
            var output = Assert.Single(request.Body["input"]!.AsArray(), item => (string?)item?["type"] == "function_call_output");
            searchResult = JsonNode.Parse((string)output!["output"]!);
            return FixtureHost.Reply(request);
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((label, endpoint, _, _) => ValueTask.FromResult(
                label == "inventory" && endpoint == Endpoint ? new McpEndpointAccess { ToolNames = new HashSet<string> { "lookup" } } : null),
                CreateMcpHandler: _ => new McpFixture(() => throw new InvalidOperationException("Search must not execute the remote tool."))));
        }, decisions: true);

        using var response = await host.PostAsync("/v1/responses", """
            {"model":"openai/test","input":"Find an inventory tool.","tools":[
              {"type":"mcp","name":"mcp","server_label":"inventory","server_url":"https://inventory.example.test/mcp","defer_loading":true},
              {"type":"tool_search","name":"tool_search","model":"openai/gpt-6-luna"}]}
            """, Key);
        await GatewayTests.Success(response);
        Assert.Single(host.Requests, request => request.Path == "/v1/decisions");
        Assert.Equal(2, calls);
        Assert.NotNull(searchResult);
        if (fail)
        {
            Assert.True((bool?)searchResult["isError"]);
            Assert.Equal("Decisions search could not be completed.", (string?)searchResult["error"]);
            Assert.Null(searchResult["selectedTools"]);
        }
        else
        {
            Assert.DoesNotContain("isError", searchResult.ToJsonString());
            var selected = searchResult["selectedTools"]!.AsArray();
            if (probability > .5) Assert.Equal("lookup", (string?)Assert.Single(selected)!["name"]);
            else Assert.Empty(selected);
        }
    }

    private static string Result(object item) => JsonSerializer.Serialize(new { id = "resp_test", @object = "response", model = "test", status = "completed", output = new[] { item } });

    internal sealed class McpFixture(Action invoked, Func<CancellationToken, Task>? beforeResult = null, Action<HttpRequestMessage>? observe = null,
        string? toolResult = null, Action<JsonElement>? observeCall = null, string? toolList = null, Func<string>? readResource = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is null) return new(HttpStatusCode.NoContent);
            observe?.Invoke(request);
            using var document = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
            var json = document.RootElement;
            if (!json.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            var method = json.GetProperty("method").GetString();
            if (method == "server/discover") return FixtureHost.Json($$$"""{"jsonrpc":"2.0","id":{{{id.GetRawText()}}},"error":{"code":-32601,"message":"Unknown method"}}""");
            var result = method switch
            {
                "initialize" when readResource is not null => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{},"resources":{}},"serverInfo":{"name":"fixture","version":"1"}}""",
                "initialize" => """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}""",
                "tools/list" => toolList ?? """{"tools":[{"name":"lookup","inputSchema":{"type":"object"}}]}""",
                "tools/call" => toolResult ?? """{"content":[{"type":"text","text":"Found"}]}""",
                "resources/read" when readResource is not null => readResource(),
                _ => throw new InvalidOperationException("Unexpected MCP request.")
            };
            if (method == "tools/call")
            {
                observeCall?.Invoke(json.GetProperty("params"));
                invoked();
                if (beforeResult is not null) await beforeResult(ct);
            }
            return FixtureHost.Json($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""");
        }
    }
}
