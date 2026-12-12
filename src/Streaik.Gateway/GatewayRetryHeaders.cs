using System.Globalization;
using Microsoft.AspNetCore.Http;
using Streaik.Providers;

namespace Streaik.Gateway;

public static class GatewayRetryHeaders
{
    public const string ShouldRetry = "x-should-retry";
    public const string After = "Retry-After";
    public const string AfterMilliseconds = "retry-after-ms";
    public const string Checkpoint = "streaik-retry-token";

    internal static void Write(HttpResponse response, UpstreamRetryHint retry, string? checkpoint)
    {
        response.Headers[ShouldRetry] = retry.ShouldRetry ? "true" : "false";
        if (!retry.ShouldRetry) return;
        if (retry.DelayMilliseconds is { } milliseconds)
        {
            response.Headers[AfterMilliseconds] = milliseconds.ToString(CultureInfo.InvariantCulture);
            response.Headers[After] = (milliseconds / 1000 + (milliseconds % 1000 == 0 ? 0 : 1)).ToString(CultureInfo.InvariantCulture);
        }
        if (checkpoint is not null)
        {
            response.Headers[Checkpoint] = checkpoint;
            response.Headers.CacheControl = "no-store";
        }
    }
}

internal sealed class GatewayRetryException(UpstreamHttpException error, UpstreamRetryHint retry, string? checkpoint = null, string? diagnostic = null)
    : HttpRequestException(error.Message, error, error.StatusCode)
{
    internal UpstreamRetryHint Retry { get; } = retry;
    internal string? Checkpoint { get; } = checkpoint;
    internal string Diagnostic { get; } = diagnostic ?? error.Diagnostic;
}
