using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Providers;
using Streaik.Responses;
using Streaik.Tools;

namespace Streaik.Gateway;

internal static partial class ProtocolAdapters
{
    private sealed class NativeChatTurn(ChatMessage message) : ResponseInputItem
    {
        internal ChatMessage Message { get; } = message;
    }

    private static void ValidateChatHistory(ChatCompletionOptions request)
    {
        if (request.NumberOfChoices is not (null or 1) || request.Functions is not null || request.FunctionCall is not null)
            throw new ContractException("Hosted tools require one Chat Completions choice and do not support legacy functions.", 422);
        RejectHostedNames((request.Tools ?? []).Select(tool => tool switch
        {
            ChatCompletionTool function => function.Function?.Name,
            ChatCompletionCustomTool custom => custom.Custom?.Name,
            _ => null
        }));
        RejectHostedHistory(request.Messages.SelectMany(message => message.ToolCalls ?? []).Select(tool => tool switch
        {
            ChatCompletionMessageToolCall function => function.Function?.Name,
            ChatCompletionMessageCustomToolCall custom => custom.Custom?.Name,
            _ => null
        }).Concat(request.Messages.Select(message => message.FunctionCall?.Name)));
    }

    private static async Task<(ChatCompletion? Result, IReadOnlyList<ChatCompletionUpdate> Events)> HostedChatRoundsAsync(
        GatewayCall call, IChatCompletionsProvider provider, ChatCompletionOptions native, HostedToolDefinition[] tools)
    {
        var available = native.ToolChoiceOption is null || native.ToolChoice is "auto" or "required";
        var roundRequest = new ResponseRequest { Model = call.NativeModel, Stream = native.Stream,
            ToolChoice = available ? native.ToolChoice ?? "auto" : "none" };
        var history = native.Messages.ToList();
        var clientTools = native.Tools?.ToArray() ?? [];
        var clientNames = clientTools.Select(tool => tool switch
        {
            ChatCompletionTool function => function.Function?.Name,
            ChatCompletionCustomTool custom => custom.Custom?.Name,
            _ => null
        }).ToArray();
        var clientHistory = history.SelectMany(message => message.ToolCalls ?? [])
            .OfType<ChatCompletionMessageToolCall>().Select(tool => tool.Function?.Name).ToArray();
        ChatCompletion? result = null;
        List<ChatCompletionUpdate> events = [];
        await RunHostedNativeAsync(call, roundRequest, tools, async round =>
        {
            var hostedNames = (round.Tools ?? []).Select(GatewayHostedTools.FunctionName).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (available && round.Tools is { Count: > 0 } generated)
            {
                native.Tools = [.. clientTools, .. generated.Select(tool =>
                {
                    var definition = MessageFunction(tool);
                    return new ChatCompletionTool { Function = new() { Name = definition.Name!, Description = definition.Description,
                        Parameters = definition.InputSchema, Strict = definition.Strict } };
                })];
                native.ParallelToolCalls = false;
                if (native.ToolChoice == "required" && round.ToolChoice is "auto") native.ToolChoice = "auto";
            }
            if (round.Input?.Items?.TakeLast(2).ToArray() is [NativeChatTurn assistant, ResponseFunctionCallOutputItem output])
            {
                history.Add(assistant.Message);
                history.Add(new() { Role = "tool", ToolCallId = output.CallId, Content = output.Output });
            }
            native.Messages = round.Instructions is { } instructions
                ? [new() { Role = "system", Content = instructions }, .. history]
                : history.ToArray();
            if (native.Stream == true)
            {
                events = [];
                await foreach (var chunk in provider.StreamChatAsync(native, call.Headers, call.Ct).WithCancellation(call.Ct))
                {
                    if (events.Count == 16384) throw new ContractException("The hosted response exceeded the stream event limit.", 502);
                    if (chunk.AdditionalProperties?.TryGetValue("error", out var error) == true)
                        throw new UpstreamStreamException(ProviderErrorText.Message(error));
                    events.Add(chunk);
                }
                return await HostedChatStreamResultAsync(call, events, hostedNames);
            }

            result = await provider.CompleteChatAsync(native, call.Headers, call.Ct);
            if (result.AdditionalProperties?.TryGetValue("error", out var failure) == true)
                throw new UpstreamStreamException(ProviderErrorText.Message(failure));
            if (result.Choices?.Take(2).ToArray() is not [{ Index: 0, Message: { } message } choice])
                throw new IOException("Invalid hosted Chat Completions result.");
            if (GatewayHostedTools.IsReserved(message.FunctionCall?.Name) || message.FunctionCall?.Name is { } name && hostedNames.Contains(name))
                throw new ContractException("The provider returned an unexpected hosted tool call.", 502);
            var calls = message.ToolCalls?.ToArray() ?? [];
            var projected = ChatHostedResult(calls, choice.FinishReason);
            if (calls.Length == 1 && message.FunctionCall is null && message.Audio is null && message.Refusal is null)
                return new(projected, [], NativeAssistantTurn: new NativeChatTurn(new() { Role = "assistant",
                    Content = message.Content is null ? ChatMessageContent.Null : message.Content,
                    ToolCalls = calls, AdditionalProperties = message.AdditionalProperties }));
            if (calls.Length != 0) projected.Status = "incomplete";
            return new(projected, []);
        }, clientNames, clientHistory);
        return (result, events);
    }

