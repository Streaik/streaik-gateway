using System.Text.Json;
using Streaik.Providers;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

// These cards are presentation only. The ordered replay snapshot owns the original steps.
internal sealed class GoogleHostedActivity
{
    private readonly Dictionary<(string Tool, string Id), Call> _calls = new();

    private sealed class Call(string handle, string name)
    {
        public string Handle { get; } = handle;
        public string Name { get; } = name;
        public JsonElement Step { get; set; }
        public bool InputSent { get; set; }
        public bool OutputSent { get; set; }

        public ToolCallPart Input()
        {
            InputSent = true;
            return new() { ToolCallId = Handle, ToolName = Name, ProviderExecuted = true, Dynamic = true,
                Input = Field(Step, "arguments") is { ValueKind: JsonValueKind.Object } args ? args : new { },
                ToolMetadata = new() { [HostedToolActivity.UiMetadataKey] = JsonSerializer.SerializeToElement(true) },
                ProviderMetadata = Metadata(Step) };
        }
    }

    public IEnumerable<UIMessagePart> Parts(string messageId, JsonElement frame)
    {
        var step = Field(frame, "step");
        var type = Text(step, "type");
        if (!GoogleGeminiProvider.IsInternalToolStep(type)) yield break;
        var final = Field(frame, "final").ValueKind == JsonValueKind.True;
        if (type!.EndsWith("_call", StringComparison.Ordinal))
        {
            if (Text(step, "id") is not { Length: > 0 } id) yield break;
            var tool = type[..^5];
            if (!_calls.TryGetValue((tool, id), out var call))
            {
                var name = tool == "mcp_server_tool" ? Text(step, "name") ?? tool : tool;
                call = new($"{messageId}/google/{tool}/{id}", name);
                _calls.Add((tool, id), call);
                yield return new ToolCallStreamingStartPart { ToolCallId = call.Handle, ToolName = call.Name,
                    Dynamic = true, ProviderExecuted = true,
                    ToolMetadata = new() { [HostedToolActivity.UiMetadataKey] = JsonSerializer.SerializeToElement(true) } };
            }
            call.Step = step;
            if (final && !call.InputSent) yield return call.Input();
        }
        else if (Text(step, "call_id") is { Length: > 0 } id && _calls.TryGetValue((type[..^7], id), out var call)
            && !call.OutputSent && (final || Field(step, "result").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)))
        {
            if (!call.InputSent) yield return call.Input();
            call.OutputSent = true;
            var metadata = Metadata(step);
            if (Field(step, "is_error").ValueKind == JsonValueKind.True)
                yield return new ToolOutputErrorPart { ToolCallId = call.Handle, Dynamic = true, ProviderExecuted = true,
                    ErrorText = "Google reported that the tool failed.", ProviderMetadata = metadata };
            else
                yield return new ToolOutputAvailablePart { ToolCallId = call.Handle, Dynamic = true, ProviderExecuted = true,
                    Output = step, ProviderMetadata = metadata };
        }
    }

    private static Dictionary<string, Dictionary<string, object>?> Metadata(JsonElement step)
        => new() { ["google"] = new() { ["interactionStep"] = step } };

    private static JsonElement Field(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) ? field : default;

    private static string? Text(JsonElement element, string name)
        => Field(element, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
}
