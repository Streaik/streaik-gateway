using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Gateway.Sample;
using Streaik.Mcp.Hosting;

namespace Streaik.Gateway.Tests;

public sealed class OpenApiTests
{
    [Fact]
    public async Task DocumentIncludesEveryGatewayOperationAndRequestBody()
    {
        await using var host = await StartAsync();
        using var document = JsonDocument.Parse(await host.Client.GetStringAsync("/openapi/v1.json"));
        var root = document.RootElement;
        var paths = root.GetProperty("paths");
        (string Path, string? JsonProperty)[] posts =
        [
            ("/v1/chat/completions", "messages"), ("/v1/responses", "input"), ("/v1/messages", "max_tokens"), ("/api/chat", "messages"),
            ("/v1/decisions", "input"), ("/api/decisions", "state"), ("/api/extractions", "fields"),
            ("/v1/images/generations", "prompt"), ("/v1/images/edits", "images"), ("/api/images", "prompt"), ("/api/videos", "prompt"),
            ("/v1/audio/speech", "input"), ("/api/speech", "text"), ("/api/speech/stream", "text"), ("/v1/audio/transcriptions", null),
            ("/api/transcriptions", "audio"), ("/api/transcriptions/stream", "audio"), ("/api/realtime/token/{model}", null),
            ("/api/realtime/session/{model}", "sdp"), ("/v1/realtime/client_secrets", "session"), ("/v1/live/sessions", "transport"),
            ("/v1/embeddings", "input"), ("/api/embeddings", "values"), ("/api/rerank", "documents"), ("/v1/skills", "files"),
            ("/v1/skills/{skill_id}", "default_version"), ("/v1/skills/{skill_id}/versions", "default")
        ];
        Assert.Equal(posts.Length, paths.EnumerateObject().Count(p => p.Value.TryGetProperty("post", out _)));
        Assert.Equal(9, paths.EnumerateObject().Count(p => p.Value.TryGetProperty("get", out _)));
        AssertPathParameters(paths.GetProperty("/v1/skills/{skill_id}/versions/{version}/content").GetProperty("get"), "skill_id", "version");
        Assert.DoesNotContain(paths.EnumerateObject(), path => path.Name.StartsWith("/v1beta/", StringComparison.Ordinal));
        Assert.Equal(new[] { "Anthropic", "Model Context", "OpenAI", "Vercel" },
            root.GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        AssertTag(paths.GetProperty("/v1/models").GetProperty("get"), "OpenAI");
        AssertTag(paths.GetProperty("/v0.1/servers").GetProperty("get"), "Model Context");
        var video = paths.GetProperty("/api/videos/{providerId}/{operation}").GetProperty("get");
        AssertTag(video, "Vercel");
        AssertPathParameters(video, "operation", "providerId");

        JsonElement Post(string path) => paths.GetProperty(path).GetProperty("post");
        JsonElement RequestContent(string path) => Post(path).GetProperty("requestBody").GetProperty("content");
        JsonElement ResponseContent(string path, string status = "200") => Post(path).GetProperty("responses").GetProperty(status).GetProperty("content");

        foreach (var (path, property) in posts)
        {
            var operation = Post(path);
            var tag = path == "/v1/messages" ? "Anthropic" : path.StartsWith("/api/", StringComparison.Ordinal) ? "Vercel" : "OpenAI";
            AssertTag(operation, tag);
            Assert.True(operation.GetProperty("requestBody").GetProperty("required").GetBoolean());
            if (path == "/v1/audio/transcriptions") continue;
            var schema = ResolveSchema(root, RequestContent(path).GetProperty("application/json").GetProperty("schema"));
            Assert.Equal("object", schema.GetProperty("type").GetString());
            if (property is not null) Assert.True(schema.GetProperty("properties").TryGetProperty(property, out _), $"{path} is missing {property}.");
        }

        AssertPathParameters(Post("/api/realtime/token/{model}"), "model");
        AssertPathParameters(Post("/api/realtime/session/{model}"), "model");

        var chat = ResolveSchema(root, RequestContent("/api/chat").GetProperty("application/json").GetProperty("schema"));
        var chatProperties = chat.GetProperty("properties");
        foreach (var removed in new[] { "temperature", "topP", "clientToolResultApproval" })
            Assert.False(chatProperties.TryGetProperty(removed, out _));
        var reasoning = chatProperties.GetProperty("reasoning");
        Assert.Equal(new[] { "null", "string" }, reasoning.GetProperty("type").EnumerateArray().Select(value => value.GetString()).Order());
        Assert.Equal(new[] { "low", "medium", "high", null }, reasoning.GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
        if (chat.TryGetProperty("required", out var required))
            Assert.DoesNotContain(required.EnumerateArray(), property => property.GetString() == "reasoning");

        var responses = ResolveSchema(root, RequestContent("/v1/responses").GetProperty("application/json").GetProperty("schema"));
        var input = ResolveSchema(root, responses.GetProperty("properties").GetProperty("input"));
        var inputTypes = input.GetProperty("anyOf").EnumerateArray().Select(s => s.GetProperty("type").GetString()).ToArray();
        Assert.Contains("string", inputTypes);
        Assert.Contains("array", inputTypes);

        var imageForm = RequestContent("/v1/images/edits").GetProperty("multipart/form-data").GetProperty("schema").GetProperty("properties");
        Assert.Equal("binary", imageForm.GetProperty("image").GetProperty("items").GetProperty("format").GetString());
        Assert.Equal("binary", imageForm.GetProperty("mask").GetProperty("format").GetString());
        var transcription = RequestContent("/v1/audio/transcriptions");
        Assert.False(transcription.TryGetProperty("application/json", out _));
        var audioForm = transcription.GetProperty("multipart/form-data").GetProperty("schema");
        Assert.Equal("model", Assert.Single(audioForm.GetProperty("required").EnumerateArray()).GetString());
        Assert.Equal(new[] { "file", "url", "audio_base64", "upload_id" }, audioForm.GetProperty("oneOf").EnumerateArray()
            .Select(source => Assert.Single(source.GetProperty("required").EnumerateArray()).GetString()));
        Assert.Equal("binary", audioForm.GetProperty("properties").GetProperty("file").GetProperty("format").GetString());

        Assert.True(ResponseContent("/v1/chat/completions").TryGetProperty("application/json", out _));
        Assert.Equal("string", ResponseContent("/v1/chat/completions").GetProperty("text/event-stream").GetProperty("schema").GetProperty("type").GetString());
        Assert.True(ResponseContent("/api/chat").TryGetProperty("text/event-stream", out _));
        foreach (var path in new[] { "/v1/decisions", "/api/decisions", "/api/extractions" })
            Assert.Equal("application/json", Assert.Single(ResponseContent(path).EnumerateObject()).Name);
        Assert.Equal("binary", ResponseContent("/v1/audio/speech").GetProperty("audio/mpeg").GetProperty("schema").GetProperty("format").GetString());
        Assert.True(ResponseContent("/v1/live/sessions", "201").TryGetProperty("application/json", out _));
    }

    [Fact]
    public async Task Skills_use_only_OpenAI_paths_and_describe_both_upload_formats()
    {
        await using var host = await StartAsync();
        using var removed = await host.GetAsync("/api/skills/upload-targets");
        Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        using var document = JsonDocument.Parse(await host.Client.GetStringAsync("/openapi/v1.json"));
        var root = document.RootElement;
        var paths = root.GetProperty("paths").EnumerateObject().Where(path => path.Name.StartsWith("/v1/skills", StringComparison.Ordinal)
            || path.Name.StartsWith("/api/skills", StringComparison.Ordinal))
            .ToDictionary(path => path.Name, path => path.Value);
        var expected = new Dictionary<string, string[]>
        {
            ["/v1/skills"] = ["get", "post"], ["/v1/skills/{skill_id}"] = ["delete", "get", "post"],
            ["/v1/skills/{skill_id}/content"] = ["get"], ["/v1/skills/{skill_id}/versions"] = ["get", "post"],
            ["/v1/skills/{skill_id}/versions/{version}"] = ["delete", "get"],
            ["/v1/skills/{skill_id}/versions/{version}/content"] = ["get"]
        };
        Assert.Equal(expected.Keys.Order(), paths.Keys.Order());
        foreach (var (path, operations) in expected)
            Assert.Equal(operations, paths[path].EnumerateObject().Select(operation => operation.Name).Order());

        foreach (var listPath in new[] { "/v1/skills", "/v1/skills/{skill_id}/versions" })
        {
            var pagination = paths[listPath].GetProperty("get").GetProperty("parameters").EnumerateArray()
                .Where(p => p.GetProperty("in").GetString() == "query")
                .ToDictionary(p => p.GetProperty("name").GetString()!, p => p.GetProperty("schema"));
            Assert.Equal(new[] { "after", "limit", "order" }, pagination.Keys.Order());
            Assert.Equal(0, pagination["limit"].GetProperty("minimum").GetInt32());
            Assert.Equal(100, pagination["limit"].GetProperty("maximum").GetInt32());
            var upload = paths[listPath].GetProperty("post").GetProperty("requestBody").GetProperty("content");
            foreach (var media in new[] { "application/json", "multipart/form-data" })
            {
                var schema = upload.GetProperty(media).GetProperty("schema");
                var properties = schema.GetProperty("properties");
                var files = properties.GetProperty("files").GetProperty("anyOf").EnumerateArray().ToArray();
                Assert.Equal("string", files[0].GetProperty("type").GetString());
                if (media == "multipart/form-data") Assert.Equal("binary", files[0].GetProperty("format").GetString());
                Assert.Equal(500, files[1].GetProperty("maxItems").GetInt32());
                Assert.Equal("files", Assert.Single(schema.GetProperty("required").EnumerateArray()).GetString());
                Assert.Equal(listPath.EndsWith("/versions"), properties.TryGetProperty("default", out _));
            }
        }

        var update = paths["/v1/skills/{skill_id}"].GetProperty("post").GetProperty("requestBody").GetProperty("content");
        var updateSchema = ResolveSchema(root, update.GetProperty("application/json").GetProperty("schema"));
        Assert.Equal("default_version", Assert.Single(updateSchema.GetProperty("required").EnumerateArray()).GetString());
        foreach (var path in expected.Keys.Where(path => path.EndsWith("/content")))
        {
            var content = paths[path].GetProperty("get").GetProperty("responses").GetProperty("200").GetProperty("content");
            foreach (var media in new[] { "application/binary", "application/zip" })
                Assert.Equal("binary", content.GetProperty(media).GetProperty("schema").GetProperty("format").GetString());
        }
    }

    [Fact]
    public async Task CapabilityViewGroupsTheSameOperationsByCapabilityThenRoutePrefix()
    {
        await using var host = await StartAsync();
        var family = JsonNode.Parse(await host.Client.GetStringAsync("/openapi/v1.json"))!;
        var capability = JsonNode.Parse(await host.Client.GetStringAsync("/openapi/capabilities.json"))!;
        var capabilityPaths = capability["paths"]!.AsObject();
        var groups = capability["x-tagGroups"]!.AsArray();
        var displayNames = capability["tags"]!.AsArray().ToDictionary(
            tag => tag!["name"]!.GetValue<string>(), tag => tag!["x-displayName"]!.GetValue<string>());

        (string Name, string[] Paths)[] expected =
        [
            ("Chat", ["/v1/chat/completions", "/v1/responses", "/v1/messages", "/api/chat"]),
            ("Decisions", ["/v1/decisions", "/api/decisions"]),
            ("Extractions", ["/api/extractions"]),
            ("Images", ["/v1/images/generations", "/v1/images/edits", "/api/images"]),
            ("Videos", ["/api/videos", "/api/videos/{providerId}/{operation}"]),
            ("Speech", ["/v1/audio/speech", "/api/speech", "/api/speech/stream"]),
            ("Transcriptions", ["/v1/audio/transcriptions", "/api/transcriptions", "/api/transcriptions/stream"]),
            ("Realtime", ["/v1/realtime/client_secrets", "/v1/live/sessions", "/api/realtime/token/{model}", "/api/realtime/session/{model}"]),
            ("Embeddings", ["/v1/embeddings", "/api/embeddings"]),
            ("Rerank", ["/api/rerank"]),
            ("LLM", ["/v1/models"]),
            ("Skills", ["/v1/skills", "/v1/skills/{skill_id}", "/v1/skills/{skill_id}/content", "/v1/skills/{skill_id}/versions",
                "/v1/skills/{skill_id}/versions/{version}", "/v1/skills/{skill_id}/versions/{version}/content"]),
            ("Model Context", ["/v0.1/servers"])
        ];
        Assert.Equal(expected.Select(item => item.Name), groups.Select(group => group!["name"]!.GetValue<string>()));
        Assert.Equal(expected.SelectMany(item => item.Paths).Order(StringComparer.Ordinal),
            capabilityPaths.Select(path => path.Key).Order(StringComparer.Ordinal));

        foreach (var ((name, paths), group) in expected.Zip(groups))
        {
            var sectionTags = new List<string>();
            foreach (var prefix in new[] { "/v1", "/api", "/v0.1" })
            {
                var sectionPaths = paths.Where(path => path.StartsWith(prefix + "/", StringComparison.Ordinal)).ToArray();
                if (sectionPaths.Length == 0) continue;
                var tag = $"{name} {prefix}";
                sectionTags.Add(tag);
                Assert.True(displayNames.Remove(tag, out var displayName), $"Missing tag: {tag}");
                Assert.Equal(prefix, displayName);
                foreach (var path in sectionPaths)
                    foreach (var (_, value) in capabilityPaths[path]!.AsObject())
                    {
                        var operation = value!.AsObject();
                        Assert.Equal(tag, Assert.Single(operation["tags"]!.AsArray())!.GetValue<string>());
                        operation.Remove("tags");
                    }
            }
            Assert.Equal(sectionTags, group!["tags"]!.AsArray().Select(tag => tag!.GetValue<string>()));
        }
        Assert.Empty(displayNames);

        foreach (var (_, path) in family["paths"]!.AsObject())
            foreach (var (_, operation) in path!.AsObject())
                operation!.AsObject().Remove("tags");

        Assert.True(JsonNode.DeepEquals(family["paths"], capabilityPaths), "Only the operation tags should differ.");
        Assert.True(JsonNode.DeepEquals(family["components"], capability["components"]), "Both documents should use the same components.");
    }

    [Theory]
    [InlineData("/v1/messages", "text/plain", HttpStatusCode.UnsupportedMediaType, "Expected application/json.", true)]
    [InlineData("/v1/messages", "application/json", HttpStatusCode.BadRequest, "Invalid request for this protocol.", true)]
    [InlineData("/v1/audio/transcriptions", "application/json", HttpStatusCode.UnsupportedMediaType, "Expected multipart/form-data.", false)]
    public async Task RequestMetadataDoesNotReplaceGatewayErrorHandling(string path, string mediaType, HttpStatusCode status, string message, bool messages)
    {
        await using var host = await StartAsync();
        using var content = new StringContent("{", Encoding.UTF8, mediaType);
        using var response = await host.Client.PostAsync(path, content);
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(message, body.GetProperty("error").GetProperty("message").GetString());
        if (messages) Assert.Equal("error", body.GetProperty("type").GetString());
        Assert.Empty(host.Requests);
    }

    private static Task<FixtureHost> StartAsync() => FixtureHost.StartAsync(
        configure: services => services.AddOpenApi(GatewayOpenApi.Configure)
            .AddOpenApi(GatewayCapabilityOpenApi.DocumentName, GatewayCapabilityOpenApi.Configure),
        configureApp: app =>
        {
            app.MapStreaikMcpDiscovery();
            app.MapOpenApi();
        });

    private static JsonElement ResolveSchema(JsonElement root, JsonElement schema) => schema.TryGetProperty("$ref", out var reference)
        ? root.GetProperty("components").GetProperty("schemas").GetProperty(reference.GetString()!.Split('/')[^1])
        : schema;

    private static void AssertTag(JsonElement operation, string expected)
        => Assert.Equal(expected, Assert.Single(operation.GetProperty("tags").EnumerateArray()).GetString());

    private static void AssertPathParameters(JsonElement operation, params string[] names)
    {
        var parameters = operation.GetProperty("parameters").EnumerateArray().ToArray();
        Assert.Equal(names, parameters.Select(p => p.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        Assert.All(parameters, parameter =>
        {
            Assert.Equal("path", parameter.GetProperty("in").GetString());
            Assert.True(parameter.GetProperty("required").GetBoolean());
        });
    }
}
