using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;

namespace Streaik.Gateway;

// Only translated routes use this adapter. Native Chat Completions keeps its audio contract.
internal static class OpenAIAudioBridge
{
    internal const string Tool = "audio_generation";
    internal const string Provider = "openai";
    internal const string ReplayBlock = "openai_chat_audio_replay";
    private const string Prefix = "mcp_openai_audio_";
    private const int MaxBytes = 25 * 1024 * 1024;

    internal static ChatCompletionOptions? TakeOptions(Dictionary<string, JsonElement>? fields)
    {
        if (fields is null) return null;
        var audioFields = new Dictionary<string, JsonElement>();
        foreach (var name in new[] { "audio", "modalities" })
            if (fields.Remove(name, out var value)) audioFields[name] = value;
        fields.Remove(Provider, out var explicitOptions);
        foreach (var envelope in new[] { "providerMetadata", "providerOptions" })
        {
            if (!fields.TryGetValue(envelope, out var values) || values.ValueKind != JsonValueKind.Object
                || !values.TryGetProperty(Provider, out var scoped)) continue;
            fields.Remove(envelope);
            Merge(scoped);
        }
        if (explicitOptions.ValueKind != JsonValueKind.Undefined) Merge(explicitOptions);
        try { return JsonSerializer.SerializeToElement(audioFields).Deserialize<ChatCompletionOptions>(JsonSerializerOptions.Web); }
        catch (JsonException) { throw new ContractException("Invalid OpenAI Chat Completions audio options.", 422); }

        void Merge(JsonElement options)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new ContractException("OpenAI options must be an object.");
            var remaining = fields.TryGetValue(Provider, out var prior) ? prior.Deserialize<Dictionary<string, JsonElement>>()! : new();
            foreach (var field in options.EnumerateObject())
            {
                if (field.Name is "audio" or "modalities") audioFields[field.Name] = field.Value;
                else remaining[field.Name] = field.Value;
            }
            if (remaining.Count > 0) fields[Provider] = JsonSerializer.SerializeToElement(remaining);
        }
    }

    internal static string? ApplyOutputOptions(ChatCompletionOptions native, ChatCompletionOptions? audio)
    {
        native.Modalities = audio?.Modalities;
        native.Audio = audio?.Audio;
        return OutputFormat(native);
    }

    internal static string? OutputFormat(ChatCompletionOptions request)
    {
        if (request.Modalities?.Contains("audio") != true) return null;
        if (request.Audio is not { Voice: not null, Format: "wav" or "aac" or "mp3" or "flac" or "opus" or "pcm16" } audio)
            throw new ContractException("Audio output requires a voice and a supported audio format.", 422);
        if (audio.Voice is ChatCompletionBuiltInVoice builtIn && string.IsNullOrWhiteSpace(builtIn.Name)
            || audio.Voice is ChatCompletionCustomVoice custom && string.IsNullOrWhiteSpace(custom.Id))
            throw new ContractException("Audio output requires a nonempty voice name or custom voice ID.", 422);
        if (request.Stream == true && audio.Format != "pcm16")
            throw new ContractException("OpenAI Chat Completions streaming audio requires pcm16.", 422);
        if (request.NumberOfChoices > 1) throw new ContractException("Translated audio output supports one choice.", 422);
        return audio.Format;
    }

    internal static MessageContentBlock Attachment(string? url)
    {
        var index = url?.IndexOf(";base64,", StringComparison.Ordinal) ?? -1;
        if (index <= 5 || url is null || !url.StartsWith("data:", StringComparison.Ordinal)
            || ChatAttachments.ChatAudioFormat(url[5..index]) is null)
            throw new ContractException("OpenAI Chat Completions audio input requires inline WAV or MP3.", 422);
        return new() { Type = "document", Source = new() { Type = "base64", MediaType = url[5..index], Data = url[(index + 8)..] } };
    }

    internal static bool IsReceipt(string? id) => id?.StartsWith(Prefix, StringComparison.Ordinal) == true;
    internal static bool IsReceipt(string? id, string? name) => name == Tool && IsReceipt(id);

    internal static MessageContentBlock Replay(JsonElement output) => new() { Type = ReplayBlock, Data = output.GetRawText() };

    internal static (ChatMessageAudio? Reference, string? Transcript) ReadReplay(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        if (document.RootElement is { ValueKind: JsonValueKind.Object } result
            && result.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty(Provider, out var native) && native.ValueKind == JsonValueKind.Object
            && native.TryGetProperty("audio", out var audio) && audio.ValueKind == JsonValueKind.Object)
        {
            var transcript = String(audio, "transcript");
            if (String(audio, "id") is { Length: > 0 } id && audio.TryGetProperty("expires_at", out var expiry)
                && expiry.ValueKind == JsonValueKind.Number && expiry.TryGetInt64(out var expiresAt)
                && expiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return (new() { Id = id }, transcript);
            return (null, transcript);
        }
        throw new ContractException("Invalid OpenAI audio replay metadata.", 422);
    }

    private static string? String(JsonElement value, string key) => value.TryGetProperty(key, out var field)
        && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    internal static IEnumerable<MessageContentBlock> Blocks(string format, string? id, long? expiration,
        string? transcript, byte[] bytes, Dictionary<string, JsonElement>? extensions)
    {
        var native = extensions is null ? new Dictionary<string, JsonElement>() : new(extensions);
        if (id is not null) native["id"] = JsonSerializer.SerializeToElement(id);
        if (expiration is not null) native["expires_at"] = JsonSerializer.SerializeToElement(expiration);
        if (transcript is not null) native["transcript"] = JsonSerializer.SerializeToElement(transcript);
        var mimeType = format switch { "wav" or "pcm16" => "audio/wav", "mp3" => "audio/mpeg", "opus" => "audio/ogg", _ => $"audio/{format}" };
        var data = Convert.ToBase64String(format == "pcm16" ? WrapPcm(bytes) : bytes);
        var output = JsonSerializer.SerializeToElement(new
        {
            content = new[] { new { type = "audio", mimeType, data } },
            _meta = new { openai = new { audio = native, format } }
        });
        return ProtocolAdapters.AgentToolBlocks(new ResponseMcpCallItem { Id = Prefix + Guid.NewGuid().ToString("N"),
            ServerLabel = Provider, Name = Tool, Arguments = "{}", Status = "completed", Output = output });
    }

    // Both clients render WAV. Add a container header to native 24 kHz mono PCM; sample bytes are unmodified.
    private static byte[] WrapPcm(byte[] pcm)
    {
        if (pcm.Length % 2 != 0) throw new IOException("OpenAI returned incomplete PCM16 audio.");
        var wav = new byte[44 + pcm.Length];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), wav.Length - 8);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), 24000);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), 48000);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), pcm.Length);
        pcm.CopyTo(wav, 44);
        return wav;
    }

    internal sealed class StreamAudio : IDisposable
    {
        private readonly MemoryStream _bytes = new();
        private readonly StringBuilder _transcript = new();
        private readonly Dictionary<string, JsonElement> _extensions = new();
        private string? _id;
        private long? _expires;

        public void Add(ChatCompletionAudioDelta delta)
        {
            _id = delta.Id ?? _id;
            _expires = delta.ExpiresAt ?? _expires;
            _transcript.Append(delta.Transcript);
            if (_transcript.Length > MaxBytes) throw new IOException("OpenAI audio transcript is too large.");
            if (delta.AdditionalProperties is { } extra)
                foreach (var (key, value) in extra) _extensions[key] = value;
            if (delta.Data is not { Length: > 0 } data) return;
            var bytes = Decode(data);
            if (_bytes.Length + bytes.Length > MaxBytes) throw new IOException("OpenAI audio output is too large.");
            _bytes.Write(bytes);
        }

        public IEnumerable<MessageContentBlock> Finish(string format) => _bytes.Length == 0 ? []
            : Blocks(format, _id, _expires, _transcript.ToString(), _bytes.ToArray(), _extensions);

        public void Dispose() => _bytes.Dispose();
    }

    internal static byte[] Decode(string data)
    {
        if (!System.Buffers.Text.Base64.IsValid(data, out var length) || length == 0 || length > MaxBytes)
            throw new IOException("OpenAI returned invalid or oversized audio data.");
        return Convert.FromBase64String(data);
    }
}
