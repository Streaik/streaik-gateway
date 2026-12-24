using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Responses;
using Streaik.Responses.Output;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private const string LyriaTool = "audio_generation";
    private const string LyriaToolId = "mcp_google_lyria_";
    private const string LyriaMetadata = "google/lyria-4";
    private const string LyriaChatExtension = "mcp_call";

    private static bool IsLyriaChat(GatewayCall call) => call.ProviderId == "google"
        && call.NativeModel is GoogleModelIds.Lyria4 or "models/lyria-4";

    private static async Task LyriaChatAsync(GatewayCall call, JsonElement request, Protocol protocol, bool stream, bool hostedTools)
    {
        var google = call.Get<IChatBridgeProvider>() as GoogleGeminiProvider
            ?? throw new ContractException("Google Lyria is unavailable.", 422);
        var native = Field(Field(request, "providerMetadata"), "google");
        if (native.ValueKind != JsonValueKind.Object) native = Field(request, "google");
        if (hostedTools || Items(Field(request, "tools")).Any() || Items(Field(native, "tools")).Any()
            || Present(request, "thinking") || Present(request, "reasoning") || Present(request, "reasoning_effort")
            || Present(request, "responseFormat") || protocol == Protocol.Chat && Present(request, "response_format")
            || protocol == Protocol.Responses && Present(request, "text")
            || protocol == Protocol.Messages && Present(request, "output_config"))
            throw new ContractException("Lyria 4 does not support tools, thinking, or structured output.", 422);
        if (Field(request, "n") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } n
            && (n.ValueKind != JsonValueKind.Number || !n.TryGetInt32(out var count) || count != 1))
            throw new ContractException("Lyria 4 supports one result per request.", 422);

        var (parts, edit) = LyriaInput(request, protocol);
        var format = Field(native, "response_format");
        if (format.ValueKind == JsonValueKind.Undefined) format = Field(request, "response_format");
        var generation = Field(native, "generationConfig");
        if (generation.ValueKind == JsonValueKind.Undefined) generation = Field(request, "generationConfig");
        var mime = Str(Field(Field(generation, "responseFormat"), "audio"), "mimeType")
            ?? Str(format, "mime_type") ?? Items(format).Where(x => Str(x, "type") == "audio").Select(x => Str(x, "mime_type")).FirstOrDefault()
            ?? Str(Field(request, "audio"), "format");
        var wav = mime switch
        {
            "AUDIO_WAV" or "audio/wav" or "wav" => true,
            null or "AUDIO_MP3" or "audio/mpeg" or "audio/mp3" or "mp3" => false,
            _ => throw new ContractException("Lyria 4 supports MP3 or WAV output.", 422)
        };
        var song = await google.GenerateLyriaChatAsync(parts, wav, call.Ct);
        var inline = Field(song.AudioPart, "inlineData");
        var original = JsonObject.Create(song.AudioPart)!;
        original["inlineData"]!.AsObject().Remove("data");
        var meta = JsonSerializer.SerializeToElement(new Dictionary<string, JsonObject> { [LyriaMetadata] = original });
        var audio = JsonSerializer.SerializeToElement(new { type = "audio", mimeType = GoogleGeminiProvider.LyriaMime(Str(inline, "mimeType")), data = Field(inline, "data") });
        var output = JsonSerializer.SerializeToElement(new { content = new[] { audio }, _meta = meta });
        var key = Guid.NewGuid().ToString("N");
        var toolId = LyriaToolId + key;
        var args = JsonSerializer.SerializeToElement(new { edit });
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var text = string.Concat(song.Text);
        var cost = new GatewayPrice(song.Cost);
        var metadata = GatewayPricing.CostMetadata(cost);
        var hasUsage = song.InputTokens.HasValue || song.OutputTokens.HasValue;
        var messagesUsage = hasUsage ? new MessagesUsage { InputTokens = song.InputTokens, OutputTokens = song.OutputTokens } : null;
        var mcp = new ResponseMcpCallItem { Id = toolId, Name = LyriaTool, ServerLabel = "google", Arguments = args.GetRawText(),
            Status = "completed", Output = output };

        switch (protocol)
        {
            case Protocol.Vercel: await call.WriteVercelStreamAsync(Vercel()); break;
            case Protocol.Messages:
                if (stream) await call.WriteMessagesStreamAsync(Messages());
                else await call.WriteAsync(Message(true));
                break;
            case Protocol.Responses:
                if (stream) await call.WriteResponsesStreamAsync(Responses());
                else await call.WriteAsync(Response(true));
                break;
            default:
                var extras = new Dictionary<string, JsonElement> { [LyriaChatExtension] = JsonSerializer.SerializeToElement(mcp, ResponseJson.Default) };
                var usage = hasUsage ? new ChatCompletionUsage { PromptTokens = song.InputTokens ?? 0, CompletionTokens = song.OutputTokens ?? 0,
                    TotalTokens = song.InputTokens.GetValueOrDefault() + song.OutputTokens.GetValueOrDefault() } : null;
                if (stream)
                {
                    var includeUsage = Field(Field(request, "stream_options"), "include_usage").ValueKind == JsonValueKind.True;
                    await call.WriteChatStreamAsync(Completions(extras, includeUsage ? usage : null), includeUsage);
                }
                else await call.WriteAsync(new ChatCompletion { Id = "chatcmpl_" + key, Model = call.NativeModel, Created = created, Usage = usage, MetadataExtensions = metadata,
                    Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = text, AdditionalProperties = extras } }] });
                break;
        }

        async IAsyncEnumerable<UIMessagePart> Vercel()
        {
            await Task.CompletedTask;
            yield return new StartStepUIPart();
            if (text.Length > 0)
            {
                yield return new TextStartUIMessageStreamPart { Id = key };
                yield return new TextDeltaUIMessageStreamPart { Id = key, Delta = text };
                yield return new TextEndUIMessageStreamPart { Id = key };
            }
            yield return new ToolCallPart { ToolCallId = toolId, ToolName = LyriaTool, Title = "Generate music", Input = args, ProviderExecuted = true, Dynamic = true };
            yield return new ToolOutputAvailablePart { ToolCallId = toolId, Output = output, ProviderExecuted = true, Dynamic = true };
            yield return new FinishUIPart { FinishReason = "stop", MessageMetadata = new()
                { Model = call.Model, Timestamp = DateTimeOffset.UtcNow, ProviderMetadata = metadata,
                    Usage = hasUsage ? new() { PromptTokens = song.InputTokens, CompletionTokens = song.OutputTokens } : null } };
        }

        MessagesResponse Message(bool done) => new() { Id = "msg_" + key, Model = call.NativeModel, Type = "message", Role = "assistant",
            Content = done ? [.. song.Text.Select(x => new MessageContentBlock { Type = "text", Text = x }),
                new() { Type = "mcp_tool_use", Id = toolId, Name = LyriaTool, ServerName = "google", Input = args },
                new() { Type = "mcp_tool_result", ToolUseId = toolId, IsError = false,
                    Content = Field(output, "content").Deserialize<MessagesContent>(MessagesJson.Default), AdditionalProperties = new() { ["_meta"] = meta } }] : [],
            Usage = messagesUsage, StopReason = done ? "end_turn" : null, Metadata = done ? metadata : null };

        async IAsyncEnumerable<MessageStreamPart> Messages()
        {
            await Task.CompletedTask;
            yield return new() { Type = "message_start", Message = Message(false) };
            var index = 0;
            foreach (var block in Message(true).Content)
            {
                yield return new() { Type = "content_block_start", Index = index, ContentBlock = block.Type == "text" ? new() { Type = "text", Text = "" } : block };
                if (block.Text is { Length: > 0 } delta)
                    yield return new() { Type = "content_block_delta", Index = index, Delta = new() { Type = "text_delta", Text = delta } };
                yield return new() { Type = "content_block_stop", Index = index++ };
            }
            yield return new() { Type = "message_delta", Delta = new() { StopReason = "end_turn" }, Usage = messagesUsage };
            yield return new() { Type = "message_stop", Metadata = metadata };
        }

        ResponseOutputMessage TextItem(bool done) => new() { Id = "msg_" + key, Role = ResponseRole.Assistant,
            Status = done ? "completed" : "in_progress", Content = done ? [new ResponseOutputText { Text = text, Annotations = [] }] : [] };
        ResponseResult Response(bool done)
        {
            var result = new ResponseResult { Id = "resp_" + key, Model = call.NativeModel, CreatedAt = created,
                Status = done ? "completed" : "in_progress", Output = !done ? [] : text.Length == 0 ? [mcp] : [TextItem(true), mcp],
                Usage = done && hasUsage ? new ResponseUsage { InputTokens = song.InputTokens, OutputTokens = song.OutputTokens,
                    TotalTokens = song.InputTokens + song.OutputTokens } : null };
            if (done) GatewayPricing.Attach(result, cost);
            return result;
        }

        async IAsyncEnumerable<ResponseStreamPart> Responses()
        {
            await Task.CompletedTask;
            var sequence = 0;
            var index = 0;
            yield return new ResponseCreated { SequenceNumber = sequence++, Response = Response(false) };
            if (text.Length > 0)
            {
                var itemId = "msg_" + key;
                yield return new ResponseOutputItemAdded { SequenceNumber = sequence++, OutputIndex = index, Item = Item(TextItem(false)) };
                yield return new ResponseContentPartAdded { SequenceNumber = sequence++, OutputIndex = index, ItemId = itemId,
                    ContentIndex = 0, Part = new() { Type = "output_text", Text = "", Annotations = [] } };
                yield return new ResponseOutputTextDelta { SequenceNumber = sequence++, Outputindex = index, ItemId = itemId, ContentIndex = 0, Delta = text };
                yield return new ResponseOutputTextDone { SequenceNumber = sequence++, Outputindex = index, ItemId = itemId, ContentIndex = 0, Text = text };
                yield return new ResponseContentPartDone { SequenceNumber = sequence++, OutputIndex = index, ItemId = itemId,
                    ContentIndex = 0, Part = new() { Type = "output_text", Text = text, Annotations = [] } };
                yield return new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = index++, Item = Item(TextItem(true)) };
            }
            yield return new ResponseOutputItemAdded { SequenceNumber = sequence++, OutputIndex = index,
                Item = Item(new ResponseMcpCallItem { Id = toolId, Name = LyriaTool, ServerLabel = "google", Status = "in_progress" }) };
            yield return new ResponseMcpCallArgumentsDone { SequenceNumber = sequence++, OutputIndex = index, ItemId = toolId, Arguments = mcp.Arguments };
            yield return new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = index, Item = Item(mcp) };
            yield return new ResponseCompleted { SequenceNumber = sequence, Response = Response(true) };
        }

        ResponseStreamItem Item(object item) => JsonSerializer.SerializeToElement(item, item.GetType(), ResponseJson.Default)
            .Deserialize<ResponseStreamItem>(ResponseJson.Default)!;

        async IAsyncEnumerable<ChatCompletionUpdate> Completions(Dictionary<string, JsonElement> extras, ChatCompletionUsage? usage)
        {
            await Task.CompletedTask;
            yield return new() { Id = "chatcmpl_" + key, Created = created, Model = call.NativeModel,
                Choices = [new() { Index = 0, Delta = new() { Role = "assistant", Content = text } }] };
            yield return new() { Id = "chatcmpl_" + key, Created = created, Model = call.NativeModel,
                Choices = [new() { Index = 0, Delta = new() { AdditionalProperties = extras }, FinishReason = "stop" }],
                AdditionalProperties = usage is null ? GatewayPricing.AttachChat(null, cost) : null };
            if (usage is not null)
                yield return new() { Id = "chatcmpl_" + key, Created = created, Model = call.NativeModel, Choices = [], Usage = usage,
                    AdditionalProperties = GatewayPricing.AttachChat(null, cost) };
        }
    }

    private static (List<JsonElement> Parts, bool Edit) LyriaInput(JsonElement request, Protocol protocol)
    {
        var messages = Field(request, protocol == Protocol.Responses ? "input" : "messages");
        var history = Items(messages).ToArray();
        var lastUser = System.Array.FindLastIndex(history, value => Str(value, "role") == "user");
        var prompt = lastUser < 0 ? messages : Field(history[lastUser], protocol == Protocol.Vercel ? "parts" : "content");
        var parts = new List<JsonElement>();
        var audioCount = 0;
        if (prompt.ValueKind == JsonValueKind.String) AddText(prompt.GetString());
        foreach (var part in Items(prompt))
        {
            switch (Str(part, "type"))
            {
                case "text" or "input_text": AddText(Str(part, "text")); break;
                case "input_audio":
                    var audio = Field(part, "input_audio");
                    AddAudio(Str(audio, "format") switch { "wav" => "audio/wav", "mp3" => "audio/mpeg", _ => null }, Str(audio, "data"));
                    break;
                case "file": AddDataUrl(Str(part, "url") ?? Str(Field(part, "file"), "file_data")); break;
                case "input_file": AddDataUrl(Str(part, "file_data")); break;
                case "document" when Str(Field(part, "source"), "type") == "base64":
                    AddAudio(Str(Field(part, "source"), "media_type"), Str(Field(part, "source"), "data")); break;
                default: throw new ContractException("Lyria 4 accepts only text and one inline instrumental MP3 or WAV reference.", 422);
            }
        }
        if (!parts.Any(part => Str(part, "text") is not null)) throw new ContractException("Lyria 4 requires a text prompt.");

        // The docs replay the selected audio Part followed by the edit instruction, not the full timeline.
        // The latest generated result in the submitted prefix selects the version to edit.
        JsonElement receipt = default;
        for (var i = (lastUser < 0 ? history.Length : lastUser) - 1; i >= 0 && receipt.ValueKind == JsonValueKind.Undefined; i--)
        {
            var entry = history[i];
            if (protocol == Protocol.Responses && IsReceipt(entry)) { receipt = Field(entry, "output"); break; }
            if (Str(entry, "role") != "assistant") continue;
            if (protocol == Protocol.Chat && IsReceipt(Field(entry, LyriaChatExtension)))
                receipt = Field(Field(entry, LyriaChatExtension), "output");
            else if (protocol == Protocol.Vercel)
                receipt = Items(Field(entry, "parts")).Where(part => Str(part, "toolName") == LyriaTool
                    && Str(part, "state") == "output-available" && HasToolId(Str(part, "toolCallId"))
                    && Field(part, "providerExecuted").ValueKind == JsonValueKind.True).Select(part => Field(part, "output")).LastOrDefault();
            else if (protocol == Protocol.Messages)
                receipt = Items(Field(entry, "content")).LastOrDefault(part => Str(part, "type") == "mcp_tool_result" && HasToolId(Str(part, "tool_use_id")));
        }
        if (receipt.ValueKind == JsonValueKind.Undefined) return (parts, false);
        if (audioCount > 0) return (parts, false); // An explicit upload starts a different song.
        var modelPart = Field(Field(receipt, "_meta"), LyriaMetadata);
        var media = Items(Field(receipt, "content")).Where(part => Str(part, "type") == "audio").ToArray();
        var inline = Field(modelPart, "inlineData");
        if (media is not [var song] || Str(modelPart, "thoughtSignature") is not { Length: > 0 and <= GoogleGeminiProvider.LyriaSignatureLimit }
            || inline.ValueKind != JsonValueKind.Object || Present(inline, "data") || Present(modelPart, "fileData")
            || GoogleGeminiProvider.LyriaMime(Str(inline, "mimeType")) is not { } mime || mime != Str(song, "mimeType"))
            throw new ContractException("Lyria 4 edit history is missing its signed audio. Restore the original song result to edit it.", 422);
        var restored = JsonObject.Create(modelPart)!;
        restored["inlineData"]!["data"] = ValidateLyriaData(Str(song, "data"));
        parts.Insert(0, JsonSerializer.SerializeToElement(restored));
        return (parts, true);

        void AddText(string? text)
        {
            if (!string.IsNullOrWhiteSpace(text)) parts.Add(JsonSerializer.SerializeToElement(new { text }));
        }
        void AddDataUrl(string? url)
        {
            var separator = url?.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) ?? -1;
            if (url?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) != true || separator < 5)
                throw new ContractException("Lyria 4 requires inline instrumental audio, not a file URL or ID.", 422);
            AddAudio(url[5..separator], url[(separator + 8)..]);
        }
        void AddAudio(string? contentType, string? data)
        {
            if (++audioCount > 1 || GoogleGeminiProvider.LyriaMime(contentType) is not { } mime)
                throw new ContractException("Lyria 4 accepts one instrumental MP3 or WAV reference.", 422);
            parts.Add(JsonSerializer.SerializeToElement(new { inlineData = new { mimeType = mime, data = ValidateLyriaData(data) } }));
        }
    }

    private static string ValidateLyriaData(string? data)
    {
        if (data is not { Length: > 0 } || !System.Buffers.Text.Base64.IsValid(data.AsSpan(), out var size) || size == 0)
            throw new ContractException("Lyria 4 audio must contain valid base64 data.", 422);
        if (size > GoogleGeminiProvider.LyriaAudioLimit) throw new ContractException("Lyria 4 audio is too large.", 413);
        return data;
    }

    private static bool IsReceipt(JsonElement value) => Str(value, "type") == "mcp_call" && Str(value, "name") == LyriaTool
        && Str(value, "server_label") == "google" && HasToolId(Str(value, "id"));
    private static bool HasToolId(string? id) => id?.StartsWith(LyriaToolId, StringComparison.Ordinal) == true;
    private static JsonElement Field(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var result) ? result : default;
    private static string? Str(JsonElement value, string name) => Field(value, name) is { ValueKind: JsonValueKind.String } result ? result.GetString() : null;
    private static bool Present(JsonElement value, string name) => Field(value, name).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    private static IEnumerable<JsonElement> Items(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
}
