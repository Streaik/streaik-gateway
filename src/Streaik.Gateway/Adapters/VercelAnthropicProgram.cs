using System.Text.Json;
using Streaik.Messages;
using Streaik.Providers.Anthropic;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string NativeMessagesStep = "nativeMessagesStep";

    private sealed record AnthropicStep(string Model, string Id, string? StopReason, MessagesContainer? Container, List<MessageContentBlock> Content);

    private static bool CodeExecutionBlock(MessageContentBlock block) => block is
        { Type: "server_tool_use", Name: AnthropicProvider.CodeExecutionName } or { Type: "code_execution_tool_result" }
        || ProgrammaticCall(block);

    private static bool ProgrammaticCall(MessageContentBlock block) => block.Type == "tool_use"
        && AnthropicProvider.IsProgrammaticCaller(block.Caller?.Type);

    private static IEnumerable<List<UIMessagePart>> MessageSteps(IEnumerable<UIMessagePart> parts)
    {
        List<UIMessagePart> step = [];
        foreach (var part in parts)
        {
            if (part is StepStartUIPart or StartStepUIPart && step.Count != 0)
            {
                yield return step;
                step = [];
            }
            step.Add(part);
        }
        if (step.Count != 0) yield return step;
    }

    private static AnthropicStep? ReplayAnthropicStep(GatewayCall call, MessagesHistory history, List<UIMessagePart> parts,
        IReadOnlySet<string> deferred, HashSet<string> replayed, HashSet<string> parentIds)
    {
        var snapshots = parts.OfType<ReasoningUIPart>()
            .Select(part => ReplayPart<AnthropicStep>(part.ProviderMetadata, AnthropicProvider.Id, NativeMessagesStep, Web))
            .OfType<AnthropicStep>().Where(step => step.Model == call.Model).ToArray();
        if (snapshots.Length == 0) return null;
        if (snapshots is not [{ Id.Length: > 0, Content.Count: > 0 } step] || !replayed.Add(step.Id)
            || step.Content.Any(block => block is null) || !step.Content.Any(CodeExecutionBlock))
            throw new ContractException("Invalid Anthropic programmatic step history.");

        // History is model input only, never authorization to dispatch a hosted tool.
        var clientCalls = parts.OfType<ToolInvocationPart>().Where(tool => tool.ProviderExecuted != true).ToLookup(tool => tool.ToolCallId);
        var results = new List<(string Id, MessagesContent Content, bool Error)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in step.Content)
        {
            if (block.Type == "mcp_tool_listing" && !MessagesMcp.CanReplayListings(call.Headers)) continue;
            if (block is { Type: "server_tool_use", Name: AnthropicProvider.CodeExecutionName, Id: { Length: > 0 } parent })
                parentIds.Add(parent);
            if (block.Type == "tool_use")
            {
                if (block.Id is not { Length: > 0 } id || !seen.Add(id) || clientCalls[id].ToArray() is not [var tool]
                    || block.Name != ToolName(tool) || GatewayHostedTools.IsReserved(block.Name)
                    || !JsonElement.DeepEquals(ToolInput(block.Input), ToolInput(tool.Input))
                    || ProgrammaticCall(block) && (block.Caller?.ToolId is not { } parentId || !parentIds.Contains(parentId)))
                    throw new ContractException("Anthropic tool history does not match the client tool call.");
                var (text, error) = ClientToolResult(tool);
                var references = !ProgrammaticCall(block) && block.Name == ClientToolSearch && !error
                    ? AnthropicToolSearch.References(text, deferred, wrapped: true) : null;
                results.Add((id, references ?? new MessagesContent(text), error));
            }
            else if (block.Type is not ("text" or "thinking" or "redacted_thinking" or "server_tool_use" or "mcp_tool_use" or "mcp_tool_listing")
                && !IsServerResult(block.Type))
                throw new ContractException("Unsupported Anthropic programmatic history block.");
        }
        if (seen.Count != clientCalls.Count) throw new ContractException("Incomplete Anthropic tool batch in client history.");
        foreach (var block in step.Content)
            if (block.Type != "mcp_tool_listing" || MessagesMcp.CanReplayListings(call.Headers)) history.Add("assistant", block);
        foreach (var result in results) history.Result(result.Id, result.Content, result.Error);
        return step;
    }

    private static void ResumeAnthropicStep(MessagesRequest native, AnthropicStep? step)
    {
        if (step?.StopReason != "tool_use" || !step.Content.Any(ProgrammaticCall)) return;
        var pending = step.Content.Where(block => block.Type == "tool_use").Select(block => block.Id).ToHashSet(StringComparer.Ordinal);
        if (native.Messages.LastOrDefault() is not { Role: "user", Content.Blocks: { } results }
            || results.Count != pending.Count || results.Any(block => block.Type != "tool_result" || !pending.Remove(block.ToolUseId)))
            throw new ContractException("Return the full Anthropic tool batch in a results-only user message before continuing.");
        if (step.Container?.Id is not { Length: > 0 } container)
            throw new ContractException("The paused Anthropic program is missing its container ID.");
        var tools = MessagesMcp.WireTools(native).ToArray();
        if (!tools.Any(AnthropicProvider.IsProgrammaticCodeTool) || native.ToolChoice is { Type: "none" }
            || step.Content.Where(block => block.Type == "tool_use").Any(block => !tools.Any(tool => ProtocolAdapters.WireName(tool) == block.Name
                && (!ProgrammaticCall(block) || AnthropicProvider.HasProgrammaticCallers(tool)))))
            throw new ContractException("Resend the same code execution and function tools to continue the Anthropic program.");
        if (native.Container is { ValueKind: not JsonValueKind.Null } explicitContainer
            && (explicitContainer.ValueKind != JsonValueKind.String || !explicitContainer.ValueEquals(container)))
            throw new ContractException("The Anthropic container does not match the paused program.");
        native.Container = JsonSerializer.SerializeToElement(container);
    }
}
