using System.Net;
using System.Text.Json;
using Streaik.Vercel.Models;

namespace Streaik.Gateway.Tests;

public sealed class DecisionStateContractTests
{
    [Fact]
    public void State_round_trips_ordered_V4_parts_and_every_JSON_value_kind()
    {
        const string wire = """
            {"model":"echo/echo-decision","state":[
              {"text":"Evidence","type":"text","providerOptions":{"fixture":{"hint":true}}},
              {"type":"json","value":null}, {"type":"json","value":false}, {"type":"json","value":true},
              {"type":"json","value":3.25}, {"type":"json","value":"value"},
              {"type":"json","value":[null,1]}, {"type":"json","value":{"type":"file","data":null}},
              {"type":"file","mediaType":"image/png","filename":"image.png","data":{"type":"data","data":"AQID"}},
              {"type":"file","mediaType":"image/png","data":{"type":"url","url":"https://example.test/image.png","originalUrl":"https://example.test/image.png"}},
              {"type":"file","mediaType":"application/pdf","data":{"type":"reference","reference":{"fixture":"file-1"}}},
              {"type":"file","mediaType":"text/plain","data":{"text":"inline file","type":"text"},"providerOptions":{"fixture":{"hint":true}}}
            ],"questions":{"check":{"type":"boolean","criteria":{"true":"match"}}},"reasoning":"xhigh"}
            """;
        var request = JsonSerializer.Deserialize<DecisionRequest>(wire, JsonSerializerOptions.Web)!;
        Assert.Equal("Evidence", Assert.IsType<DecisionTextPart>(request.State[0]).Text);
        Assert.Equal(new[] { JsonValueKind.Null, JsonValueKind.False, JsonValueKind.True, JsonValueKind.Number, JsonValueKind.String,
            JsonValueKind.Array, JsonValueKind.Object }, request.State.OfType<DecisionJsonPart>().Select(part => part.Value.ValueKind));
        Assert.Collection(request.State.OfType<DecisionFilePart>(),
            file => Assert.Equal("AQID", Assert.IsType<DecisionFileBytes>(file.Data).Data),
            file => Assert.Equal("https://example.test/image.png", Assert.IsType<DecisionFileUrl>(file.Data).OriginalUrl),
            file => Assert.Equal("file-1", Assert.IsType<DecisionFileReference>(file.Data).Reference["fixture"]),
            file => Assert.Equal("inline file", Assert.IsType<DecisionFileText>(file.Data).Text));
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(wire), JsonSerializer.SerializeToElement(request, JsonSerializerOptions.Web)));
    }

    [Theory]
    [InlineData("""{"state":"legacy"}""")]
    [InlineData("""{"state":{"evidence":"legacy"}}""")]
    [InlineData("""{"state":[{"role":"user","content":"legacy"}]}""")]
    [InlineData("""{"state":[{"type":"text","text":"valid"}],"stateFormat":"sdk"}""")]
    [InlineData("""{"stateParts":[{"type":"text","text":"valid"}]}""")]
    [InlineData("""{"state":null}""")]
    [InlineData("""{"state":[null]}""")]
    [InlineData("""{"state":[{"type":"text","text":null}]}""")]
    [InlineData("""{"state":[{"type":"text","text":"valid","providerOptions":{"fixture":[]}}]}""")]
    [InlineData("""{"state":[{"type":"json"}]}""")]
    [InlineData("""{"state":[{"type":"json","value":1,"providerOptions":{}}]}""")]
    [InlineData("""{"state":[{"type":"file","mediaType":"image/png","data":{"type":"data"}}]}""")]
    [InlineData("""{"state":[{"type":"file","mediaType":"image/png","data":{"type":"data","data":"not base64"}}]}""")]
    [InlineData("""{"state":[{"type":"file","mediaType":"image/png","data":{"type":"image","data":"AQID"}}]}""")]
    public async Task Gateway_rejects_non_V4_state_before_calling_provider(string state)
    {
        await using var host = await FixtureHost.StartAsync(_ => throw new InvalidOperationException("Invalid state reached the provider."), decisions: true);
        using var response = await host.PostAsync("/api/decisions", $$$$"""
            {"model":"openai/m",{{{{state[1..^1]}}}},"questions":{"check":{"type":"boolean","instructions":"Check it"}}}
            """, ("X-OpenAI-Key", "fixture"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Requests);
    }
}
