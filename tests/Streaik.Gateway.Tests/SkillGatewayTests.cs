using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Streaik.Gateway.Tests;

public sealed class SkillGatewayTests
{
    internal const string Skill = """{"id":"skill_1","name":"daily-notes","description":"Summarize meeting notes.","created_at":1,"default_version":"1","latest_version":"2","object":"skill"}""";
    private const string Second = """{"id":"skill_2","name":"daily-brief","description":"Write a daily brief.","created_at":2,"default_version":"1","latest_version":"1","object":"skill"}""";
    private const string Version = """{"id":"sv_2","skill_id":"skill_1","version":"2","created_at":2,"name":"daily-notes","description":"Summarize notes.","object":"skill.version"}""";

    [Fact]
    public async Task Hosted_skill_discovery_lists_metadata_then_activates_only_an_authorized_catalog_ID()
    {
        const string chat = "/v1/chat/completions";
        int rounds = 0, listings = 0, downloads = 0;
        await using var host = await FixtureHost.StartAsync(request =>
        {
            if (request.Path == "/v1/skills")
            {
                listings++;
                Assert.Equal("Bearer skill-key", request.Headers["Authorization"]);
                return FixtureHost.Json($$"""{"data":[{{Skill}}],"has_more":false}""");
            }
            if (request.Path == "/v1/skills/skill_1/versions/1/content")
            {
                downloads++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip("daily-notes/notes.txt")) };
            }
            Assert.Equal(chat, request.Path);
            var tools = request.Body!["tools"]!.AsArray().Select(tool => (string?)tool!["function"]!["name"]).ToArray();
            Assert.Contains("discover_skills", tools);
            Assert.Contains("activate_discovered_skill", tools);
            Assert.Contains("read_discovered_skill_resource", tools);
            Assert.Contains("device_tool", tools);
            var history = request.Body["messages"]!.ToJsonString();
            return ++rounds switch
            {
                1 => Emit("discover_skills", new { }),
                2 => CheckAndEmit("openai/skill_1", 0, "activate_discovered_skill", new { skill_id = "openai/not-in-catalog" }),
                3 => CheckAndEmit("accessible catalog skill", 0, "activate_discovered_skill", new { skill_id = "openai/skill_1" }),
                4 => CheckAndEmit("# Notes", 1, "read_discovered_skill_resource", new { skill_id = "openai/skill_1", path = "notes.txt" }),
                5 => CheckAndEmit("skillResource", 1, null, null),
                _ => throw new InvalidOperationException("Unexpected chat turn.")
            };

            HttpResponseMessage CheckAndEmit(string result, int expectedDownloads, string? tool, object? arguments)
            {
                Assert.Contains(result, history);
                Assert.Equal(expectedDownloads, downloads);
                return tool is null ? FixtureHost.Reply(request) : Emit(tool, arguments!);
            }

            HttpResponseMessage Emit(string name, object arguments) => FixtureHost.Json(JsonSerializer.Serialize(new
            {
                id = $"chat-{rounds}", model = "test", choices = new[] { new { index = 0, finish_reason = "tool_calls", message = new
                { role = "assistant", tool_calls = new[] { new { id = $"call-{rounds}", type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } } } } } }
            }));
        }, services => services.AddStreaikHostedTools());
        using var response = await host.PostAsync(chat, """
            {"model":"openai/test","messages":[{"role":"user","content":"Find a note-taking skill."}],"tools":[
             {"type":"function","function":{"name":"skill_discovery","parameters":{"type":"object","skill_discovery":{}}}},
             {"type":"function","function":{"name":"device_tool","parameters":{"type":"object"}}}]}
            """, ("X-OpenAI-Key", "skill-key"));
        var responseText = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} after {rounds} chat rounds, {listings} listings and {downloads} downloads. {responseText}\n" +
            string.Join('\n', host.Requests.Select(request => $"{request.Path}: {request.Body}")));
        Assert.Contains("hello", responseText);
        Assert.Equal((5, 1, 1), (rounds, listings, downloads));
    }

    [Fact]
    public async Task Lists_qualified_skills_and_versions_and_downloads_current_or_pinned_content()
    {
        var bytes = Zip();
        await using var host = await FixtureHost.StartAsync(request => request.Path switch
        {
            "/v1/skills" => FixtureHost.Json($$"""{"data":[{{Second}}],"last_id":"skill_2","has_more":true}"""),
            "/v1/skills?after=skill_2" => FixtureHost.Json($$"""{"data":[{{Skill}}],"has_more":false}"""),
            "/v1/skills/skill_1/versions" => FixtureHost.Json("""{"object":"list","data":[{"id":"sv_2","skill_id":"skill_1","version":"2","created_at":2,"name":"daily-notes","description":"Summarize notes."}]}"""),
            "/v1/skills/skill_1/content" or "/v1/skills/skill_1/versions/2/content" or "/v1/skills/versions/content" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) },
            _ => throw new InvalidOperationException(request.Path)
        });

        using var anonymous = await host.GetAsync("/v1/skills");
        Assert.Empty((await anonymous.Content.ReadFromJsonAsync<JsonNode>())!["data"]!.AsArray());
        Assert.Empty(host.Requests);
        using var page = await host.GetAsync("/v1/skills?limit=1&order=asc", ("X-OpenAI-Key", "skill-key"));
        var list = await page.Content.ReadFromJsonAsync<JsonNode>();
        Assert.Equal("openai/skill_1", list!["first_id"]!.GetValue<string>());
        Assert.True(list["has_more"]!.GetValue<bool>());
        using var next = await host.GetAsync("/v1/skills?limit=1&order=asc&after=openai%2Fskill_1", ("X-OpenAI-Key", "skill-key"));
        Assert.Equal("openai/skill_2", (await next.Content.ReadFromJsonAsync<JsonNode>())!["last_id"]!.GetValue<string>());
        using var versions = await host.GetAsync("/v1/skills/openai/skill_1/versions", ("X-OpenAI-Key", "skill-key"));
        var version = (await versions.Content.ReadFromJsonAsync<JsonNode>())!["data"]![0]!;
        Assert.Equal("openai/skill_1", version["skill_id"]!.GetValue<string>());
        Assert.Equal("skill.version", version["object"]!.GetValue<string>());
        foreach (var path in new[] { "/v1/skills/openai/skill_1/content", "/v1/skills/openai/skill_1/versions/2/content",
            "/v1/skills/openai%2Fskill_1/content", "/v1/skills/openai/versions/content" })
        {
            using var file = await host.GetAsync(path, ("X-OpenAI-Key", "skill-key"));
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal("application/zip", file.Content.Headers.ContentType?.MediaType);
            Assert.Equal(bytes, await file.Content.ReadAsByteArrayAsync());
        }
        Assert.All(host.Requests, request => Assert.Equal("Bearer skill-key", request.Headers["Authorization"]));
    }

    [Fact]
    public async Task Byok_upload_accepts_only_one_destination_key_and_a_valid_archive()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Path == "/v1/skills" && request.Method == "POST"
            ? FixtureHost.Json(Skill) : throw new InvalidOperationException(request.Path));
        using var targets = await host.GetAsync("/v1/skills/providers", ("x-openai-key", "skill-key"), ("x-anthropic-key", "unused"));
        Assert.Equal(HttpStatusCode.NotFound, targets.StatusCode);
        using var ambiguous = await host.PostFormAsync("/v1/skills", Form(), ("x-openai-key", "skill-key"), ("x-anthropic-key", "unused"));
        Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
        using var missing = await host.PostFormAsync("/v1/skills", Form());
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var unsupported = await host.PostFormAsync("/v1/skills", Form(), ("x-anthropic-key", "unused"));
        Assert.Equal(HttpStatusCode.NotFound, unsupported.StatusCode);
        Assert.Equal("The selected provider does not accept skill uploads.",
            (await unsupported.Content.ReadFromJsonAsync<JsonNode>())!["error"]!["message"]!.GetValue<string>());
        using var unsafePath = await host.PostFormAsync("/v1/skills", Form(Zip("daily-notes/../outside.txt")), ("x-openai-key", "skill-key"));
        Assert.Equal(HttpStatusCode.BadRequest, unsafePath.StatusCode);
        using var broken = await host.PostFormAsync("/v1/skills", Form([1, 2, 3]), ("x-openai-key", "skill-key"));
        Assert.Equal(HttpStatusCode.BadRequest, broken.StatusCode);
        Assert.Empty(host.Requests);

        using var uploaded = await host.PostFormAsync("/v1/skills", Form(), ("x-openai-key", "skill-key"), ("Authorization", "Bearer decoy"));
        Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        Assert.Equal("openai/skill_1", (await uploaded.Content.ReadFromJsonAsync<JsonNode>())!["id"]!.GetValue<string>());
        var sent = Assert.Single(host.Requests);
        Assert.Equal("Bearer skill-key", sent.Headers["Authorization"]);
        Assert.Contains("name=files", sent.RawBody);
        Assert.Contains("filename=skill.zip", sent.RawBody);
        Assert.Contains("daily-notes/SKILL.md", sent.RawBody);
    }

    internal static MultipartFormDataContent Form(byte[]? bytes = null)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes ?? Zip()), "files", "example.zip");
        return form;
    }

    [Fact]
    public async Task Authenticated_host_uses_selector_and_host_key_not_identity_or_byok_header()
    {
        const string scheme = "skill-fixture";
        await using var host = await FixtureHost.StartAsync(request => request.Path == "/v1/skills" && request.Method == "POST"
            ? FixtureHost.Json(Skill) : throw new InvalidOperationException(request.Path),
            configureHost: builder =>
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Providers:openai:ApiKey"] = "server-skill-key" });
                builder.Services.AddAuthentication(scheme).AddScheme<AuthenticationSchemeOptions, CallerAuth>(scheme, null);
                builder.Services.AddAuthorizationBuilder().AddPolicy(scheme, policy => policy.RequireAuthenticatedUser());
            }, authorization: scheme);
        const string path = "/v1/skills";
        var authorization = ("Authorization", "Bearer fixture-caller");
        var selector = ("X-Streaik-Provider", "openai");
        using var missingIdentity = await host.PostFormAsync(path, Form(), selector);
        Assert.Equal(HttpStatusCode.Unauthorized, missingIdentity.StatusCode);
        using var missingDestination = await host.PostFormAsync(path, Form(), authorization, ("x-openai-key", "decoy"));
        Assert.Equal(HttpStatusCode.BadRequest, missingDestination.StatusCode);
        Assert.Empty(host.Requests);
        using var targets = await host.GetAsync(path + "/providers", authorization);
        Assert.Equal(HttpStatusCode.NotFound, targets.StatusCode);
        using var unsupported = await host.PostFormAsync(path, Form(), authorization, ("X-Streaik-Provider", "anthropic"));
        Assert.Equal(HttpStatusCode.NotFound, unsupported.StatusCode);
        using var upload = await host.PostFormAsync(path, Form(), authorization, selector, ("x-openai-key", "decoy"));
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var sent = Assert.Single(host.Requests);
        Assert.Equal("Bearer server-skill-key", sent.Headers["Authorization"]);
        Assert.False(sent.Headers.ContainsKey("x-openai-key"));
        Assert.False(sent.Headers.ContainsKey("X-Streaik-Provider"));
    }

    [Fact]
    public async Task Native_bearer_supports_all_eleven_operations_with_upstream_scope_and_pagination()
    {
        const string list = "/v1/skills";
        const string skill = list + "/skill_1";
        const string versions = skill + "/versions";
        const string version = versions + "/2";
        const string updated = """{"id":"skill_1","name":"daily-notes","description":"Summarize meeting notes.","created_at":1,"default_version":"2","latest_version":"2","object":"skill"}""";
        const string empty = """{"object":"list","data":[],"first_id":null,"last_id":null,"has_more":false}""";
        var archive = Zip();
        await using var host = await FixtureHost.StartAsync(request => (request.Method, request.Path) switch
        {
            ("POST", list) or ("GET", skill) => FixtureHost.Json(Skill),
            ("GET", list + "?after=skill_0&limit=0&order=asc") => FixtureHost.Json(empty),
            ("POST", skill) => FixtureHost.Json(updated),
            ("DELETE", skill) => FixtureHost.Json("""{"id":"skill_1","deleted":true,"object":"skill.deleted"}"""),
            ("GET", versions + "?after=sv_1&limit=100&order=desc") => FixtureHost.Json($$"""{"object":"list","data":[{{Version}}],"first_id":"sv_2","last_id":"sv_2","has_more":true}"""),
            ("POST", versions) or ("GET", version) => FixtureHost.Json(Version),
            ("DELETE", version) => FixtureHost.Json("""{"id":"sv_2","deleted":true,"object":"skill.version.deleted","version":"2"}"""),
            ("GET", skill + "/content" or version + "/content") => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) },
            _ => throw new InvalidOperationException($"{request.Method} {request.Path}")
        });
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? body = null, bool binary = false)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body };
            request.Headers.Add("Authorization", "Bearer native-key");
            request.Headers.Add("OpenAI-Project", "proj_fixture");
            request.Headers.Add("OpenAI-Organization", "org_fixture");
            if (binary) request.Headers.Accept.ParseAdd("application/binary");
            return await host.Client.SendAsync(request);
        }
        async Task<JsonNode> Json(HttpMethod method, string path, HttpContent? body = null)
        {
            using var response = await Send(method, path, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        }

        Assert.Equal("skill_1", (string?)(await Json(HttpMethod.Post, list, Form()))["id"]);
        Assert.Equal("skill_1", (string?)(await Json(HttpMethod.Get, skill))["id"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(empty), await Json(HttpMethod.Get, list + "?after=skill_0&limit=0&order=asc")));
        using var directory = new MultipartFormDataContent();
        directory.Add(new StringContent("# Skill"), "files[]", "daily-notes/SKILL.md");
        directory.Add(new StringContent("Notes"), "files[]", "daily-notes/references/guide.md");
        directory.Add(new StringContent("true"), "default");
        Assert.Equal("skill_1", (string?)(await Json(HttpMethod.Post, versions, directory))["skill_id"]);
        Assert.Equal("2", (string?)(await Json(HttpMethod.Get, version))["version"]);
        var page = await Json(HttpMethod.Get, versions + "?after=sv_1&limit=100&order=desc");
        Assert.True((bool)page["has_more"]!);
        Assert.Equal("sv_2", (string?)page["last_id"]);
        Assert.Equal("2", (string?)(await Json(HttpMethod.Post, skill, JsonContent.Create(new { default_version = "2" })))["default_version"]);
        foreach (var path in new[] { skill + "/content", version + "/content" })
        {
            using var response = await Send(HttpMethod.Get, path, binary: true);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/binary", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(archive, await response.Content.ReadAsByteArrayAsync());
        }
        Assert.Equal("skill.version.deleted", (string?)(await Json(HttpMethod.Delete, version))["object"]);
        Assert.Equal("skill.deleted", (string?)(await Json(HttpMethod.Delete, skill))["object"]);

        Assert.Equal(11, host.Requests.Count);
        Assert.All(host.Requests, request =>
        {
            Assert.Equal("Bearer native-key", request.Headers["Authorization"]);
            Assert.Equal("proj_fixture", request.Headers["OpenAI-Project"]);
            Assert.Equal("org_fixture", request.Headers["OpenAI-Organization"]);
        });
        Assert.Equal("2", (string?)host.Requests.Single(x => x.Method == "POST" && x.Path == skill).Body!["default_version"]);
        var versionUpload = host.Requests.Single(x => x.Method == "POST" && x.Path == versions).RawBody!;
        Assert.Contains("daily-notes/SKILL.md", versionUpload);
        Assert.Contains("daily-notes/references/guide.md", versionUpload);
        Assert.Contains("name=\"files[]\"", versionUpload);
        Assert.Contains("true", versionUpload);
    }

    [Fact]
    public async Task Accepts_documented_json_uploads_and_keeps_qualified_ids_on_the_canonical_paths()
    {
        await using var host = await FixtureHost.StartAsync(request => (request.Method, request.Path) switch
        {
            ("POST", "/v1/skills") => FixtureHost.Json(Skill),
            ("POST", "/v1/skills/skill_1/versions") => FixtureHost.Json(Version),
            ("DELETE", "/v1/skills/skill_1") => FixtureHost.Json("""{"id":"skill_1","deleted":true,"object":"skill.deleted"}"""),
            _ => throw new InvalidOperationException(request.Path)
        });
        async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            request.Headers.Add("x-openai-key", "skill-key");
            return await host.Client.SendAsync(request);
        }
        using var invalid = await Send(HttpMethod.Post, "/v1/skills/openai%2Fskill_1/versions", new { files = new[] { 1, 2 } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(host.Requests);
        using var created = await Send(HttpMethod.Post, "/v1/skills", new { files = "fixture-zip" });
        Assert.Equal("openai/skill_1", (string?)(await created.Content.ReadFromJsonAsync<JsonNode>())!["id"]);
        using var version = await Send(HttpMethod.Post, "/v1/skills/openai%2Fskill_1/versions", new { files = new[] { "fixture-1", "fixture-2" }, @default = false });
        Assert.Equal("openai/skill_1", (string?)(await version.Content.ReadFromJsonAsync<JsonNode>())!["skill_id"]);
        using var removed = await Send(HttpMethod.Delete, "/v1/skills/openai%2Fskill_1");
        Assert.Equal("openai/skill_1", (string?)(await removed.Content.ReadFromJsonAsync<JsonNode>())!["id"]);
        var sent = host.Requests.ToArray();
        Assert.Equal("fixture-zip", (string?)sent[0].Body!["files"]);
        Assert.Equal(2, sent[1].Body!["files"]!.AsArray().Count);
        Assert.False((bool)sent[1].Body!["default"]!);
    }

    private sealed class CallerAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            => Task.FromResult(Request.Headers.Authorization == "Bearer fixture-caller"
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, "fixture-caller")], Scheme.Name)), Scheme.Name))
                : AuthenticateResult.NoResult());
    }

    private static byte[] Zip(string? extra = null)
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("daily-notes/SKILL.md").Open()))
                writer.Write("---\nname: daily-notes\ndescription: Summarize meeting notes.\n---\n\n# Notes\n");
            if (extra is not null) zip.CreateEntry(extra);
        }
        return data.ToArray();
    }
}
