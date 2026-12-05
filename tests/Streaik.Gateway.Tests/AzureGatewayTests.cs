using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Streaik.Gateway.AzureAuth;
using Streaik.Providers;
using Streaik.Providers.Azure;

namespace Streaik.Gateway.Tests;

public sealed class AzureGatewayTests
{
    private const string Skills = "/v1/skills";
    private const string Scheme = "azure-caller-fixture";
    private const string UploadTargets = "/api/skills/upload-targets";
    private static readonly (string Name, string Value) Alice = ("Authorization", "Bearer alice");
    private static readonly (string Name, string Value) Bob = ("Authorization", "Bearer bob");
    private static readonly (string Name, string Value) Destination = ("X-Streaik-Provider", "azure");

    [Fact]
    public async Task Configured_shared_library_supports_two_members_and_the_full_skill_lifecycle_without_media_keys()
    {
        var storage = new MemorySkillStore();
        await using var host = await FixtureHost.StartAsync(request => request.Path == Skills
            ? FixtureHost.Json("""{"data":[],"has_more":false}""") : FixtureHost.Reply(request), configureHost: builder =>
        {
            Auth(builder);
            builder.Configuration["Providers:openai:ApiKey"] = "host-inference-key";
            builder.Services.AddAzure(null, null, storage).AddStreaikPublicHostedTools();
        }, authorization: Scheme);

        using var rejected = await host.PostFormAsync(Skills, ZipUpload("v1"), Destination, ("X-Azure-Key", "not-a-caller"));
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Empty(storage.Keys);

        using var create = await host.PostFormAsync(Skills, ZipUpload("v1"), Alice, Destination);
        var created = await Read(create);
        var id = (string)created["id"]!;
        var path = $"{Skills}/{Uri.EscapeDataString(id)}";
        Assert.StartsWith("azure/skill_", id);
        Assert.Equal("1", (string?)created["default_version"]);
        Assert.Equal("v1", (string?)created["description"]);
        using var list = await host.GetAsync(Skills, Bob);
        Assert.Equal(id, (string?)Assert.Single((await Read(list))["data"]!.AsArray())!["id"]);
        using var get = await host.GetAsync(path, Bob);
        Assert.Equal("fixture", (string?)(await Read(get))["name"]);

        using var noDefault = await host.PostFormAsync(path + "/versions", DirectoryUpload("v2"), Bob);
        Assert.Equal("2", (string?)(await Read(noDefault))["version"]);
        using var firstPage = await host.GetAsync(path + "/versions?limit=1&order=asc", Alice);
        var page = await Read(firstPage);
        Assert.True((bool)page["has_more"]!);
        using var secondPage = await host.GetAsync(path + "/versions?limit=1&order=asc&after=" + Uri.EscapeDataString((string)page["last_id"]!), Alice);
        Assert.Equal("2", (string?)Assert.Single((await Read(secondPage))["data"]!.AsArray())!["version"]);
        Assert.Contains("v1", await Download(host, path + "/content"));
        Assert.Contains("v2", await Download(host, path + "/versions/latest/content"));
        Assert.Contains("v1", await Download(host, Skills + "/" + id + "/versions/1/content"));

        using var update = await host.PostAsync(path, """{"default_version":"2"}""", Bob);
        Assert.Equal("2", (string?)(await Read(update))["default_version"]);
        using var version = await host.GetAsync(path + "/versions/default", Alice);
        Assert.Equal(id, (string?)(await Read(version))["skill_id"]);
        Assert.Contains("v2", await Download(host, path + "/content"));

        using var reference = await host.PostAsync("/v1/responses", $$"""
            {"model":"openai/test","input":"hello","tools":[{"name":"skills","type":"skills","skills":[
              {"type":"skill_reference","skill_id":"{{id}}"}]}]}
            """, Bob);
        await Read(reference);
        Assert.Contains("activate_skill", host.Requests.Last().Body!["tools"]!.ToJsonString());
        Assert.Equal("Bearer host-inference-key", host.Requests.Last().Headers["Authorization"]);

        using var v3 = await host.PostFormAsync(path + "/versions", DirectoryUpload("v3", setDefault: true), Alice);
        Assert.Equal("3", (string?)(await Read(v3))["version"]);
        Assert.Contains("v3", await Download(host, path + "/content"));
        using var protectedVersion = await Delete(host, path + "/versions/3", Bob);
        Assert.Equal(HttpStatusCode.Conflict, protectedVersion.StatusCode);
        using var deleteVersion = await Delete(host, path + "/versions/1", Bob);
        Assert.True((bool)(await Read(deleteVersion))["deleted"]!);
        using var missingVersion = await host.GetAsync(path + "/versions/1", Alice);
        Assert.Equal(HttpStatusCode.NotFound, missingVersion.StatusCode);
        using var delete = await Delete(host, path, Alice);
        Assert.Equal(id, (string?)(await Read(delete))["id"]);
        using var missing = await host.GetAsync(path, Bob);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Empty(storage.Keys);
    }

