using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Tools;
using Streaik.Vercel.Models;
using static Streaik.Tools.AttachmentExtraction;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    // Consume this directive once, before choosing a provider adapter or opening a hosted tool loop.
    private static async Task<GatewayHostedTools.Tools> ExtractAttachmentsAsync(GatewayCall turn, GatewayHostedTools.Tools tools, object request)
    {
        if (tools.Local.OfType<ExtractionDefinition>().SingleOrDefault() is not { } definition) return tools;
        if (turn.Context.RequestServices.GetService<HostedToolsEnabled>() is null)
            throw new ContractException("Streaik hosted tools are not enabled on this gateway.", 422);
        // Keep the conversational provider active: an auxiliary model must not inherit its bearer.
        var extraction = new AttachmentExtraction(definition, turn.Model, (input, token) => RunExtractionAsync(
            new GatewayCall(turn.Context, input.Model, activateProvider: false, cancellationToken: token), input));
        async Task Replace<T>(IList<T> parts, Func<T, DecisionFilePart?> read, Func<string, T> text)
        {
            for (var i = 0; i < parts.Count; i++)
                if (read(parts[i]) is { } file) parts[i] = text(await extraction.ReplaceAsync(file, turn.Ct));
        }

        try
        {
            switch (request)
            {
                case ChatRequest ui:
                    foreach (var message in ui.Messages.Where(m => m.Role == Role.user))
                        await Replace(message.Parts, part => part is FileUIPart file ? Inline(file.Url, file.MediaType, file.Filename) : null,
                            text => new TextUIPart { Text = text });
                    break;
                case ResponseRequest responses:
                    foreach (var message in (responses.Input?.Items ?? []).OfType<ResponseInputMessage>().Where(m => m.Role == ResponseRole.User))
                    {
                        if (message.Content.Parts?.ToArray() is not { } parts) continue;
                        await Replace(parts, part => part switch
                        {
                            InputFilePart file => Inline(file.FileData, null, file.Filename, raw: true),
                            InputImagePart image => Inline(image.ImageUrl, null, null),
                            InputAudioPart audio => Inline(audio.AudioUrl, null, null),
                            InputVideoReferencePart => throw new JsonException(),
                            _ => null
                        }, text => new InputTextPart(text));
                        message.Content = new ResponseMessageContent(parts);
                    }
                    break;
                case ChatCompletionOptions chat:
                    foreach (var message in chat.Messages.Where(m => m.Role == "user"))
                    {
                        if (message.Content.Parts?.ToArray() is not { } parts) continue;
                        await Replace(parts, part => part switch
                        {
                            ChatMessageFilePart file => Inline(file.File?.FileData, null, file.File?.Filename, raw: true),
                            ChatMessageImagePart image => Inline(image.ImageUrl?.Url, null, null),
                            ChatMessageInputAudioPart audio => Inline(audio.InputAudio?.Data, $"audio/{audio.InputAudio?.Format}", null, raw: true),
                            ChatMessageUnknownContentPart => throw new JsonException(),
                            _ => null
                        }, text => new ChatMessageTextPart { Text = text });
                        message.Content = new ChatMessageContent(parts);
                    }
                    break;
                case MessagesRequest messages:
                    foreach (var message in messages.Messages.Where(m => m.Role == "user"))
                    {
                        if (message.Content.Blocks is not { } blocks) continue;
                        await Replace(blocks, block => block switch
                        {
                            { Type: "image" or "document", Source: { Type: "base64" } source } => Inline(source.Data, source.MediaType, block.Title, raw: true),
                            { Type: "document", Source: { Type: "text", Data: { } value } } =>
                                new DecisionFilePart("text/plain", new DecisionFileText(value)) { Filename = block.Title },
                            { Type: "image" or "document" or "container_upload" or "audio" or "video" } => throw new JsonException(),
                            _ => null
                        }, text => new MessageContentBlock { Type = "text", Text = text });
                    }
                    break;
                default: throw new ContractException("Unsupported attachment extraction input.");
            }
        }
        catch (JsonException) { throw new ContractException("Attachment extraction failed or the attachment was not inline.", 422); }
        return tools with { Local = tools.Local.Where(tool => tool != definition).ToArray() };
    }
}
