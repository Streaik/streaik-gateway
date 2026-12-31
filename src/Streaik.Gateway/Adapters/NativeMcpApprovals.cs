using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Streaik.Providers;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Tools;

namespace Streaik.Gateway;

internal sealed class NativeMcpApprovals(GatewayCall call, ResponseRequest request, HostedToolDefinition[] hosted)
{
    internal const string ReplayKey = "streaik_mcp_approvals";
    internal const string HistoryKey = "streaik_mcp_history";
    private const string HostedCallPrefix = "mcp_streaik_";
    private const int MaxHistoryProofLength = 4 * 1024 * 1024;
    private readonly string binding = Hash(new { call.NativeModel, request.Tools,
        hosted = hosted.Where(tool => tool is not ResourceReadDefinition).Select(tool => JsonSerializer.SerializeToElement(tool, HostedToolsJson.Options)).ToArray() });

    private readonly bool resourcesAllowed = ResourceReadDefinition.AllowsResources(hosted);

    internal sealed record Pending(string Id, string Server, string Name, string ArgumentsHash, string Binding,
        string? Function = null, string? CallId = null, string? EndpointBinding = null, ResponseCaller? Caller = null,
        string? FunctionItemId = null, string? Namespace = null, string? Status = null,
        string? AsyncBatch = null, string? AsyncTicket = null);
    internal sealed record Decision(Pending Proof, ResponseMcpApprovalRequestItem Item, bool Approve);
    private sealed record Completed(string Model, string ItemHash, string Function, string CallId,
        string? FunctionItemId = null, string? Namespace = null, string? Status = null, ResponseCaller? Caller = null,
        GatewayAsyncContinuation.Frame[]? Transcript = null, string? Anchor = null);

    internal static string NewHostedId() => $"{HostedCallPrefix}{Guid.NewGuid():N}";

    internal static string PendingId(McpExecutionApproval approval) =>
        HostedToolTurn.IsBuiltInApproval(approval.EndpointBinding) ? $"mcpr_streaik_{approval.ApprovalId}" : $"mcpr_{approval.ApprovalId}";

    internal static bool IsHostedHistoryId(string? id) => id?.StartsWith(HostedCallPrefix, StringComparison.Ordinal) == true;

    internal static GatewayReferences? HistoryProtection(GatewayCall call)
    {
        try { return new GatewayReferences(call, "mcp-history"); }
        catch (ContractException error) when (error.Status is 403 or 501) { return null; }
        catch (ProviderCredentialException) { return null; }
    }

    internal static ResponseMcpCallItem RecordExecution(GatewayCall call, GatewayReferences replay, string id, string server, string tool,
        ResponseFunctionCallItem function, string output, string? error, Dictionary<string, string> receipts,
        GatewayAsyncContinuation.Frame[]? transcript = null)
    {
        var item = new ResponseMcpCallItem { Id = id, ServerLabel = server, Name = tool, Arguments = function.Arguments,
            Output = JsonSerializer.SerializeToElement(output), Error = error is null ? null : JsonSerializer.SerializeToElement(error),
            Status = error is null ? "completed" : "failed" };
        var completed = new Completed(call.NativeModel, ItemHash(item), function.Name, function.CallId,
            function.Id, function.Namespace, function.Status, function.Caller);
        // Carry the original Messages round when it fits the existing receipt limit.
        // Otherwise preserve the portable function/result pair instead of failing the answer.
        var receipt = transcript is null ? null : replay.Protect(completed with { Transcript = transcript, Anchor = id }, historical: true);
        receipts[id] = receipt is { Length: <= MaxHistoryProofLength } ? receipt : replay.Protect(completed, historical: true);
        return item;
    }

    internal static void RecordAsyncHistory(GatewayCall call, GatewayReferences replay,
        IReadOnlyList<GatewayAsyncContinuation.Publication> publications, IEnumerable<ResponseInputItem> history, Dictionary<string, string> receipts)
    {
        if (publications.Count == 0) return;
        var anchor = publications[0].Item.Id!;
        var transcript = GatewayAsyncContinuation.Pack(history);
        foreach (var publication in publications)
        {
            var item = publication.Item;
            var proof = replay.Protect(new Completed(call.NativeModel, ItemHash(item), "", "",
                Transcript: item.Id == anchor ? transcript : null, Anchor: anchor), historical: true);
            if (proof.Length > MaxHistoryProofLength)
                throw new ContractException("The async hosted transcript is too large to return for stateless replay.", 422);
            receipts[item.Id!] = proof;
        }
    }