    [Fact]
    public async Task Conflicting_writes_cannot_publish_two_versions_with_the_same_number()
    {
        var storage = new MemorySkillStore();
        await using var host = await FixtureHost.StartAsync(configureHost: builder =>
        {
            Auth(builder);
            builder.Services.AddAzure(null, null, storage);
        }, authorization: Scheme);
        using var create = await host.PostFormAsync(Skills, ZipUpload("original"), Alice, Destination);
        var path = Skills + "/" + Uri.EscapeDataString((string)(await Read(create))["id"]!);
        storage.RaceNextIndexWrites();
        var operations = await Task.WhenAll(host.PostFormAsync(path + "/versions", DirectoryUpload("left", true), Alice),
            host.PostFormAsync(path + "/versions", DirectoryUpload("right", true), Bob));
        using var first = operations[0];
        using var second = operations[1];
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }, operations.Select(x => x.StatusCode).OrderBy(x => x));
        var winner = await Read(operations.Single(op => op.IsSuccessStatusCode));
        Assert.Equal("2", (string?)winner["version"]);
        Assert.Contains((string)winner["description"]!, await Download(host, path + "/content"));
        using var list = await host.GetAsync(path + "/versions", Bob);
        Assert.Equal(2, (await Read(list))["data"]!.AsArray().Count);
    }

    [Fact]
    public async Task Azure_archive_upload_rejects_bad_metadata_paths_and_expanded_payloads_before_storage()
    {
        var storage = new MemorySkillStore();
        await using var host = await FixtureHost.StartAsync(configureHost: builder => { Auth(builder); builder.Services.AddAzure(null, null, storage); },
            authorization: Scheme);
        using var badMetadata = await host.PostFormAsync(Skills, ZipUpload("invalid", manifest: "not a skill"), Alice, Destination);
        Assert.Equal(HttpStatusCode.BadRequest, badMetadata.StatusCode);
        using var unsafePath = await host.PostFormAsync(Skills, ZipUpload("invalid", extraPath: "fixture/../other.txt"), Alice, Destination);
        Assert.Equal(HttpStatusCode.BadRequest, unsafePath.StatusCode);
        using var oversized = await host.PostFormAsync(Skills, ZipUpload("invalid", extraPath: "fixture/big.txt", expanded: SkillArchiveLimits.MaxBytes), Alice, Destination);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        using var json = await host.PostAsync(Skills, """{"files":"https://example.test/skill.zip"}""", Alice, Destination);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, json.StatusCode);
        Assert.Empty(storage.Keys);
    }

    [Fact]
    public async Task Public_BYOK_host_does_not_expose_Azure_or_accept_an_Azure_key_for_shared_storage()
    {
        await using var standard = await FixtureHost.StartAsync();
        using var model = await standard.GetAsync("/v1/models");
        Assert.DoesNotContain("azure/", await model.Content.ReadAsStringAsync());
        var storage = new MemorySkillStore();
        // Even an accidental host registration must not turn a BYOK header into shared library access.
        await using var misconfigured = await FixtureHost.StartAsync(configure: services => services.AddAzure(null, null, storage));
        using var targets = await misconfigured.GetAsync(UploadTargets, ("X-Azure-Key", "decoy"));
        Assert.Equal(HttpStatusCode.Unauthorized, targets.StatusCode);
        using var keyOnly = await misconfigured.PostFormAsync(Skills, ZipUpload("not allowed"), ("X-Azure-Key", "decoy"));
        Assert.Equal(HttpStatusCode.Unauthorized, keyOnly.StatusCode);
        Assert.Empty(storage.Keys);
    }

    [Fact]
    public async Task Connection_string_storage_is_discoverable_for_signed_in_uploads_but_not_as_a_model()
    {
        await using var host = await FixtureHost.StartAsync(configureHost: builder =>
        {
            Auth(builder);
            builder.Configuration["AIServices:Azure:SkillsStorage:ConnectionString"] = "UseDevelopmentStorage=true";
            builder.Configuration["AIServices:Azure:SkillsStorage:ContainerName"] = "private-skills";
            AzureServices.Add(builder.Services, builder.Configuration.GetSection("AIServices:Azure"));
        }, authorization: Scheme);

        using var anonymous = await host.GetAsync(UploadTargets, ("X-Azure-Key", "not-a-caller"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var targets = await host.GetAsync(UploadTargets, Alice);
        Assert.Equal("azure", (string?)Assert.Single((await Read(targets))["providers"]!.AsArray()));
        Assert.True(targets.Headers.CacheControl?.NoStore == true);
        using var models = await host.GetAsync("/v1/models", Alice, ("X-OpenAI-Key", "not-a-server-key"));
        Assert.Empty((await Read(models))["data"]!.AsArray());
        Assert.Empty(host.Requests);
    }

    [Fact]
    public void AzureAuth_options_register_only_configured_sections_and_reject_secret_bearing_blob_urls()
    {
        using var disabled = Configure().BuildServiceProvider();
        Assert.DoesNotContain(disabled.GetServices<ProviderRegistration>(), x => x.Id == "azure");
        using var storageOnly = Configure(("SkillsStorage:ServiceUri", "https://account.blob.core.windows.net/"),
            ("SkillsStorage:ContainerName", "private-skills")).BuildServiceProvider();
        using var scope = storageOnly.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetKeyedService<ISkillReadProvider>("azure"));
        Assert.Null(scope.ServiceProvider.GetKeyedService<ISpeechProvider>("azure"));
        Assert.Null(scope.ServiceProvider.GetKeyedService<IChatCompletionsProvider>("azure"));
        Assert.Throws<InvalidOperationException>(() => Configure(("Speech:Region", "westeurope")));
        var missingContainer = Assert.Throws<InvalidOperationException>(() => Configure(("SkillsStorage:ConnectionString", "UseDevelopmentStorage=true")));
        Assert.Contains("ContainerName", missingContainer.Message);
        Assert.Throws<InvalidOperationException>(() => Configure(("SkillsStorage:ServiceUri", "https://account.blob.core.windows.net/?sig=decoy"),
            ("SkillsStorage:ContainerName", "private-skills")));
    }

    [Fact]
    public async Task Blob_adapter_uses_conditional_requests_for_index_writes_and_deletes()
    {
        using var handler = new BlobConditionsHandler();
        using var http = new HttpClient(handler);
        var client = new BlobContainerClient(new Uri("https://fixture.blob.core.windows.net/skills"), new BlobClientOptions
        {
            Transport = new HttpClientTransport(http)
        });
        var store = new AzureBlobSkillStore(client);
        const string key = "streaik-skills/v1/index/fixture.json";
        const string etag = "\"version-a\"";
        Assert.True(await store.TryWriteAsync(key, "{}"u8.ToArray(), null, default));
        Assert.False(await store.TryWriteAsync(key, "{}"u8.ToArray(), etag, default));
        Assert.True(await store.TryDeleteAsync(key, etag, default));
        Assert.Equal(new[]
        {
            ("PUT", "*", (string?)null), ("PUT", null, etag), ("DELETE", null, etag)
        }, handler.Conditions);
    }

    [Fact]
    public async Task Speech_transcription_and_translation_use_host_configuration_and_existing_protocols()
    {
        await using var host = await FixtureHost.StartAsync(request => request.Host switch
        {
            "westeurope.tts.speech.microsoft.com" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) },
            "westeurope.api.cognitive.microsoft.com" => FixtureHost.Json("""
                {"durationMilliseconds":1000,"combinedPhrases":[{"text":"hello"}],
                 "phrases":[{"text":"hello","locale":"en-US","offsetMilliseconds":200,"durationMilliseconds":500}]}
                """),
            "api.cognitive.microsofttranslator.com" when request.Method == "GET" => FixtureHost.Json("""{"translation":{"nl":{"name":"Dutch","nativeName":"Nederlands"}}}"""),
            "api.cognitive.microsofttranslator.com" when request.Path.EndsWith("to=xx", StringComparison.Ordinal) => FixtureHost.Json("""{"secret":"upstream-detail"}""", HttpStatusCode.BadRequest),
            "api.cognitive.microsofttranslator.com" => FixtureHost.Json("""[{"translations":[{"text":"hallo","to":"nl"}]}]"""),
            _ => FixtureHost.Reply(request)
        }, configureHost: builder =>
        {
            Auth(builder);
            var settings = builder.Configuration;
            settings["AIServices:Azure:Speech:Region"] = "westeurope";
            settings["AIServices:Azure:Speech:ApiKey"] = "speech-fixture-key";
            settings["AIServices:Azure:Translator:Region"] = "westeurope";
            settings["AIServices:Azure:Translator:ApiKey"] = "translation-fixture-key";
            AzureServices.Add(builder.Services, settings.GetSection("AIServices:Azure"));
        }, authorization: Scheme, additionalHttpClients: ["azure"]);

        using var models = await host.GetAsync("/v1/models", Alice);
        var listing = (await Read(models))["data"]!.AsArray().Select(x => (string?)x?["id"]).ToArray();
        Assert.Contains("azure/text-to-speech", listing);
        Assert.Contains("azure/speech-to-text", listing);
        Assert.Contains("azure/translate-to-nl", listing);
        using var speech = await host.PostAsync("/v1/audio/speech", """
            {"model":"azure/text-to-speech","input":"hello <world>","voice":"en-US-JennyNeural","response_format":"mp3","speed":1.25}
            """, Alice, ("X-Azure-Key", "not-an-upstream-key"));
        Assert.Equal(HttpStatusCode.OK, speech.StatusCode);
        Assert.Equal("audio/mpeg", speech.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 1, 2, 3 }, await speech.Content.ReadAsByteArrayAsync());
        var tts = host.Requests.Last();
        Assert.Equal("speech-fixture-key", tts.Headers["Ocp-Apim-Subscription-Key"]);
        Assert.False(tts.Headers.ContainsKey("Authorization"));
        Assert.Contains("hello &lt;world&gt;", tts.RawBody);
        Assert.Contains("rate=\"125%\"", tts.RawBody);

        using var vercelSpeech = await host.PostAsync("/api/speech", """
            {"model":"azure/text-to-speech","text":"bonjour","language":"fr-FR"}
            """, Alice);
        Assert.Equal("audio/wav", (string?)(await Read(vercelSpeech))["audio"]!["mediaType"]);
        Assert.Contains("xml:lang=\"fr-FR\"", host.Requests.Last().RawBody);

        using var transcriptionForm = new MultipartFormDataContent();
        using var wav = new ByteArrayContent("RIFFfixture"u8.ToArray());
        wav.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        transcriptionForm.Add(wav, "file", "clip.wav");
        transcriptionForm.Add(new StringContent("azure/speech-to-text"), "model");
        transcriptionForm.Add(new StringContent("en-US"), "language");
        transcriptionForm.Add(new StringContent("verbose_json"), "response_format");
        using var transcript = await host.PostFormAsync("/v1/audio/transcriptions", transcriptionForm, Bob);
        Assert.Equal("hello", (string?)(await Read(transcript))["text"]);
        Assert.Equal("/speechtotext/transcriptions:transcribe?api-version=2024-11-15", host.Requests.Last().Path);
        Assert.Contains("\"locales\":[\"en-US\"]", host.Requests.Last().RawBody);

        using var vercelTranscript = await host.PostAsync("/api/transcriptions", """
            {"model":"azure/speech-to-text","audio":"data:audio/wav;base64,UklGRmZpeHR1cmU="}
            """, Alice);
        var transcription = await Read(vercelTranscript);
        Assert.Equal("hello", (string?)transcription["text"]);
        Assert.Equal(0.7d, (double?)transcription["segments"]![0]!["endSecond"]);

        using var translated = await host.PostAsync("/v1/responses", """{"model":"azure/translate-to-nl","input":"hello"}""", Alice);
        Assert.Contains("hallo", (await Read(translated)).ToJsonString());
        Assert.Equal("translation-fixture-key", host.Requests.Last().Headers["Ocp-Apim-Subscription-Key"]);
        Assert.Equal("hello", (string?)host.Requests.Last().Body![0]!["text"]);
        using var messages = await host.PostAsync("/v1/messages", """
            {"model":"azure/translate-to-nl","messages":[{"role":"user","content":"hello"}],"max_tokens":100}
            """, Bob);
        Assert.Contains("hallo", (await Read(messages)).ToJsonString());
        using var streamed = await host.PostAsync("/v1/chat/completions", """
            {"model":"azure/translate-to-nl","stream":true,"messages":[{"role":"user","content":"hello"}]}
            """, Alice);
        var frames = await streamed.Content.ReadAsStringAsync();
        Assert.Contains("hallo", frames);
        Assert.Contains("[DONE]", frames);
        using var failed = await host.PostAsync("/v1/responses", """{"model":"azure/translate-to-xx","input":"hello"}""", Alice);
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.DoesNotContain("upstream-detail", await failed.Content.ReadAsStringAsync());
    }

    private static IServiceCollection Configure(params (string Key, string Value)[] values)
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(values.Select(v => KeyValuePair.Create<string, string?>("AIServices:Azure:" + v.Key, v.Value)));
        var services = new ServiceCollection().AddLogging();
        AzureServices.Add(services, config.GetSection("AIServices:Azure"));
        return services;
    }

    private static void Auth(WebApplicationBuilder builder)
    {
        builder.Services.AddAuthentication(Scheme).AddScheme<AuthenticationSchemeOptions, CallerAuth>(Scheme, null);
        builder.Services.AddAuthorizationBuilder().AddPolicy(Scheme, policy => policy.RequireAuthenticatedUser());
    }

    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }

    private static async Task<string> Download(FixtureHost host, string path)
    {
        using var response = await host.GetAsync(path, Bob);
        response.EnsureSuccessStatusCode();
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("fixture/SKILL.md")!.Open());
        return await reader.ReadToEndAsync();
    }

    private static async Task<HttpResponseMessage> Delete(FixtureHost host, string path, (string Name, string Value) caller)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, path);
        request.Headers.Add(caller.Name, caller.Value);
        return await host.Client.SendAsync(request);
    }

    private static string Manifest(string description) => $"---\nname: fixture\ndescription: {description}\n---\nUse the bundled resources.";

    private static MultipartFormDataContent DirectoryUpload(string description, bool? setDefault = null)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(Manifest(description))), "files[]", "fixture/SKILL.md");
        form.Add(new ByteArrayContent("resource"u8.ToArray()), "files[]", "fixture/docs/example.txt");
        if (setDefault is not null) form.Add(new StringContent(setDefault == true ? "true" : "false"), "default");
        return form;
    }

    private static MultipartFormDataContent ZipUpload(string description, string? manifest = null, string? extraPath = null, int expanded = 0)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var entry = zip.CreateEntry("fixture/SKILL.md").Open()) entry.Write(Encoding.UTF8.GetBytes(manifest ?? Manifest(description)));
            if (extraPath is not null)
            {
                using var extra = zip.CreateEntry(extraPath).Open();
                extra.Write(new byte[expanded]);
            }
        }
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(memory.ToArray()), "files", "skill.zip");
        return form;
    }

    private sealed class CallerAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var auth = Request.Headers.Authorization.ToString();
            if (auth is not ("Bearer alice" or "Bearer bob")) return Task.FromResult(AuthenticateResult.NoResult());
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, auth[7..])], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name)));
        }
    }

    private sealed class BlobConditionsHandler : HttpMessageHandler
    {
        public List<(string Method, string? IfNoneMatch, string? IfMatch)> Conditions { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Conditions.Add((request.Method.Method, ReadHeader("If-None-Match"), ReadHeader("If-Match")));
            var response = new HttpResponseMessage(Conditions.Count switch
            {
                1 => HttpStatusCode.Created, 2 => HttpStatusCode.PreconditionFailed, _ => HttpStatusCode.Accepted
            }) { Content = new ByteArrayContent([]) };
            response.Headers.TryAddWithoutValidation("ETag", "\"version-a\"");
            response.Headers.TryAddWithoutValidation("Last-Modified", "Tue, 01 Dec 2026 10:00:00 GMT");
            if (Conditions.Count == 2) response.Headers.TryAddWithoutValidation("x-ms-error-code", "ConditionNotMet");
            return Task.FromResult(response);

            string? ReadHeader(string name) => request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
        }
    }

    private sealed class MemorySkillStore : IAzureSkillStore
    {
        private readonly Dictionary<string, AzureSkillObject> blobs = new(StringComparer.Ordinal);
        private readonly object gate = new();
        private TaskCompletionSource? race;
        private int reached;
        private int sequence;
        public string[] Keys { get { lock (gate) return blobs.Keys.ToArray(); } }
        public void RaceNextIndexWrites() => race = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            foreach (var key in Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
            {
                ct.ThrowIfCancellationRequested();
                yield return key;
            }
        }

        public Task<AzureSkillObject?> ReadAsync(string key, int maxBytes, CancellationToken ct)
        {
            lock (gate) return Task.FromResult(blobs.GetValueOrDefault(key));
        }

        public async Task<bool> TryWriteAsync(string key, byte[] bytes, string? etag, CancellationToken ct)
        {
            if (etag is not null && race is { } barrier)
            {
                if (Interlocked.Increment(ref reached) == 2) barrier.SetResult();
                await barrier.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            lock (gate)
            {
                if (blobs.GetValueOrDefault(key)?.ETag != etag) return false;
                blobs[key] = new(bytes, (++sequence).ToString());
                return true;
            }
        }

        public Task<bool> TryDeleteAsync(string key, string? etag, CancellationToken ct)
        {
            lock (gate) return Task.FromResult(blobs.TryGetValue(key, out var item) && (etag is null || item.ETag == etag) && blobs.Remove(key));
        }
    }
}
