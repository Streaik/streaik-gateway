using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Vercel.Models;

namespace Streaik.Gateway.Tests;

public sealed class VideoFileJsonTests
{
    [Theory]
    [InlineData("audio/mpeg")]
    [InlineData(null)]
    public void VideoUrlReferencesRoundTripWithOptionalMediaType(string? mediaType)
    {
        const string url = "https://example.test/asset?signature=fixture";
        var input = new JsonObject
        {
            ["type"] = "url",
            ["url"] = url,
            ["providerOptions"] = new JsonObject { ["storkai"] = new JsonObject { ["trace"] = "fixture" } }
        };
        if (mediaType is not null)
            input["mediaType"] = mediaType;

        var file = Assert.IsType<VideoFileUrl>(input.Deserialize<VideoFile>());
        Assert.Equal(url, file.Url);
        Assert.Equal(mediaType, file.MediaType);
        var output = JsonSerializer.SerializeToNode<VideoFile>(file);
        Assert.True(JsonNode.DeepEquals(input, output));
    }
}
