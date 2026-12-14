using System.Text;
using System.Text.Json;
using Streaik.Messages;
using Streaik.Providers.Interfaze;

namespace Streaik.Gateway;

// Translated routes render Interfaze's completed tasks as provider-executed MCP activity.
// Native Chat Completions is untouched, including its original tags and extension fields.
internal static class InterfazePrecontext
{
    private const string Prefix = "interfaze_precontext_";
    private static readonly JsonElement EmptyInput = JsonSerializer.SerializeToElement(new { });

    public static bool IsActivity(string? id) => id?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    public static IEnumerable<JsonElement> Tasks(JsonElement raw) => raw.ValueKind switch
    {
        JsonValueKind.Array => raw.EnumerateArray().ToArray(),
        JsonValueKind.Object => [raw],
        JsonValueKind.Undefined or JsonValueKind.Null => [],
        _ => throw new JsonException("Invalid Interfaze precontext payload.")
    };

    public static IEnumerable<MessageContentBlock> Blocks(JsonElement task)
    {
        if (task.ValueKind != JsonValueKind.Object || !task.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(name.GetString()) || !task.TryGetProperty("result", out var result))
            throw new JsonException("Interfaze precontext requires a task name and result.");
        var id = $"{Prefix}{Guid.NewGuid():N}";
        yield return new() { Type = "mcp_tool_use", Id = id, Name = name.GetString(), Input = EmptyInput, ServerName = InterfazeProvider.Id };
        yield return new() { Type = "mcp_tool_result", ToolUseId = id, Content = new MessagesContent(result.GetRawText()),
            AdditionalProperties = new() { ["interfaze"] = task } };
    }

    public readonly record struct Piece(string? Text = null, JsonElement? Task = null);

    public sealed class Parser
    {
        private const string Open = "<precontext>", Close = "</precontext>";
        private string pending = "";
        private bool inTask;

        public IEnumerable<Piece> Push(string text)
        {
            pending += text;
            while (pending.Length > 0)
            {
                if (inTask)
                {
                    if (pending.Length > 1_000_000) throw new IOException("Interfaze precontext exceeds the size limit.");
                    if (!TryTask(out var tasks)) yield break;
                    foreach (var task in tasks) yield return new(Task: task);
                    continue;
                }
                if (pending.IndexOf(Open, StringComparison.Ordinal) is >= 0 and var start)
                {
                    if (start > 0) yield return new(Text: pending[..start]);
                    pending = pending[(start + Open.Length)..];
                    inTask = true;
                    continue;
                }
                var keep = Math.Min(pending.Length, Open.Length - 1);
                while (keep > 0 && !Open.AsSpan().StartsWith(pending.AsSpan(^keep), StringComparison.Ordinal)) keep--;
                if (keep < pending.Length) yield return new(Text: pending[..(pending.Length - keep)]);
                pending = pending[(pending.Length - keep)..];
                yield break;
            }
        }

        private bool TryTask(out IEnumerable<JsonElement> tasks)
        {
            tasks = [];
            var bytes = Encoding.UTF8.GetBytes(pending.TrimStart());
            var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
            if (!JsonDocument.TryParseValue(ref reader, out var document)) return false;
            using (document)
            {
                var rest = Encoding.UTF8.GetString(bytes.AsSpan((int)reader.BytesConsumed)).TrimStart();
                if (rest.Length < Close.Length && Close.StartsWith(rest, StringComparison.Ordinal)) return false;
                if (!rest.StartsWith(Close, StringComparison.Ordinal)) throw new JsonException("Missing Interfaze precontext closing tag.");
                tasks = Tasks(document.RootElement.Clone());
                pending = rest[Close.Length..];
                inTask = false;
                return true;
            }
        }

        public IEnumerable<Piece> Finish()
        {
            if (inTask) throw new JsonException("Interfaze stream ended with incomplete precontext.");
            if (pending.Length > 0) yield return new(Text: pending);
            pending = "";
        }
    }
}
