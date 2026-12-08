using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string ShellTool = "shell";

    private static bool IsShellTool(ToolInvocationPart tool) =>
        (tool.ToolName ?? (tool.Type == "tool-shell" ? ShellTool : null)) == ShellTool;

    private static bool IsHostedShell(ResponseShellCallItem call) => call is
    {
        Id.Length: > 0, CallId.Length: > 0,
        Environment: ResponseShellContainerReferenceEnvironment { ContainerId.Length: > 0 }
    };

    private static (ResponseShellCallItem Call, ResponseShellCallOutputItem Output)? ReadShellHistory(ToolInvocationPart tool)
    {
        if (tool.ProviderExecuted != true || tool.State != "output-available" || tool.Preliminary == true || tool.Approval is not null
            || !IsShellTool(tool)) return null;
        try
        {
            var call = Replay<ResponseInputItem>(tool.CallProviderMetadata, "openai", NativeItem, ResponseJson.Default);
            var output = Replay<ResponseInputItem>(tool.ResultProviderMetadata, "openai", NativeItem, ResponseJson.Default);
            // History is sent as context only; it never selects a container or supplies an executable tool definition.
            if (call is ResponseShellCallItem { Status: "completed", Action.Commands.Count: > 0 } shell && IsHostedShell(shell)
                && output is ResponseShellCallOutputItem { Status: "completed", Id.Length: > 0, Output.Count: > 0 } result
                && shell.Id != result.Id && shell.CallId == result.CallId && shell.CallId == tool.ToolCallId)
                return (shell, result);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { } // A malformed card must not block new turns.
        return null;
    }

    private static Dictionary<int, ResponseInputItem> OrderedShellHistory(JsonElement[] snapshot, List<UIMessagePart> step, HashSet<string> seen)
    {
        Dictionary<int, ResponseInputItem> items = [];
        if (snapshot.Length == 0) return items;
        foreach (var tool in step.OfType<ToolInvocationPart>())
        {
            if (ReadShellHistory(tool) is not { } shell || seen.Contains(shell.Call.Id!) || seen.Contains(shell.Output.Id!)) continue;
            bool Matches(JsonElement item, ResponseInputItem native, string id) => StringField(item, "type") == native.Type
                && StringField(item, "id") == id && StringField(item, "call_id") == shell.Call.CallId;
            var call = Array.FindIndex(snapshot, item => Matches(item, shell.Call, shell.Call.Id!));
            var output = Array.FindIndex(snapshot, item => Matches(item, shell.Output, shell.Output.Id!));
            if (call < 0 || output <= call || items.ContainsKey(call) || items.ContainsKey(output)) continue;
            items.Add(call, shell.Call);
            items.Add(output, shell.Output);
        }
        return items;
    }

    // Responses streams a call and a separate output item; Vercel presents both as one tool card.
    // A preview is display-only: only completed native snapshots can become replay metadata.
    private sealed class OpenAIShellOutput
    {
        private const int PreviewLength = 2048;
        private const int PreviewCommands = 8;
        private const int PreviewInterval = 256;
        private sealed class Invocation(string id)
        {
            public string Id { get; } = id;
            public ResponseShellCallItem? Call { get; set; }
            public ResponseShellCallOutputItem? Result { get; set; }
            public bool Started { get; set; }
            public bool InputSent { get; set; }
            public bool Finished { get; set; }
            public string InputPrefix { get; set; } = "";
            public SortedDictionary<int, (string Text, bool Done)> Commands { get; } = [];
            public SortedDictionary<int, CommandPreview> Preview { get; } = [];
            public int PreviewSize { get; set; }
            public int PreviewSent { get; set; }
        }

        private sealed record CommandPreview(string Stdout = "", string Stderr = "", JsonElement? Outcome = null, bool Done = false)
        {
            public int Length => Stdout.Length + Stderr.Length;
        }

        private sealed record Item(Invocation Call, bool Output);
        private readonly Dictionary<string, Invocation> calls = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Item> items = new(StringComparer.Ordinal);
        private readonly Dictionary<int, Item> slots = [];

        public IEnumerable<UIMessagePart> Observe(ResponseStreamPart frame)
        {
            if (frame is ResponseStreamItemEvent { Item: { Type: "shell_call" or "shell_call_output" } item } indexed)
            {
                var native = JsonSerializer.SerializeToElement(item, ResponseJson.Default).Deserialize<ResponseInputItem>(ResponseJson.Default);
                return ObserveItem(native, indexed.OutputIndex, frame is ResponseOutputItemDone);
            }
            if (frame is not ResponseShellCallCommandEvent command || command.CommandIndex is < 0 or >= PreviewCommands) return [];
            var target = !string.IsNullOrEmpty(command.ItemId) ? items.GetValueOrDefault(command.ItemId) : slots.GetValueOrDefault(command.OutputIndex);
            if (target is null || target.Call.Finished) return [];
            return command switch
            {
                ResponseShellCallOutputContentDelta or ResponseShellCallOutputContentDone when target.Output => ObserveOutput(target.Call, command),
                ResponseShellCallCommandAdded or ResponseShellCallCommandDelta or ResponseShellCallCommandDone
                    when !target.Output && !target.Call.InputSent => Command(target.Call, command),
                _ => []
            };
        }

        private static IEnumerable<UIMessagePart> ObserveOutput(Invocation call, ResponseShellCallCommandEvent frame)
        {
            var index = frame.CommandIndex;
            var current = call.Preview.GetValueOrDefault(index) ?? new CommandPreview();
            if (current.Done) return [];
            var next = current;
            if (frame is ResponseShellCallOutputContentDelta { Delta: { ValueKind: JsonValueKind.Object } delta })
                next = current with { Stdout = Extend(current.Stdout, StringField(delta, "stdout")), Stderr = Extend(current.Stderr, StringField(delta, "stderr")) };
            else if (frame is ResponseShellCallOutputContentDone { Output: { ValueKind: JsonValueKind.Array } output } && output.GetArrayLength() > 0)
            {
                // Providers can send a single command result, or an array covering multiple commands.
                var snapshotIndex = output.GetArrayLength() == 1 ? 0 : index;
                if (snapshotIndex < output.GetArrayLength() && output[snapshotIndex] is { ValueKind: JsonValueKind.Object } chunk)
                    next = current with { Done = true, Stdout = Extend("", StringField(chunk, "stdout") ?? current.Stdout),
                        Stderr = Extend("", StringField(chunk, "stderr") ?? current.Stderr),
                        Outcome = chunk.TryGetProperty("outcome", out var outcome) ? outcome : null };
            }
            if (current != next)
            {
                call.Preview[index] = next;
                call.PreviewSize += next.Length - current.Length;
            }
            // Vercel replaces the entire preview. Batch small deltas, but flush at the command boundary.
            return call.InputSent && (frame is ResponseShellCallOutputContentDone
                ? current != next || call.PreviewSize != call.PreviewSent
                : current != next && (call.PreviewSent == 0 || call.PreviewSize - call.PreviewSent >= PreviewInterval))
                ? [PreviewOutput(call)] : [];
        }

        public IEnumerable<UIMessagePart> CompleteItem(ResponseInputItem item) => ObserveItem(item, null, true);

        private IEnumerable<UIMessagePart> ObserveItem(ResponseInputItem? item, int? index, bool done)
        {
            var (id, handle, isOutput) = item switch
            {
                ResponseShellCallItem call when IsHostedShell(call) => (call.Id, call.CallId, false),
                ResponseShellCallOutputItem result => (result.Id, result.CallId, true),
                _ => (null, null, false)
            };
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(handle)) yield break;
            if (!calls.TryGetValue(handle, out var state)) calls[handle] = state = new(handle);
            if (state.Finished) yield break;
            if (index is { } slot) items[id] = slots[slot] = new(state, isOutput);
            if (item is ResponseShellCallItem shell)
            {
                if (!state.InputSent) state.Call = shell;
                if (!done && !state.Started)
                {
                    state.Started = true;
                    yield return new ToolCallStreamingStartPart { ToolCallId = handle, ToolName = ShellTool, Dynamic = true, ProviderExecuted = true };
                }
                if (done && !state.InputSent && shell.Action?.Commands is { Count: > 0 })
                {
                    yield return Input(state, shell, native: shell.Status == "completed");
                    if (state.Preview.Count > 0) yield return PreviewOutput(state);
                }
            }
            else if (done && item is ResponseShellCallOutputItem result && result.Status is "completed" or "incomplete" or "failed")
                state.Result = result;

            if (state.InputSent && state.Result is { } output)
                yield return FinalOutput(state, output);
        }

        public IEnumerable<UIMessagePart> FinishPending()
        {
            foreach (var state in calls.Values)
            {
                if (state.Finished || state.Call is not { } shell) continue; // No card for an orphan result or a local call.
                if (!state.InputSent) yield return Input(state, shell, native: false);
                yield return FinalOutput(state, state.Result);
            }
        }

        private static string Extend(string text, string? delta) => string.IsNullOrEmpty(delta) || text.Length >= PreviewLength
            ? text : text + delta[..Math.Min(delta.Length, PreviewLength - text.Length)];

        private static IEnumerable<UIMessagePart> Command(Invocation state, ResponseShellCallCommandEvent ev)
        {
            (string Text, bool Done) current = state.Commands.GetValueOrDefault(ev.CommandIndex, ("", false));
            if (current.Done) return [];
            state.Commands[ev.CommandIndex] = ev switch
            {
                ResponseShellCallCommandAdded added => (Extend("", added.Command), false),
                ResponseShellCallCommandDelta delta => (Extend(current.Text, delta.Delta), false),
                ResponseShellCallCommandDone done => (Extend("", done.Command), true),
                _ => current
            };
            // Vercel deltas are append-only JSON. Buffer later indices until the preceding command is done.
            var prefix = "{\"commands\":[";
            for (var index = 0; state.Commands.TryGetValue(index, out var cmd); index++)
            {
                var value = JsonSerializer.Serialize(cmd.Text, Web);
                prefix += (index == 0 ? "" : ",") + (cmd.Done ? value : value[..^1]);
                if (!cmd.Done) break;
            }
            if (prefix.Length == state.InputPrefix.Length || !prefix.StartsWith(state.InputPrefix, StringComparison.Ordinal)) return [];
            var suffix = prefix[state.InputPrefix.Length..];
            state.InputPrefix = prefix;
            return [new ToolCallDeltaPart { ToolCallId = state.Id, InputTextDelta = suffix }];
        }

        private static ToolCallPart Input(Invocation state, ResponseShellCallItem shell, bool native)
        {
            state.InputSent = true;
            return new ToolCallPart { ToolCallId = state.Id, ToolName = ShellTool, Dynamic = true, ProviderExecuted = true,
                Input = new { commands = shell.Action?.Commands is { Count: > 0 } commands ? commands.ToArray() : state.Commands.Values.Select(cmd => cmd.Text).ToArray(),
                    timeoutMs = shell.Action?.TimeoutMs, maxOutputLength = shell.Action?.MaxOutputLength },
                ProviderMetadata = native ? NativeShellMetadata(shell) : null };
        }

        private static Dictionary<string, Dictionary<string, object>?> NativeShellMetadata(ResponseInputItem item) =>
            ToolMetadata("openai", NativeItem, JsonSerializer.SerializeToElement(item, ResponseJson.Default));

        private static object PreviewChunks(Invocation state) => state.Preview.Select(pair =>
            new { commandIndex = pair.Key, stdout = pair.Value.Stdout, stderr = pair.Value.Stderr, outcome = pair.Value.Outcome }).ToArray();

        private static ToolOutputAvailablePart PreviewOutput(Invocation state)
        {
            state.PreviewSent = state.PreviewSize;
            return new ToolOutputAvailablePart { ToolCallId = state.Id, Dynamic = true, ProviderExecuted = true, Preliminary = true,
                Output = new { status = "in_progress", output = PreviewChunks(state) } };
        }

        private static ToolOutputAvailablePart FinalOutput(Invocation state, ResponseShellCallOutputItem? result)
        {
            state.Finished = true;
            var complete = state.Call?.Status == "completed" && result is { Status: "completed", Output.Count: > 0 };
            var status = complete ? "completed" : result?.Status == "failed" ? "failed" : "incomplete";
            var isError = !complete || result!.Output.Any(chunk => chunk?.Outcome is not ResponseShellExitOutcome { ExitCode: 0 });
            return new ToolOutputAvailablePart { ToolCallId = state.Id, Dynamic = true, ProviderExecuted = true,
                Output = new { status, isError, output = result?.Output is { Count: > 0 } output
                    ? JsonSerializer.SerializeToElement(output, ResponseJson.Default) : PreviewChunks(state) },
                ProviderMetadata = complete ? NativeShellMetadata(result!) : null };
        }
    }
}