    private static async Task<GatewayHostedTools.Round> HostedChatStreamResultAsync(GatewayCall call, IReadOnlyList<ChatCompletionUpdate> events,
        IReadOnlySet<string> hostedNames)
    {
        var choices = events.SelectMany(chunk => chunk.Choices ?? []).ToArray();
        var finish = choices.LastOrDefault(choice => choice.FinishReason is not null)?.FinishReason;
        if (finish is null || choices.Any(choice => choice.Index != 0)) throw new IOException("Invalid hosted Chat Completions stream.");
        var deltas = choices.Select(choice => choice.Delta).OfType<ChatCompletionDelta>().ToArray();
        bool IsHosted(string? name) => GatewayHostedTools.IsReserved(name) || name is not null && hostedNames.Contains(name);
        if (!deltas.Any(delta => IsHosted(delta.FunctionCall?.Name) || (delta.ToolCalls ?? []).Any(call => IsHosted(call.Function?.Name))))
            return new(new ResponseResult { Status = "completed", Output = [] }, []);
        if (finish != "tool_calls" || deltas.Any(delta => delta.FunctionCall is not null || delta.Audio is not null || delta.Refusal is not null))
            throw new ContractException("The provider returned an unexpected hosted tool call.", 502);

        var projected = await ReadHostedMessageUpdatesAsync(call, ChatCompletionsBridge.Updates(NativeEvents(events, call.Ct)),
            captureChat: _ => { }, requireToolStop: true);
        var blocks = ((NativeAssistantTurn)projected.NativeAssistantTurn!).Blocks;
        var text = string.Concat(blocks.Where(block => block.Type == "text").Select(block => block.Text));
        var calls = blocks.Where(block => block.Type == "tool_use").Select(block => new ChatCompletionMessageToolCall
        {
            Id = block.Id!, Function = new() { Name = block.Name!, Arguments = block.Input?.GetRawText() ?? "{}" }
        }).ToArray();
        var reasoning = new Dictionary<string, JsonElement>();
        foreach (var key in new[] { "reasoning_content", "reasoning" })
        {
            var value = string.Concat(deltas.Select(delta => delta.AdditionalProperties?.GetValueOrDefault(key))
                .Where(field => field is { ValueKind: JsonValueKind.String }).Select(field => field!.Value.GetString()));
            if (value.Length != 0) reasoning[key] = JsonSerializer.SerializeToElement(value);
        }
        if (call.ProviderId == "google" && events.Select(part => part.AdditionalProperties?.GetValueOrDefault(GoogleGeminiProvider.InteractionReplayKey))
            .LastOrDefault(value => value is { ValueKind: JsonValueKind.Object }) is { } googleReplay)
            reasoning[GoogleGeminiProvider.InteractionReplayKey] = googleReplay;
        return projected with { NativeAssistantTurn = new NativeChatTurn(new() { Role = "assistant",
            Content = text.Length == 0 ? ChatMessageContent.Null : text, ToolCalls = calls,
            AdditionalProperties = reasoning.Count == 0 ? null : reasoning }) };
    }

    private static ResponseResult ChatHostedResult(IEnumerable<ChatCompletionToolCall> calls, string? finish)
        => new() { Status = finish == "tool_calls" ? "completed" : "incomplete", Output = calls.Select(tool => tool switch
        {
            ChatCompletionMessageToolCall function => new ResponseFunctionCallItem { Name = function.Function.Name,
                CallId = function.Id, Arguments = function.Function.Arguments },
            // Count client custom calls as well, so they cannot share a batch with a hosted invocation.
            _ => new ResponseFunctionCallItem { Name = "", CallId = "", Arguments = "{}" }
        }).ToArray() };
}
