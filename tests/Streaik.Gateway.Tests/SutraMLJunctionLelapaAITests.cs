using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Providers.LelapaAI;
using Streaik.Providers.MLJunction;
using Streaik.Providers.Sutra;

namespace Streaik.Gateway.Tests;

public sealed class SutraMLJunctionLelapaAITests
{
    private const string Chat = "/v1/chat/completions", Responses = "/v1/responses", Messages = "/v1/messages", Vercel = "/api/chat";
    private const string Native = """{"future_native":{"values":[null,false,7]},"model":"spoofed","stream":false,"authorization":"spoofed"}""";
    private const string Transcript = """
        {"transcription_text":"sawubona","language_code":"zul","audio_length_seconds":1.25,
         "diarisation_result":{"timeline":[{"text":"sawubona","start_time":0.1,"end_time":1.2,"speaker":"S1"}]},
         "warnings":{"music":true},"future_native":[null,7],"api_key":"fixture-key"}
        """;

    [Fact]
    public async Task Catalog_combines_static_and_dynamic_models_without_ambiguous_ids()
    {
        await using var host = await Start(request => FixtureHost.Json("""
            {"data":[{"id":"vendor/model","owned_by":"vendor","display_name":"A Model","description":"Native description","context_length":32000}]}
            """));
        using var response = await host.GetAsync("/v1/models", Key("sutra"), Key("mljunction"), Key("lelapaai"));
        var data = JsonNode.Parse(await GatewayTests.Success(response))!["data"]!.AsArray().ToDictionary(row => (string)row!["id"]!);
        Assert.Equal("language", (string?)data["sutra/sutra-v2"]!["type"]);
        Assert.Contains("sutra/sutra-r0", data.Keys);
        Assert.Equal("language", (string?)data["mljunction/vendor/model"]!["type"]);
        Assert.Equal("A Model", (string?)data["mljunction/vendor/model"]!["name"]);
        Assert.Equal(32000, (int?)data["mljunction/vendor/model"]!["context_window"]);
        Assert.Equal("transcription", (string?)data["lelapaai/vulavula-transcribe"]!["type"]);
        Assert.Equal("language", (string?)data["lelapaai/vulavula"]!["type"]);
        Assert.Contains("lelapaai/vulavula/eng_Latn/zul_Latn", data.Keys);
        Assert.Equal(90, data.Keys.Count(id => id.StartsWith("lelapaai/vulavula/", StringComparison.Ordinal)));
        var upstream = Assert.Single(host.Requests);
        Assert.Equal(("api.mljunction.com", "/v1/models", "GET"), (upstream.Host, upstream.Path, upstream.Method));
    }

