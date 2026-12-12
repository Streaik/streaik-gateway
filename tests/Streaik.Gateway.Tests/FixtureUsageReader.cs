using System.Text.Json;
using Streaik.Telemetry;

namespace Streaik.Gateway.Tests;

internal sealed class FixtureUsageReader : IUsageReader
{
    public Task<UsagePage<UsageUser>> ListUsersAsync(UsagePageRequest page, CancellationToken ct) =>
        Task.FromResult(new UsagePage<UsageUser>([new("fixture", "Team Chat (web)")], null));

    public Task<UsagePage<UsageEndpointInfo>> ListEndpointsAsync(UsagePageRequest page, CancellationToken ct) =>
        Task.FromResult(new UsagePage<UsageEndpointInfo>([], null));

    public Task<UsagePage<UsageTargetInfo>> ListTargetsAsync(UsagePageRequest page, CancellationToken ct) =>
        Task.FromResult(new UsagePage<UsageTargetInfo>([], null));

    public Task<UsagePage<UsageEvent>> ListEventsAsync(UsagePageRequest page, UsageEventFilter filter, CancellationToken ct) =>
        Task.FromResult(new UsagePage<UsageEvent>([new(Guid.NewGuid(), DateTimeOffset.UtcNow, "fixture", "/v1/responses",
            "test", "model", 11, null, null, JsonSerializer.Deserialize<JsonElement>("""{"input_tokens":11}"""), "Team Chat (web)")], null));
}
