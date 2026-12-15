using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Streaik.Mcp.Hosting;
using Streaik.Tools;

namespace Streaik.Gateway.Tests;

public sealed class HostedResourceTests
{
    private const string Api = "/api/chat";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";
    private const string Chat = "/v1/chat/completions";
    private const string Template = "calendar://events/{date}";
    private const string ResourceUri = "calendar://events/2026-12-03";
    private const string Function = "read_resource";
    private const string Result = "calendar event from MCP";
    private const string Token = "Bearer private-mcp-fixture";

    [Theory]
    [InlineData(Api, "anthropic/test", Messages, null, false)]
    [InlineData(Responses, "openai/test", Responses, null, false)]
    [InlineData(Messages, "anthropic/test", Messages, null, false)]
    [InlineData(Chat, "openai/test", Chat, null, false)]
    [InlineData(Api, "anthropic/test", Messages, "{}", true)]
    [InlineData(Responses, "openai/test", Responses, "{}", true)]
    [InlineData(Messages, "anthropic/test", Messages, "{}", true)]
    [InlineData(Chat, "openai/test", Chat, "{}", true)]
    [InlineData(Api, "anthropic/test", Messages, """{"execution":"client"}""", true)]
    [InlineData(Responses, "openai/test", Responses, """{"execution":"client"}""", true)]
    [InlineData(Messages, "anthropic/test", Messages, """{"execution":"client"}""", true)]
    [InlineData(Chat, "openai/test", Chat, """{"execution":"client"}""", true)]
    public async Task Hosted_resource_policy_controls_the_catalog_and_read_tool(string path, string model, string upstream, string? policy, bool allowed)
    {
        var reads = 0;
        var listCalls = 0;
        var templateCalls = 0;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddStreaikMcpTransport()
            .WithListResourcesHandler((_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                return ValueTask.FromResult(new ListResourcesResult { Resources = [] });
            })
            .WithListResourceTemplatesHandler((_, _) =>
            {
                Interlocked.Increment(ref templateCalls);
                return ValueTask.FromResult(new ListResourceTemplatesResult { ResourceTemplates = [new() { Name = "Calendar events", UriTemplate = Template },
                    new() { Name = "User only", UriTemplate = "calendar://private/{date}", Annotations = new() { Audience = [Role.User] } }],
                });
            })
            .WithReadResourceHandler((request, _) =>
            {
                Interlocked.Increment(ref reads);
                Assert.Equal(ResourceUri, request.Params?.Uri);
                return ValueTask.FromResult(new ReadResourceResult { Contents = [new TextResourceContents { Uri = ResourceUri, Text = Result }] });
            });
        await using var mcp = builder.Build();
        mcp.Use(async (context, next) =>
        {
            Assert.Equal(Token, context.Request.Headers.Authorization.ToString());
            await next();
        });
        mcp.MapStreaikMcpTransport("/calendar", null, session => session.ServerInstructions = "Check the calendar before answering.");
        await mcp.StartAsync();
        var endpoint = new Uri(mcp.Urls.Single() + "/calendar");

        await using var gateway = await FixtureHost.StartAsync(request =>
        {
            Assert.Equal(upstream, request.Path);
            var raw = Assert.IsType<string>(request.RawBody);
            Assert.DoesNotContain("resource_read", raw);
            if (!allowed)
            {
                Assert.DoesNotContain(Function, raw);
                Assert.DoesNotContain("search_resources", raw);
                Assert.DoesNotContain("mcpResourceCatalog", raw);
                Assert.DoesNotContain(Template, raw);
                return FixtureHost.Reply(request);
            }
            Assert.Contains("modelContextProtocolServer", raw);
            Assert.Contains("Check the calendar before answering.", raw);
            Assert.Contains(Template, raw);
            Assert.DoesNotContain("calendar://private/", raw);
            Assert.DoesNotContain(Token, raw);
            Assert.Contains(endpoint.AbsoluteUri, raw);
            var tool = Assert.Single(request.Body!["tools"]!.AsArray())!;
            Assert.Equal(Function, (string?)(upstream == Chat ? tool["function"]!["name"] : tool["name"]));
            Assert.Equal(1, Volatile.Read(ref listCalls));
            if (raw.Contains(Result, StringComparison.Ordinal))
            {
                Assert.Equal(1, Volatile.Read(ref reads));
                return FixtureHost.Reply(request);
            }
            Assert.Equal(0, Volatile.Read(ref reads));
            return Call(request);
        }, services =>
        {
            services.AddStreaikHostedTools();
            services.AddSingleton(new HostedToolAccess((label, url, _, _) => ValueTask.FromResult<McpEndpointAccess?>(label == "calendar" && url == endpoint
                ? new() { AllowResources = true, AllowHttp = true, AllowedRequestHeaders = new HashSet<string> { "Authorization" } } : null)));
        }, compatibleChat: true);
        var turn = Turn(path, model, endpoint);
        if (policy is not null)
            turn["tools"]!.AsArray().Add(Descriptor(path, "resource_read", JsonNode.Parse(policy)!.AsObject()));
        if (!allowed)
            turn["tools"]!.AsArray().Add(Descriptor(path, "resource_search", new()));
        using var response = await gateway.PostAsync(path, turn.ToJsonString(),
            [("X-OpenAI-Key", "openai-fixture"), ("X-Anthropic-Key", "anthropic-fixture"), ("Anthropic-Version", "2023-06-01"),
                (McpContextBlock.RequestHeader, "1")]);
        var result = await GatewayTests.Success(response);
        Assert.Contains("hello", result);
        if (allowed && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            Assert.Contains(path == Api ? McpContextBlock.UiPartType : McpContextBlock.StreamType, result);
            Assert.Contains("Check the calendar before answering.", result);
            Assert.DoesNotContain(Token, result);
            Assert.DoesNotContain("calendar://private/", result);
        }
        Assert.Equal(allowed ? 2 : 1, gateway.Requests.Count);
        Assert.Equal(allowed ? 1 : 0, reads);
        Assert.Equal(allowed ? 1 : 0, listCalls);
        Assert.Equal(allowed ? 1 : 0, templateCalls);
    }

