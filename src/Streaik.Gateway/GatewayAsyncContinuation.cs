using System.Text.Json;
using System.Text.Json.Serialization;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Tools;

namespace Streaik.Gateway;

// A pause is a provider turn that has not received all of its tool results yet.
// The client carries it back; it never carries a running Task or an MCP session.
internal static class GatewayAsyncContinuation
{
    internal const int MaxTokenLength = 80 * 1024;
    private const string Purpose = "hosted-async-pause";

    internal sealed record Decision(string Batch, string? Ticket, McpExecutionApproval Approval, bool Approved);
    internal sealed record Frame(JsonElement Item, bool Messages = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Chat = false);
    internal sealed record MessagesTurn(List<MessageContentBlock> Blocks, string? StopReason, MessagesContainer? Container);
    internal sealed record Invocation(ResponseFunctionCallItem Call, bool Async);
    internal sealed record Publication(ResponseMcpCallItem Item, string Function, JsonElement? Output, string? Error);
    internal sealed record Pause(string Id, string Model, string InputHash, Frame[] History,
        Invocation[] Pending, ResponseFunctionCallItem? Wait, bool Anthropic, Publication[] Publications);

    internal static Frame[] Pack(IEnumerable<ResponseInputItem> items) => items.Select(item => item switch
    {
        ProtocolAdapters.NativeAssistantTurn turn => new Frame(JsonSerializer.SerializeToElement(new MessagesTurn(turn.Blocks, turn.StopReason, turn.Container), MessagesJson.Default), true),
        ProtocolAdapters.NativeChatTurn turn => new Frame(JsonSerializer.SerializeToElement(turn.Message, JsonSerializerOptions.Web), Chat: true),
        _ => new Frame(JsonSerializer.SerializeToElement(item, ResponseJson.Default))
    }).ToArray();

    internal static ResponseInputItem[] Unpack(IEnumerable<Frame> frames) => frames.Select(frame =>
    {
        if (frame.Chat) return new ProtocolAdapters.NativeChatTurn(frame.Item.Deserialize<ChatMessage>(JsonSerializerOptions.Web)!);
        if (!frame.Messages) return frame.Item.Deserialize<ResponseInputItem>(ResponseJson.Default)!;
        var turn = frame.Item.Deserialize<MessagesTurn>(MessagesJson.Default)!;
        return new ProtocolAdapters.NativeAssistantTurn(turn.Blocks, turn.StopReason, turn.Container);
    }).ToArray();

    internal static string Protect(GatewayCall call, Pause pause)
    {
        var ticket = new GatewayReferences(call, Purpose).Protect(pause);
        if (ticket.Length > MaxTokenLength)
            throw new ContractException("The async hosted approval context is too large to resume without storage.", 422);
        return ticket;
    }

    internal static Pause Read(GatewayCall call, IReadOnlyList<Decision> decisions, string inputHash, bool anthropic)
    {
        if (decisions.Select(decision => decision.Ticket).OfType<string>().ToArray() is not [var ticket]) throw Invalid();
        Pause pause;
        try { pause = new GatewayReferences(call, Purpose).Read<Pause>(ticket, maxLength: MaxTokenLength); }
        catch (ContractException) { throw Invalid(); }
        if (pause.Model != call.NativeModel || pause.InputHash != inputHash || pause.Anthropic != anthropic
            || pause.Pending.Length != decisions.Count || decisions.Any(decision => decision.Batch != pause.Id)
            || !pause.Pending.Select(item => item.Call.CallId).ToHashSet(StringComparer.Ordinal)
                .SetEquals(decisions.Select(decision => decision.Approval.CallId))) throw Invalid();
        return pause;
    }

    internal static ContractException Invalid() => new("Missing or invalid async hosted tool approval batch.", 403);
}
