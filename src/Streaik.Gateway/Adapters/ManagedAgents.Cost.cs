using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Providers.Anthropic;

namespace Streaik.Gateway;

internal static partial class ManagedAgents
{
    private static async Task<decimal?> ReadListCostCentsAsync(GatewayCall call, AnthropicProvider provider, string id)
    {
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(call.Ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return ListCostCents(await provider.GetManagedAgentSessionAsync(id, call.Headers, lookup.Token));
        }
        catch (Exception ex) when (!call.Ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // Pricing may be unavailable even when the session can run normally.
            return null;
        }
    }

    private static decimal? ListCostCents(JsonElement snapshot)
    {
        var cost = Get(Get(snapshot, "usage"), "list_cost");
        return string.Equals(Str(cost, "currency"), "USD", StringComparison.OrdinalIgnoreCase)
            ? GatewayPricing.Amount(Get(cost, "amount")) : null;
    }

    private static JsonElement WithoutListCost(JsonElement snapshot)
    {
        var usage = Get(snapshot, "usage");
        if (usage.ValueKind != JsonValueKind.Object || !usage.TryGetProperty("list_cost", out _)) return snapshot;

        var clean = JsonObject.Create(snapshot)!;
        clean["usage"]!.AsObject().Remove("list_cost");
        return Json(clean);
    }
}