    [Theory]
    [InlineData(Chat, false)] [InlineData(Chat, true)]
    [InlineData(Responses, false)] [InlineData(Responses, true)]
    [InlineData(Messages, false)] [InlineData(Messages, true)]
    [InlineData(Vercel, true)]
    public async Task Sutra_bridges_every_chat_surface_to_its_v2_endpoint(string route, bool stream)
    {
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = Chat }));
        var request = GatewayTests.Request(route, "sutra/sutra-v2", stream);
        var native = JsonNode.Parse(Native);
        if (route == Vercel) request["providerMetadata"] = new JsonObject { ["sutra"] = native };
        else request["sutra"] = native;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key("sutra"));
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        Assert.Contains("future_response", body);
        AssertChatRequest(Assert.Single(host.Requests), "api.two.ai", "/v2/chat/completions", "sutra-v2", stream);
    }

    [Theory]
    [InlineData(Chat, "/openai/v1/chat/completions", false)] [InlineData(Chat, "/openai/v1/chat/completions", true)]
    [InlineData(Responses, Responses, false)] [InlineData(Responses, Responses, true)]
    [InlineData(Messages, "/anthropic/v1/messages", false)] [InlineData(Messages, "/anthropic/v1/messages", true)]
    [InlineData(Vercel, Responses, true)]
    public async Task MLJunction_keeps_native_paths_and_vendor_extensions(string route, string path, bool stream)
    {
        var protocol = route == Vercel ? Responses : route;
        await using var host = await Start(request => FixtureHost.Reply(request with { Path = protocol }));
        var request = GatewayTests.Request(route, "mljunction/vendor/model", stream);
        var native = JsonNode.Parse(Native);
        if (route == Vercel) request["providerMetadata"] = new JsonObject { ["mljunction"] = native };
        else request["mljunction"] = native;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key("mljunction"));
        var body = await GatewayTests.Success(response);
        Assert.Contains("hello", body);
        Assert.Contains(protocol == Messages && stream ? "future_content" : "future_response", body);
        var sent = Assert.Single(host.Requests);
        AssertChatRequest(sent, "api.mljunction.com", path, "vendor/model", stream);
        if (route == Messages) Assert.Equal("2023-06-01", sent.Headers["anthropic-version"]);
    }

    [Theory]
    [InlineData(Chat, false)] [InlineData(Responses, true)] [InlineData(Messages, false)] [InlineData(Vercel, true)]
    public async Task Lelapa_translation_preserves_model_language_pairs_and_raw_native_results(string route, bool stream)
    {
        await using var host = await Start(_ => FixtureHost.Json("""{"translation":[{"translated_text":"sawubona"}],"future_native":[null,7]}"""));
        var request = GatewayTests.Request(route, "lelapaai/vulavula/eng_Latn/zul_Latn", stream);
        var native = JsonNode.Parse("""{"input_text":"spoofed","source_lang":"xho_Latn","target_lang":"sot_Latn","future_option":[null,true]}""");
        if (route == Vercel) request["providerMetadata"] = new JsonObject { ["lelapaai"] = native };
        else request["lelapaai"] = native;
        using var response = await host.PostAsync(route, request.ToJsonString(), Key("lelapaai"));
        var body = await GatewayTests.Success(response);
        Assert.Contains("sawubona", body);
        Assert.Contains("future_native", body);
        var sent = Assert.Single(host.Requests);
        Assert.Equal(("api.lelapa.ai", "/v1/translate/process"), (sent.Host, sent.Path));
        Assert.Equal("fixture-key", sent.Headers["X-CLIENT-TOKEN"]);
        Assert.Equal("eng_Latn", (string?)sent.Body!["source_lang"]);
        Assert.Equal("zul_Latn", (string?)sent.Body["target_lang"]);
        Assert.NotEqual("spoofed", (string?)sent.Body["input_text"]);
        Assert.True((bool?)sent.Body["future_option"]?[1]);
    }

    [Fact]
    public async Task Lelapa_clean_model_accepts_languages_and_preserves_each_native_translation()
    {
        await using var host = await Start(request => FixtureHost.Json(new JsonObject
        {
            ["translation"] = new JsonArray(new JsonObject { ["translated_text"] = request.Body!["input_text"]!.DeepClone() }),
            ["receipt"] = request.Body["input_text"]!.DeepClone()
        }.ToJsonString()));
        using var response = await host.PostAsync(Chat, """
            {"model":"lelapaai/vulavula","messages":[{"role":"user","content":"first"},{"role":"assistant","content":"ignored"},
             {"role":"user","content":"second"}],"providerOptions":{"lelapaai":{"source_lang":"zul_Latn","target_lang":"eng_Latn"}}}
            """, Key("lelapaai"));
        var body = JsonNode.Parse(await GatewayTests.Success(response))!;
        Assert.Equal("first\nsecond", (string?)body["choices"]![0]!["message"]!["content"]);
        Assert.Equal(new[] { "first", "second" }, body["providerMetadata"]!["lelapaai"]!["responses"]!.AsArray().Select(item => (string)item!["receipt"]!));
    }

    [Theory]
    [InlineData("/api/transcriptions")]
    [InlineData(Vercel)]
    [InlineData("/v1/audio/transcriptions")]
    public async Task Lelapa_transcription_preserves_native_options_and_maps_diarisation(string route)
    {
        await using var host = await Start(_ => FixtureHost.Json(Transcript));
        using var form = new MultipartFormDataContent();
        using var audio = new ByteArrayContent([1, 2, 3]);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "audio.wav");
        form.Add(new StringContent("lelapaai/vulavula-transcribe"), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        const string options = """{"lelapaai":{"lang_code":"zul","diarize":true,"detect_music":false,"custom":"a&b","file":"spoof","X-CLIENT-TOKEN":"spoof"}}""";
        form.Add(new StringContent(options), "providerOptions");
        using var response = route switch
        {
            Vercel => await host.PostAsync(route, $$"""
                {"model":"lelapaai/vulavula-transcribe","messages":[{"id":"m","role":"user","parts":[
                  {"type":"file","mediaType":"audio/wav","url":"data:audio/wav;base64,AQID"}]}],"providerMetadata":{{options}}}
                """, Key("lelapaai")),
            "/api/transcriptions" => await host.PostAsync(route, $$"""
                {"model":"lelapaai/vulavula","audio":"AQID","mediaType":"audio/wav","providerOptions":{{options}}}
                """, Key("lelapaai")),
            _ => await host.PostFormAsync(route, form, Key("lelapaai"))
        };
        var body = await GatewayTests.Success(response);
        Assert.Contains("sawubona", body);
        Assert.DoesNotContain("fixture-key", body);
        if (route != "/v1/audio/transcriptions") Assert.Contains("future_native", body);
        if (route == "/api/transcriptions")
        {
            var json = JsonNode.Parse(body)!;
            Assert.Equal(1.25, (double?)json["durationInSeconds"]);
            Assert.Equal(0.1, (double?)json["segments"]![0]!["startSecond"]);
            Assert.Equal("S1", (string?)json["providerMetadata"]!["lelapaai"]!["diarisation_result"]!["timeline"]![0]!["speaker"]);
        }
        var sent = Assert.Single(host.Requests);
        Assert.Equal("api.lelapa.ai", sent.Host);
        Assert.StartsWith("/v1/transcribe/sync?", sent.Path);
        Assert.Equal("fixture-key", sent.Headers["X-CLIENT-TOKEN"]);
        Assert.Contains("Content-Type: audio/wav", sent.RawBody);
        var query = QueryHelpers.ParseQuery(sent.Path[sent.Path.IndexOf('?')..]);
        Assert.Equal("zul", query["lang_code"].ToString());
        Assert.Equal("1", query["diarise"].ToString());
        Assert.Equal("0", query["detect_music"].ToString());
        Assert.Equal("a&b", query["custom"].ToString());
        Assert.False(query.ContainsKey("file"));
        Assert.False(query.ContainsKey("X-CLIENT-TOKEN"));
    }

    private static void AssertChatRequest(FixtureHost.UpstreamRequest sent, string host, string path, string model, bool stream)
    {
        Assert.Equal((host, path), (sent.Host, sent.Path));
        Assert.Equal("Bearer fixture-key", sent.Headers["Authorization"]);
        Assert.Equal(model, (string?)sent.Body!["model"]);
        Assert.Equal(stream, (bool?)sent.Body["stream"] ?? false);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"values":[null,false,7]}"""), sent.Body["future_native"]));
        Assert.Null(sent.Body["authorization"]);
    }

    private static (string, string) Key(string id) => ($"X-{id}-Key", "fixture-key");

    private static Task<FixtureHost> Start(Func<FixtureHost.UpstreamRequest, HttpResponseMessage> reply)
        => FixtureHost.StartAsync(reply, services => services.AddSutra().AddMLJunction().AddLelapaAI(),
            additionalHttpClients: ["sutra", "mljunction", "lelapaai"]);
}
