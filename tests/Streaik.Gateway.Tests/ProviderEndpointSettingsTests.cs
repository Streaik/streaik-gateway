using System.Net;
using Streaik.Providers;
using Streaik.Providers.Speechmatics;

namespace Streaik.Gateway.Tests;

public sealed class ProviderEndpointSettingsTests
{
    private const string ConfiguredAccount = "0123456789abcdef0123456789abcdef";
    private const string RequestAccount = "abcdef0123456789abcdef0123456789";
    private const string Chat = "/v1/chat/completions";
    private const string Body = """{"model":"cloudflare/@cf/example/chat","messages":[{"role":"user","content":"hello"}]}""";
    private static readonly (string, string) Key = ("X-Cloudflare-Key", "byok-fixture");

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("not-an-account-id")]
    public async Task Required_settings_never_fall_back_to_host_configuration(string? setting)
    {
        await using var host = await Start();
        using var rejected = await host.PostAsync(Chat, Body, setting is null ? [Key] : [Key, ("X-Cloudflare-AccountId", setting)]);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("AccountId", await rejected.Content.ReadAsStringAsync());
        using var discovery = await host.GetAsync("/v1/models", Key);
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task Duplicate_settings_are_rejected_and_parallel_requests_keep_their_own_account()
    {
        await using var host = await Start();
        using var duplicate = await host.PostAsync(Chat, Body, Key, ("X-Cloudflare-AccountId", RequestAccount), ("x-cloudflare-accountid", ConfiguredAccount));
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Empty(host.Requests);

        var responses = await Task.WhenAll(
            host.PostAsync(Chat, Body, Key, ("x-cloudflare-accountid", RequestAccount), ("X-Cloudflare-Trace", "native")),
            host.PostAsync(Chat, Body, ("Authorization", "Bearer bearer-fixture"), ("X-Cloudflare-AccountId", ConfiguredAccount)));
        foreach (var response in responses) { using (response) response.EnsureSuccessStatusCode(); }
        var requests = host.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        var named = Assert.Single(requests, r => r.Headers["Authorization"] == "Bearer byok-fixture");
        Assert.Contains($"/accounts/{RequestAccount}/", named.Path);
        Assert.Equal("native", named.Headers["X-Cloudflare-Trace"]);
        Assert.Contains($"/accounts/{ConfiguredAccount}/", Assert.Single(requests, r => r.Headers["Authorization"] == "Bearer bearer-fixture").Path);
        Assert.All(requests, r => Assert.False(r.Headers.ContainsKey("X-Cloudflare-AccountId")));

        using var discovery = await host.GetAsync("/v1/models", Key, ("X-Cloudflare-AccountId", RequestAccount));
        discovery.EnsureSuccessStatusCode();
        Assert.Contains($"/accounts/{RequestAccount}/", host.Requests.Last().Path);
    }

    [Fact]
    public async Task Managed_host_ignores_request_settings_and_uses_configured_account()
    {
        await using var host = await Start(headerAuth: false);
        using var response = await host.PostAsync(Chat, Body, ("X-Cloudflare-AccountId", RequestAccount), Key);
        response.EnsureSuccessStatusCode();
        var upstream = Assert.Single(host.Requests);
        Assert.Contains($"/accounts/{ConfiguredAccount}/", upstream.Path);
        Assert.Equal("Bearer managed-fixture", upstream.Headers["Authorization"]);
        Assert.False(upstream.Headers.ContainsKey("X-Cloudflare-AccountId"));
    }

    [Fact]
    public async Task BytePlus_Europe_routes_to_documented_origin()
    {
        await using var host = await FixtureHost.StartAsync(r => FixtureHost.Reply(r with { Path = "/v1/chat/completions" }), configure: services => services.AddBytePlus(),
            additionalHttpClients: ["byteplus"], fixtureProviderSettings: false);
        using var response = await host.PostAsync(Chat, Body.Replace("cloudflare/@cf/example/chat", "byteplus/doubao-test"),
            ("X-BytePlus-Key", "byok-fixture"), ("X-BytePlus-Region", "eu-west"));
        response.EnsureSuccessStatusCode();
        var upstream = Assert.Single(host.Requests, r => r.Path.EndsWith("chat/completions", StringComparison.Ordinal));
        Assert.Equal("ark.eu-west.bytepluses.com", upstream.Host);
        Assert.False(upstream.Headers.ContainsKey("X-BytePlus-Region"));
    }

    [Fact]
    public async Task Speechmatics_batch_uses_caller_region_for_job_creation()
    {
        await using var host = await FixtureHost.StartAsync(_ => FixtureHost.Json("{}", HttpStatusCode.BadRequest),
            configure: services => services.AddSpeechmatics(), additionalHttpClients: ["speechmatics"], fixtureProviderSettings: false);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("speechmatics/enhanced"), "model");
        var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new("audio/wav");
        form.Add(audio, "file", "audio.wav");
        using var response = await host.PostFormAsync("/v1/audio/transcriptions", form,
            ("X-Speechmatics-Key", "byok-fixture"), ("X-Speechmatics-Region", "au1"));
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(("au1.asr.api.speechmatics.com", "/v2/jobs"), (upstream.Host, upstream.Path));
        Assert.False(upstream.Headers.ContainsKey("X-Speechmatics-Region"));
    }

    private static Task<FixtureHost> Start(bool headerAuth = true) => FixtureHost.StartAsync(
        r => FixtureHost.Reply(r with { Path = r.Path.EndsWith("/models", StringComparison.Ordinal) ? "/v1/models" : "/v1/chat/completions" }),
        configure: services => services.AddCloudflare(), configureHost: builder =>
        {
            builder.Configuration["Providers:cloudflare:AccountId"] = ConfiguredAccount;
            builder.Configuration["Providers:cloudflare:ApiKey"] = "managed-fixture";
        }, additionalHttpClients: ["cloudflare"], fixtureProviderSettings: false, headerAuth: headerAuth);
}
