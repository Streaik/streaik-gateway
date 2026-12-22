using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Streaik.Messages;
using Streaik.Providers.Anthropic;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string NativeMessagesStep = "nativeMessagesStep";

    private sealed record AnthropicStep(string Model, string Id, string? StopReason, MessagesContainer? Container, List<MessageContentBlock> Content,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GatewayHostedTools.AnthropicHandoff? Hosted = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HostedProof = null);
    private sealed record HostedHistoryProof(string Digest);

    private static string HostedHistoryDigest(AnthropicStep step) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(step with { HostedProof = null }, Web)));

    private static AnthropicStep SealAnthropicStep(GatewayCall call, AnthropicStep step) => step.Hosted is null ? step : step with
    {
        HostedProof = new GatewayReferences(call, GatewayHostedTools.AnthropicHostedHistoryPurpose).Protect(new HostedHistoryProof(HostedHistoryDigest(step)), historical: true)
    };

    private static bool SandboxCall(MessageContentBlock block) => block is { Type: "server_tool_use",
        Name: AnthropicProvider.CodeExecutionName or "bash_code_execution" or "text_editor_code_execution" };

    private static bool SandboxResult(string type) => type is
        "code_execution_tool_result" or "bash_code_execution_tool_result" or "text_editor_code_execution_tool_result";

    private static bool CodeExecutionBlock(MessageContentBlock block) => SandboxCall(block) || SandboxResult(block.Type) || ProgrammaticCall(block);

    private static bool DeferredSandbox(AnthropicStep step) => step.Content.Any(call => SandboxCall(call) && call.Id is { Length: > 0 }
        && !step.Content.Any(result => result.ToolUseId == call.Id && result.Type == $"{call.Name}_tool_result"));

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
        IReadOnlySet<string> deferred, HashSet<string> replayed, HashSet<string> parentIds, HashSet<string> sandboxIds, bool replayListings)
    {
        var snapshots = parts.OfType<ReasoningUIPart>()
            .Select(part => ReplayPart<AnthropicStep>(part.ProviderMetadata, AnthropicProvider.Id, NativeMessagesStep, Web))
            .OfType<AnthropicStep>().Where(step => step.Model == call.Model).ToArray();
        if (snapshots.Length == 0) return null;
        if (snapshots is not [{ Id.Length: > 0, Content.Count: > 0 } step] || !replayed.Add(step.Id)
            || step.Content.Any(block => block is null) || (step.Hosted is null && !step.Content.Any(CodeExecutionBlock)))
            throw new ContractException("Invalid Anthropic programmatic step history.");

        if (step.Hosted is not null || step.HostedProof is not null)
        {
            if (step.Hosted is null || step.HostedProof is not { Length: > 0 } proof)
                throw new ContractException("Missing authenticated Anthropic hosted history.", 403);
            try
            {
                if (new GatewayReferences(call, GatewayHostedTools.AnthropicHostedHistoryPurpose).Read<HostedHistoryProof>(proof, historical: true).Digest != HostedHistoryDigest(step))
                    throw new ContractException("Invalid authenticated Anthropic hosted history.", 403);
            }
            catch (ContractException error) when (error.Status == 404)
            {
                throw new ContractException("Invalid authenticated Anthropic hosted history.", 403);
            }
            foreach (var message in step.Hosted.Prefix)
                foreach (var block in message.Content.Blocks ?? [])
                {
                    if (block.Type == "mcp_tool_listing" && !replayListings) continue;
                    if (message.Role == "assistant")
                    {
                        ProtocolAdapters.TrackCodeParent(parentIds, block);
                        if (SandboxCall(block) && block.Id is { Length: > 0 } id) sandboxIds.Add(id);
                    }
                    history.Add(message.Role, block);
                }
        }

        // History is model input only, never authorization to dispatch a hosted tool.
        var clientCalls = parts.OfType<ToolInvocationPart>().Where(tool => tool.ProviderExecuted != true).ToLookup(tool => tool.ToolCallId);
        var results = new List<(string Id, MessagesContent Content, bool Error)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hostedResults = (step.Hosted?.Results ?? []).ToDictionary(block => block.ToolUseId!, StringComparer.Ordinal);
        var clientCount = 0;
        foreach (var block in step.Content)
        {
            if (block.Type == "mcp_tool_listing" && !replayListings) continue;
            ProtocolAdapters.TrackCodeParent(parentIds, block);
            if (block.Type == "tool_use")
            {
                if (block.Id is not { Length: > 0 } id || !seen.Add(id)
                    || ProgrammaticCall(block) && (block.Caller?.ToolId is not { } parentId || !parentIds.Contains(parentId)))
                    throw new ContractException("Anthropic tool history does not match the client tool call.");
                if (hostedResults.Remove(id, out var hosted))
                {
                    if (clientCalls.Contains(id) || hosted.Content is not { } value)
                        throw new ContractException("Invalid Anthropic hosted result history.");
                    results.Add((id, value, hosted.IsError == true));
                    continue;
                }
                if (clientCalls[id].ToArray() is not [var tool] || block.Name != ToolName(tool) || GatewayHostedTools.IsReserved(block.Name)
                    || !JsonElement.DeepEquals(ToolInput(block.Input), ToolInput(tool.Input)))
                    throw new ContractException("Anthropic tool history does not match the client tool call.");
                clientCount++;
                var (text, error) = ClientToolResult(tool);
                var references = !ProgrammaticCall(block) && block.Name == ClientToolSearch && !error
                    ? AnthropicToolSearch.References(text, deferred, wrapped: true) : null;
                results.Add((id, references ?? (!error ? MemoryMessagesContent(tool) : null) ?? new MessagesContent(text), error));
            }
            else if (block.Type is not ("text" or "thinking" or "redacted_thinking" or "server_tool_use" or "mcp_tool_use" or "mcp_tool_listing")
                && !IsServerResult(block.Type))
                throw new ContractException("Unsupported Anthropic programmatic history block.");
        }
        if (clientCount != clientCalls.Count || hostedResults.Count != 0) throw new ContractException("Incomplete Anthropic tool batch in client history.");
        foreach (var block in step.Content)
        {
            if (block.Type == "mcp_tool_listing" && !replayListings) continue;
            if (SandboxCall(block) && block.Id is { Length: > 0 } id) sandboxIds.Add(id);
            // A client may redact the preceding memory turn along with its provider-owned call.
            if (block.Type is "bash_code_execution_tool_result" or "text_editor_code_execution_tool_result"
                && (block.ToolUseId is not { } resultId || !sandboxIds.Contains(resultId))) continue;
            history.Add("assistant", block);
        }
        foreach (var result in results) history.Result(result.Id, result.Content, result.Error);
        return step;
    }

    private static void ResumeAnthropicStep(MessagesRequest native, AnthropicStep? step, bool toolsPrepared = true)
    {
        if (step?.StopReason != "tool_use") return;
        var program = step.Content.Any(ProgrammaticCall);
        var deferred = DeferredSandbox(step);
        if (step.Hosted is null && !program && !deferred) return;
        var pending = step.Content.Where(block => block.Type == "tool_use").Select(block => block.Id).ToHashSet(StringComparer.Ordinal);
        if (native.Messages.LastOrDefault() is not { Role: "user", Content.Blocks: { } results }
            || results.Count != pending.Count || results.Any(block => block.Type != "tool_result" || !pending.Remove(block.ToolUseId)))
            throw new ContractException("Return the full Anthropic tool batch in a results-only user message before continuing.");
        if (toolsPrepared)
        {
            var tools = MessagesMcp.WireTools(native).ToArray();
            if (native.ToolChoice is { Type: "none" } || program && !tools.Any(AnthropicProvider.IsProgrammaticCodeTool)
                || deferred && !tools.Any(AnthropicProvider.IsCodeExecutionTool)
                || step.Content.Where(block => block.Type == "tool_use").Any(block => !tools.Any(tool => ProtocolAdapters.PermitsAnthropicFunction(tool, block))))
                throw new ContractException(program ? "Resend the same code execution and function tools to continue the Anthropic program."
                    : "Resend the same code execution and client tools to continue the Anthropic sandbox.");
        }
        if (!program && !deferred) return;
        if (step.Container?.Id is not { Length: > 0 } container)
            throw new ContractException(program ? "The paused Anthropic program is missing its container ID." : "The paused Anthropic sandbox is missing its container ID.");
        if (step.Hosted is not null && DateTimeOffset.TryParse(step.Container.ExpiresAt, out var expires) && expires <= DateTimeOffset.UtcNow)
            throw new ContractException("The paused Anthropic program's container has expired.", 422);
        if (native.Container is { ValueKind: not JsonValueKind.Null } explicitContainer
            && (explicitContainer.ValueKind != JsonValueKind.String || !explicitContainer.ValueEquals(container)))
            throw new ContractException(program ? "The Anthropic container does not match the paused program." : "The Anthropic container does not match the paused sandbox.");
        native.Container = JsonSerializer.SerializeToElement(container);
    }
}
