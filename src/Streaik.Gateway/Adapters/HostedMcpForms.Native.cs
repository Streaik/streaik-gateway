using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Tools;

namespace Streaik.Gateway;

internal static partial class HostedMcpForms
{
    internal static async Task WriteNativeAsync(HostedMcpFormPause pause)
    {
        var call = pause.Call;
        var wire = call.Context.Response;
        var model = call.Model;
        var stream = pause.Request.Stream;
        if (stream && !wire.HasStarted)
        {
            wire.ContentType = "text/event-stream";
            wire.Headers.CacheControl = "no-cache";
        }

        async Task Frame(object data, string? type = null)
        {
            var json = JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
            if (type is not null) await wire.WriteAsync($"event: {type}\n", call.Ct);
            await wire.WriteAsync($"data: {json}\n\n", call.Ct);
            await wire.Body.FlushAsync(call.Ct);
        }
        await McpFormWire.WriteNativeAsync(pause.Request.Protocol switch
        {
            Protocol.Chat => McpFormWire.Protocol.Chat, Protocol.Messages => McpFormWire.Protocol.Messages,
            _ => McpFormWire.Protocol.Responses
        }, model, stream, pause.Calls, data => wire.WriteAsJsonAsync(data, call.Ct), Frame,
            () => wire.WriteAsync("data: [DONE]\n\n", call.Ct));
    }
}
