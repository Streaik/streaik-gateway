using System.Text.Json;

namespace Streaik.Gateway.Tests;

internal static class OpenCodeFixture
{
    internal static string Path(string route, bool go = false) => (go ? "/inference/go" : "/inference") +
        (route == "/v1/messages" ? "/anthropic" : "/openai") + route;

    internal static HttpResponseMessage Models(bool go, params (string Id, string Type, string Api, string Base, string[]? Also)[] models)
    {
        var root = "https://opencode.ai" + (go ? "/inference/go/" : "/inference/");
        return FixtureHost.Json(JsonSerializer.Serialize(new
        {
            @object = "list",
            data = models.Select(model => new
            {
                id = model.Id, @object = "model", owned_by = "opencode", type = model.Type, name = model.Id,
                recommended_api = model.Api,
                api = new[] { model.Api }.Concat(model.Also ?? []).ToDictionary(api => api, api => new
                {
                    base_url = root + (api == model.Api ? model.Base : api == "messages" ? "anthropic/v1" : "openai/v1")
                }),
                limit = new { context = 64000, output = 4096 },
                capabilities = new { tools = new { supported = model.Type == "chat" } },
                modalities = new { input = new[] { "text" }, output = new[] { "text" } },
                cost = new { text = new { input = new { price = 2m, cache = new { read = 0.1m } }, output = new { price = 10m } } }
            })
        }));
    }

    internal static HttpResponseMessage TextModels(bool go) => Models(go,
        ("gpt-fixture", "chat", "responses", "openai/v1", ["chat-completions"]),
        ("claude-fixture", "chat", "messages", "anthropic/v1", ["responses"]),
        ("qwen-fixture", "chat", "messages", "anthropic/v1", null),
        ("deepseek-fixture", "chat", "chat-completions", "openai/v1", null),
        ("glm-fixture", "chat", "chat-completions", "openai/v1", null),
        ("demo", "chat", "chat-completions", "openai/v1", ["responses", "messages"]),
        ("decision-fixture", "decision", "systemone", "systemone/v1", null));
}