    public List<Decision> Validate(ResponseRequest request)
    {
        JsonElement proofs = default;
        request.AdditionalProperties?.Remove(ReplayKey, out proofs);
        var items = request.Input?.Items ?? [];
        var originals = items.OfType<ResponseMcpApprovalRequestItem>().ToArray();
        var replies = items.OfType<ResponseMcpApprovalResponseItem>().ToArray();
        if (originals.Length == 0 && replies.Length == 0 && proofs.ValueKind == JsonValueKind.Undefined) return [];
        if (proofs.ValueKind != JsonValueKind.Object || originals.Length != replies.Length || replies.Length is 0 or > 32)
            throw Invalid();

        var references = new GatewayReferences(call, "mcp-execution");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        List<Decision> local = [];
        foreach (var reply in replies)
        {
            if (reply.ApprovalRequestId is not { Length: > 0 and <= 256 } id || reply.Approve is not { } approved
                || !seen.Add(id) || !proofs.TryGetProperty(id, out var token) || token.ValueKind != JsonValueKind.String
                || originals.Where(original => original.Id == id).ToArray() is not [var original]) throw Invalid();
            Pending pending;
            try { pending = references.Read<Pending>(token.GetString()!, maxLength: 128 * 1024); }
            catch (ContractException) { throw Invalid(); }
            if (pending.Binding != binding || pending.Id != original.Id || pending.Server != original.ServerLabel
                || pending.Name != original.Name || pending.ArgumentsHash != Hash(original.Arguments)) throw Invalid();
            if (!resourcesAllowed && HostedToolTurn.IsBuiltInApproval(pending.EndpointBinding)
                && ResourceReadDefinition.IsResourceFunction(pending.Name)) throw Invalid();
            if (pending.Function is not null) local.Add(new(pending, original, approved));
        }

        var localIds = local.Select(decision => decision.Item.Id).ToHashSet(StringComparer.Ordinal);
        request.Input = new ResponseInput(items.Where(item => item switch
        {
            ResponseMcpApprovalRequestItem prior => !localIds.Contains(prior.Id),
            ResponseMcpApprovalResponseItem reply => !localIds.Contains(reply.ApprovalRequestId),
            _ => true
        }).ToArray());
        return local;
    }

    internal void ObserveAsyncBatch(ResponseResult result, IReadOnlyList<(McpExecutionApproval Approval, ResponseFunctionCallItem Call)> pending,
        string batch, string ticket)
    {
        var references = new GatewayReferences(call, "mcp-execution");
        Dictionary<string, string> proofs = new(StringComparer.Ordinal);
        foreach (var (approval, invocation) in pending)
        {
            var id = PendingId(approval);
            proofs.Add(id, references.Protect(new Pending(id, approval.ServerLabel, approval.ToolName,
                Hash(approval.Input.GetRawText()), binding, invocation.Name, invocation.CallId, approval.EndpointBinding,
                AsyncBatch: batch, AsyncTicket: proofs.Count == 0 ? ticket : null)));
        }
        (result.Metadata ??= [])[ReplayKey] = proofs;
    }

    public ResponseResult Observe(ResponseResult result, McpExecutionApproval? local = null, string? function = null, ResponseFunctionCallItem? invocation = null)
    {
        if (result.Status is not "completed" && !(call.ProviderId is OmnaraProvider.Id or AmpProvider.Id or EverrunsProvider.Id or LatentStackProvider.Id or PlungeAIProvider.Id or AudomeProvider.Id or M8tesProvider.Id
            && result.Status == "incomplete")) return result;
        Dictionary<string, string> proofs = new(StringComparer.Ordinal);
        foreach (var item in result.OutputItems.OfType<ResponseMcpApprovalRequestItem>())
        {
            if (item.Id is not { Length: > 0 and <= 256 } id || item.ServerLabel is not { Length: > 0 and <= 256 } server
                || item.Name is not { Length: > 0 and <= 256 } name || item.Arguments is { Length: > 65536 } || proofs.ContainsKey(id))
                throw new ContractException("The provider returned invalid MCP approval data.", 502);
            var isLocal = local is not null && id == PendingId(local);
            proofs[id] = new GatewayReferences(call, "mcp-execution").Protect(new Pending(id, server, name, Hash(item.Arguments), binding,
                isLocal ? function : null, isLocal ? local!.CallId : null, isLocal ? local!.EndpointBinding : null,
                isLocal ? invocation?.Caller : null, isLocal ? invocation?.Id : null, isLocal ? invocation?.Namespace : null, isLocal ? invocation?.Status : null));
        }
        if (proofs.Count > 0) (result.Metadata ??= [])[ReplayKey] = proofs;
        return result;
    }