    [Theory]
    [InlineData(Api, "openai/test", false)]
    [InlineData(Responses, "openai/test", true)]
    [InlineData(Messages, "anthropic/test", false)]
    [InlineData(Chat, "openai/test", true)]
    public async Task Removed_enabled_option_is_rejected(string path, string model, bool enabled)
    {
        await using var gateway = await FixtureHost.StartAsync(configure: services => services.AddStreaikHostedTools(), compatibleChat: true);
        var turn = Turn(path, model, new Uri("https://example.test/mcp"));
        turn["tools"]!.AsArray().Add(Descriptor(path, "resource_read", new() { ["enabled"] = enabled }));
        using var response = await gateway.PostAsync(path, turn.ToJsonString(),
            [("X-OpenAI-Key", "openai-fixture"), ("X-Anthropic-Key", "anthropic-fixture"), ("Anthropic-Version", "2023-06-01")]);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(gateway.Requests);
    }

    [Theory]
    [InlineData(Api, "openai/test")]
    [InlineData(Responses, "openai/test")]
    [InlineData(Messages, "anthropic/test")]
    [InlineData(Chat, "openai/test")]
    public async Task Provider_resource_execution_is_rejected_before_dispatch(string path, string model)
    {
        await using var gateway = await FixtureHost.StartAsync(configure: services => services.AddStreaikHostedTools(), compatibleChat: true);
        var turn = Turn(path, model, new Uri("https://example.test/mcp"));
        turn["tools"]!.AsArray().Add(Descriptor(path, "resource_read", new() { ["execution"] = "server" }));
        using var response = await gateway.PostAsync(path, turn.ToJsonString(),
            [("X-OpenAI-Key", "openai-fixture"), ("X-Anthropic-Key", "anthropic-fixture"), ("Anthropic-Version", "2023-06-01")]);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("resource_read does not support provider execution", await response.Content.ReadAsStringAsync());
        Assert.Empty(gateway.Requests);
    }

    private static JsonObject Turn(string path, string model, Uri endpoint)
    {
        var descriptor = new JsonObject
        {
            ["server_label"] = "calendar", ["server_url"] = endpoint.AbsoluteUri,
            ["headers"] = new JsonObject { ["Authorization"] = Token },
        };
        if (path == Responses)
            return new() { ["model"] = model, ["input"] = "Read the calendar", ["stream"] = true, ["tools"] = new JsonArray(Descriptor(path, "mcp", descriptor)) };
        var request = new JsonObject { ["model"] = model, [path == Api ? "maxOutputTokens" : "max_tokens"] = 128 };
        request["messages"] = JsonNode.Parse(path == Api
            ? """[{"id":"m1","role":"user","parts":[{"type":"text","text":"Read the calendar"}]}]"""
            : """[{"role":"user","content":"Read the calendar"}]""");
        if (path == Api) request["id"] = "hosted-resource-test";
        request["tools"] = new JsonArray(Descriptor(path, "mcp", descriptor));
        return request;
    }

    private static JsonObject Descriptor(string path, string name, JsonObject options)
    {
        if (path == Responses)
        {
            options["type"] = name;
            options["name"] = name;
            return options;
        }
        var schema = new JsonObject { ["type"] = "object", [name] = options };
        return path switch
        {
            Api => new() { ["name"] = name, ["inputSchema"] = schema },
            Messages => new() { ["name"] = name, ["input_schema"] = schema },
            _ => new() { ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["parameters"] = schema } },
        };
    }

    private static HttpResponseMessage Call(FixtureHost.UpstreamRequest request)
    {
        var input = JsonSerializer.Serialize(new { server_label = "calendar", uri = ResourceUri });
        var args = JsonSerializer.Serialize(input);
        return request.Path switch
        {
            Messages when request.Stream => FixtureHost.Sse(FixtureHost.MessageStart,
                $$$$"""{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"read-fixture","name":"{{{{Function}}}}","input":{}}}""",
                $$$"""{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":{{{args}}}}}""",
                """{"type":"content_block_stop","index":0}""",
                """{"type":"message_delta","delta":{"stop_reason":"tool_use"}}""", FixtureHost.MessageStop),
            Messages => FixtureHost.Json($$$"""{"type":"message","id":"m1","model":"test","role":"assistant","content":[{"type":"tool_use","id":"read-fixture","name":"{{{Function}}}","input":{{{input}}}}],"stop_reason":"tool_use"}"""),
            Chat => FixtureHost.Json($$$"""{"id":"c1","model":"test","choices":[{"index":0,"message":{"role":"assistant","tool_calls":[{"id":"read-fixture","type":"function","function":{"name":"{{{Function}}}","arguments":{{{args}}}}}]},"finish_reason":"tool_calls"}]}"""),
            Responses => FixtureHost.Sse($$$"""{"type":"response.completed","sequence_number":0,"response":{"id":"resp_fixture","object":"response","model":"test","status":"completed","created_at":1,"output":[{"type":"function_call","id":"fc_fixture","call_id":"read-fixture","name":"{{{Function}}}","arguments":{{{args}}}}]}}"""),
            _ => throw new InvalidOperationException(request.Path),
        };
    }
}
