using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private static readonly Uri FishRealtimeUpstream = new("wss://api.fish.audio/v1/realtime?model=realtime-1-mini");

    private static void MapFishRealtimeSocket(IEndpointRouteBuilder endpoints)
    {
        var pipeline = endpoints.CreateApplicationBuilder();
        pipeline.UseWebSockets();
        pipeline.Run(FishRealtimeSocketAsync);
        // Browsers cannot send the Gateway's authorization header on a WebSocket upgrade.
        // The upgrade uses Fish's single-use authorization rather than Gateway account credentials.
        endpoints.MapGet("/api/realtime/socket/fishaudio/realtime-1-mini", pipeline.Build()).AllowAnonymous().ExcludeFromDescription();
    }

    private static async Task FishRealtimeSocketAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        // The caller must already have obtained a single-use Fish token through the authenticated mint route.
        // This route never reads Gateway credentials and has one fixed upstream target.
        var protocols = context.WebSockets.WebSocketRequestedProtocols;
        if (!context.WebSockets.IsWebSocketRequest || protocols.Count != 2 || protocols[0] != "bearer" ||
            protocols[1] is not { Length: > 8 and <= 4096 } secret || !secret.StartsWith("ek-fish-", StringComparison.Ordinal) ||
            !secret.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var upstream = new ClientWebSocket();
        upstream.Options.SetRequestHeader("Authorization", "Bearer " + secret);
        if (context.Request.Headers.Origin is { Count: > 0 } origins)
            upstream.Options.SetRequestHeader("Origin", origins.ToString());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        lifetime.CancelAfter(TimeSpan.FromHours(4));
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        connect.CancelAfter(TimeSpan.FromSeconds(15));
        try { await upstream.ConnectAsync(FishRealtimeUpstream, connect.Token); }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or HttpRequestException)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        using var browser = await context.WebSockets.AcceptWebSocketAsync("bearer");
        var inbound = PumpAsync(browser, upstream, lifetime.Token);
        var outbound = PumpAsync(upstream, browser, lifetime.Token);
        await Task.WhenAny(inbound, outbound);
        await lifetime.CancelAsync();
        await Task.WhenAll(inbound, outbound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private static async Task PumpAsync(WebSocket from, WebSocket to, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        int messageBytes = 0;
        while (true)
        {
            var frame = await from.ReceiveAsync(buffer.AsMemory(), cancellationToken);
            if (frame.MessageType == WebSocketMessageType.Close)
            {
                if (to.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await to.CloseOutputAsync(from.CloseStatus is { } code && (int)code != 1005 ? code : WebSocketCloseStatus.NormalClosure, null, cancellationToken);
                return;
            }
            messageBytes += frame.Count;
            if (frame.MessageType != WebSocketMessageType.Text || messageBytes > 240 * 1024)
            {
                await to.CloseOutputAsync(WebSocketCloseStatus.InvalidPayloadData, null, cancellationToken);
                return;
            }
            await to.SendAsync(buffer.AsMemory(0, frame.Count), WebSocketMessageType.Text, frame.EndOfMessage, cancellationToken);
            if (frame.EndOfMessage) messageBytes = 0;
        }
    }
}