    public ResponseMcpCallItem Complete(ResponseMcpCallItem item, Decision decision, Dictionary<string, string> receipts)
    {
        item.Id = NewHostedId();
        receipts[item.Id] = new GatewayReferences(call, "mcp-history").Protect(
            new Completed(call.NativeModel, ItemHash(item), decision.Proof.Function!, decision.Proof.CallId!,
                decision.Proof.FunctionItemId, decision.Proof.Namespace, decision.Proof.Status, decision.Proof.Caller), historical: true);
        return item;
    }

    public static void AttachHistory(ResponseResult result, Dictionary<string, string> receipts)
    {
        if (receipts.Count != 0) (result.Metadata ??= [])[HistoryKey] = receipts;
    }

    public ResponseInput RestoreHistory(ResponseRequest request, List<ResponseInputItem> input)
    {
        JsonElement receipts = default;
        request.AdditionalProperties?.Remove(HistoryKey, out receipts);
        List<ResponseInputItem> restored = [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var markerIds = input.OfType<ResponseMcpCallItem>().Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var item in input)
        {
            if (item is not ResponseMcpCallItem { Id: { } id } mcp || !IsHostedHistoryId(id))
            {
                restored.Add(item);
                continue;
            }
            if (!seen.Add(id)) continue;
            if (receipts.ValueKind != JsonValueKind.Object || !receipts.TryGetProperty(id, out var token) || token.ValueKind != JsonValueKind.String)
                throw Invalid();
            AppendCompleted(call, mcp, token.GetString()!, restored, markerIds);
        }
        return new ResponseInput(restored);
    }

    internal static void AppendCompleted(GatewayCall call, ResponseMcpCallItem mcp, string token,
        List<ResponseInputItem> restored, IEnumerable<string?> markerIds)
    {
        Completed receipt;
        try { receipt = new GatewayReferences(call, "mcp-history").Read<Completed>(token, historical: true, maxLength: MaxHistoryProofLength); }
        catch (ContractException) { throw Invalid(); }
        if (!IsHostedHistoryId(mcp.Id) || receipt.Model != call.NativeModel || receipt.ItemHash != ItemHash(mcp)) throw Invalid();
        if (receipt.Anchor is { } anchor)
        {
            if (!markerIds.Contains(anchor)) throw Invalid();
            if (receipt.Transcript is { } frames)
            {
                var transcript = GatewayAsyncContinuation.Unpack(frames);
                var ids = transcript.Select(GatewayHostedTools.ActivityId).OfType<string>().ToHashSet(StringComparer.Ordinal);
                // The terminal response also contains displayable native assistant items. The
                // protected transcript places those items back at their exact provider positions.
                restored.RemoveAll(item => GatewayHostedTools.ActivityId(item) is { } id && ids.Contains(id));
                restored.AddRange(transcript);
            }
            return;
        }
        restored.Add(new ResponseFunctionCallItem { CallId = receipt.CallId, Name = receipt.Function, Arguments = mcp.Arguments!,
            Id = receipt.FunctionItemId, Namespace = receipt.Namespace, Status = receipt.Status, Caller = receipt.Caller });
        restored.Add(new ResponseFunctionCallOutputItem { CallId = receipt.CallId, Caller = receipt.Caller,
            Output = HostedToolOutput.Serialized(Text(mcp.Output) ?? Text(mcp.Error) ?? ""),
            Status = call.ProviderId == "anthropic" && mcp.Status == "failed" ? "failed" : null });
    }

    private static string? Text(JsonElement? value) => value is { ValueKind: JsonValueKind.String } text ? text.GetString() : value?.GetRawText();

    private static string ItemHash(ResponseMcpCallItem item) => Hash(new { item.Id, item.ServerLabel, item.Name, item.Arguments,
        item.Status, Output = Text(item.Output), Error = Text(item.Error) });

    public async IAsyncEnumerable<ResponseStreamPart> Observe(IAsyncEnumerable<ResponseStreamPart> stream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in stream.WithCancellation(ct))
        {
            if (part is ResponseCompleted completed) Observe(completed.Response);
            else if (part is ResponseIncompleteEvent incomplete && call.ProviderId is OmnaraProvider.Id or AmpProvider.Id or EverrunsProvider.Id or LatentStackProvider.Id or PlungeAIProvider.Id or AudomeProvider.Id) Observe(incomplete.Response);
            yield return part;
        }
    }

    internal static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, ResponseJson.Default)));

    private static ContractException Invalid() => new("Missing, invalid, or expired MCP approval continuation.", 403);
}
