using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

internal static partial class VercelAdapter
{
    private const string CodeInterpreterTool = "code_interpreter";

    // Interpreter status and code are streamed separately from the native item that owns the results.
    private sealed class CodeInterpreterOutput(GatewayCall call)
    {
        private sealed class Invocation
        {
            public StringBuilder Code { get; } = new();
            public bool Started { get; set; }
            public bool InputSent { get; set; }
            public bool ProgressSent { get; set; }
            public bool Finished { get; set; }
        }

        private readonly Dictionary<string, Invocation> invocations = new(StringComparer.Ordinal);

        private Invocation Get(string id)
        {
            if (!invocations.TryGetValue(id, out var state)) invocations[id] = state = new();
            return state;
        }

        public IEnumerable<UIMessagePart> Observe(ResponseStreamPart frame)
        {
            if (frame is ResponseStreamItemEvent { Item: { Type: "code_interpreter_call", Id.Length: > 0 } item })
            {
                if (frame is ResponseOutputItemDone && item.Status is "completed" or "incomplete" or "failed")
                {
                    var native = JsonSerializer.SerializeToElement(item, ResponseJson.Default).Deserialize<ResponseInputItem>(ResponseJson.Default);
                    if (native is ResponseCodeInterpreterCallItem result)
                        foreach (var part in CompleteItem(result)) yield return part;
                }
                else if (frame is ResponseOutputItemAdded)
                {
                    var state = Get(item.Id);
                    if (state.Finished || state.Started) yield break;
                    if (item.AdditionalProperties?.GetValueOrDefault("code") is { ValueKind: JsonValueKind.String } code)
                        foreach (var part in AppendCode(item.Id, state, code.GetString()!)) yield return part;
                    if (!state.Started) yield return Start(item.Id, state);
                }
                yield break;
            }

            if (frame is not ResponseToolCallStatusEvent { ItemId.Length: > 0 } status || frame is not
                (ResponseCodeInterpreterCallInProgress or ResponseCodeInterpreterCallCodeDelta or ResponseCodeInterpreterCallDone or ResponseCodeInterpreterCallInterpreting)) yield break;
            var id = status.ItemId;
            var invocation = Get(id);
            if (invocation.Finished) yield break;
            if (!invocation.Started) yield return Start(id, invocation);
            switch (status)
            {
                case ResponseCodeInterpreterCallCodeDelta { Delta.Length: > 0 } delta when !invocation.InputSent:
                    foreach (var part in AppendCode(id, invocation, delta.Delta)) yield return part;
                    break;
                case ResponseCodeInterpreterCallDone done when !invocation.InputSent:
                    yield return Input(id, invocation, done.Code ?? invocation.Code.ToString());
                    break;
                case ResponseCodeInterpreterCallInterpreting when !invocation.ProgressSent:
                    if (!invocation.InputSent) yield return Input(id, invocation, invocation.Code.ToString());
                    invocation.ProgressSent = true;
                    yield return new ToolOutputAvailablePart { ToolCallId = id, ProviderExecuted = true, Dynamic = true,
                        Preliminary = true, Output = new { status = "interpreting" } };
                    break;
            }
        }

        public IEnumerable<UIMessagePart> CompleteItem(ResponseCodeInterpreterCallItem item)
        {
            if (item.Id is not { Length: > 0 } id) yield break;
            var state = Get(id);
            if (state.Finished) yield break;
            if (!state.InputSent) yield return Input(id, state, !string.IsNullOrEmpty(item.Code) ? item.Code : state.Code.ToString());
            state.Finished = true;
            var raw = JsonSerializer.SerializeToElement<ResponseInputItem>(item, ResponseJson.Default);
            var metadata = ToolMetadata(call.ProviderId, NativeItem, raw);
            if (item is { Status: "completed", ContainerId.Length: > 0 } && GatewayContainerArtifacts.Enabled(call))
                metadata[call.ProviderId]![GatewayContainerArtifacts.ReplayKey] = GatewayContainerArtifacts.SignContainer(call, item.ContainerId);
            yield return new ToolOutputAvailablePart { ToolCallId = id, ProviderExecuted = true, Dynamic = true,
                Output = item.Status is "completed" or "failed" or "incomplete" ? raw : new { status = "incomplete" }, ProviderMetadata = metadata };
        }

        public IEnumerable<UIMessagePart> FinishPending()
        {
            foreach (var (id, state) in invocations)
            {
                if (state.Finished) continue;
                if (!state.InputSent) yield return Input(id, state, state.Code.ToString());
                state.Finished = true;
                yield return new ToolOutputAvailablePart { ToolCallId = id, ProviderExecuted = true, Dynamic = true,
                    Output = new { status = "incomplete" } };
            }
        }

        private static ToolCallStreamingStartPart Start(string id, Invocation state)
        {
            state.Started = true;
            return new ToolCallStreamingStartPart { ToolCallId = id, ToolName = CodeInterpreterTool, ProviderExecuted = true, Dynamic = true };
        }

        private static IEnumerable<UIMessagePart> AppendCode(string id, Invocation state, string code)
        {
            if (code.Length == 0) yield break;
            if (!state.Started) yield return Start(id, state);
            // Each delta contributes only the next escaped fragment of the same JSON string.
            var prefix = state.Code.Length == 0 ? "{\"code\":\"" : "";
            state.Code.Append(code);
            yield return new ToolCallDeltaPart { ToolCallId = id,
                InputTextDelta = prefix + JsonSerializer.Serialize(code, Web)[1..^1] };
        }

        private static ToolCallPart Input(string id, Invocation state, string code)
        {
            state.InputSent = true;
            state.Code.Clear();
            return new ToolCallPart { ToolCallId = id, ToolName = CodeInterpreterTool, ProviderExecuted = true, Dynamic = true, Input = new { code } };
        }
    }
}
