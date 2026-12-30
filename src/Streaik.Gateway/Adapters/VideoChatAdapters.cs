using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Providers;
using Streaik.Providers.AIHubMix;
using Streaik.Providers.Blink;
using Streaik.Providers.LTX;
using Streaik.Responses;
using Streaik.Responses.Output;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private const string VideoTool = "generate_video";

    private static readonly Lazy<HashSet<string>> RunwayVideoModels = new(() => CatalogVideoModels("runway"));
    private static readonly Lazy<HashSet<string>> VanceAIVideoModels = new(() => CatalogVideoModels("vanceai"));
    private static readonly Lazy<HashSet<string>> ViduVideoModels = new(() => CatalogVideoModels("vidu"));

    private static HashSet<string> CatalogVideoModels(string provider)
        => (Streaik.Catalog.ProviderCatalog.ReadModels(provider)?.Deserialize<Streaik.OpenAI.Models.ModelResponse>(Web)?.Data ?? [])
            .Where(model => model.Type == "video").Select(model => model.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private delegate Task<(string Id, VideoOperationCompletedResult Result)> InlineVideo(VideoRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct);
    private sealed record VideoBackend(IVideoProvider? Async, InlineVideo? Inline = null);
    private sealed record VideoTurn(string Id, VideoOperationStartResult? Started, IAsyncEnumerable<VideoOperationStatusResult> Statuses);

    private static VideoBackend? VideoRoute(GatewayCall call)
        => call.ProviderId == PerplexityProvider.Id && !PerplexityProvider.IsAgent(call.NativeModel) && PerplexityProvider.VideoModel(call.NativeModel)
            && call.Get<IModelListingProvider>() is PerplexityProvider perplexity ? new(null, perplexity.GenerateVideoAsync)
            : call.CatalogModelType == "video" && call.Get<IModelListingProvider>() is InferencePortAIProvider port ? new(null, port.GenerateVideoAsync)
            : AsyncVideoRoute(call) is { } provider ? new(provider) : null;

    private static IVideoProvider? AsyncVideoRoute(GatewayCall call)
        => (call.ProviderId, call.NativeModel) is (StorkAIProvider.Id, StorkAIProvider.SingingVideo)
            ? throw new ContractException("Use the dedicated video endpoint for StorkAI Singing Video.", 422)
            : call.CatalogModelType == "video" || call.ProviderId is "astria" or Streaik.Providers.SandAI.SandAIProvider.Id
            || (call.ProviderId, call.NativeModel) is ("lumaai", "ray-3.2") or ("json2video", "json2video") or (StorkAIProvider.Id, StorkAIProvider.TalkingPhoto) or (VoiceMakerProvider.Id, VoiceMakerProvider.Animate)
            || call.ProviderId == "agnesai" && call.NativeModel.Contains("video", StringComparison.OrdinalIgnoreCase)
            || call.ProviderId == "runway" && (RunwayVideoModels.Value.Contains(call.Model) || call.NativeModel.StartsWith("avatar/", StringComparison.OrdinalIgnoreCase))
            || call.ProviderId == SpaceXSIProvider.Id && SpaceXSIProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == TogetherProvider.Id && call.Get<IVideoProvider>() is TogetherProvider together && together.IsVideoModel(call.NativeModel)
            || call.ProviderId == "vanceai" && VanceAIVideoModels.Value.Contains(call.Model)
            || call.ProviderId == "vidu" && ViduVideoModels.Value.Contains(call.Model)
            || call.ProviderId == VidModelProvider.Id && VidModelProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == "aicc" && AICCProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == ModelsLabProvider.Id && ModelsLabProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == "ltx" && LTXProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == "byteplus" && BytePlusProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == "azerion" && AzerionProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == "alibaba" && Streaik.Providers.Alibaba.AlibabaProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == HeyGenProvider.Id && HeyGenProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == VoizumProvider.Id && VoizumProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == "aihubmix" && AIHubMixProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == "apiairforce" && ApiAirforceProvider.IsVideoModel(call.NativeModel)
            || call.Get<IVideoProvider>() is BlinkProvider blink && blink.IsVideoModel(call.NativeModel)
            || call.ProviderId == ElizaProvider.Id && call.NativeModel.Equals(ElizaProvider.DefaultVideoModel, StringComparison.OrdinalIgnoreCase)
            || call.ProviderId == FreedomGPTProvider.Id && FreedomGPTProvider.IsVideoModel(call.NativeModel)
            || call.ProviderId == ZebracatProvider.Id && ZebracatProvider.IsVideoModel(call.NativeModel)
            || call.CatalogModelType is null && call.ProviderId == Streaik.Providers.Thalam.ThalamProvider.Id
                && Streaik.Providers.Thalam.ThalamProvider.IsVideoModel(call.NativeModel)
            || call.CatalogModelType is null && call.ProviderId == "qiniu" && GatewayModelMetadata.IsQiniuVideoModel(call.NativeModel)
            || call.ProviderId == ZaiProvider.Id && ZaiProvider.IsVideoModel(call.NativeModel)
            ? call.Get<IVideoProvider>() : null;

    private static VideoBackend? GoogleVideoChatRoute(GatewayCall call, ChatRequest request)
        // Keep mixed formats on the conversational bridge; the dedicated route is video-only.
        => call.ProviderId == "google" && GoogleModelIds.IsOmni(call.NativeModel) && request.Tools?.Any() != true
            && request.ProviderMetadata?.GetValueOrDefault("google") is { } options && GoogleGeminiProvider.HasSingleChatFormat(options, "video")
            && call.Get<IVideoProvider>() is { } provider ? new(provider) : null;

    private static Task VideoViaVercelAsync(GatewayCall call, ChatRequest request, VideoBackend provider)
    {
        if (request.Tools?.Any() == true || request.ResponseFormat is not null)
            throw new ContractException("Video turns do not support tools or structured output.", 422);
        var parts = request.Messages.LastOrDefault(message => message.Role == Role.user)?.Parts ?? [];
        var video = BuildVideo(call, request.ProviderMetadata, null, parts.Select(part => part switch
        {
            TextUIPart text => ((string?)text.Text, (VideoFile?)null),
            FileUIPart file => (null, VideoInput(file.Url, file.MediaType)),
            _ => throw UnsupportedVideoPart()
        }));
        return call.WriteVercelStreamAsync(Parts());

        async IAsyncEnumerable<UIMessagePart> Parts()
        {
            var id = $"call_{Guid.NewGuid():N}";
            var (operation, started, statuses) = await StartVideoTurnAsync(call, video, provider);
            yield return new StartStepUIPart();
            yield return new ToolCallPart { ToolCallId = id, ToolName = VideoTool, Input = VideoToolInput(call, video),
                ProviderExecuted = true, Title = "Generate video", ToolMetadata = started?.ProviderMetadata };
            if (started is not null)
                yield return new ToolOutputAvailablePart { ToolCallId = id, ProviderExecuted = true, Preliminary = true,
                    Output = VideoToolResult("submitted", operation, warnings: started.Warnings), ToolMetadata = started.ProviderMetadata };
            await foreach (var status in statuses)
            {
                var final = VideoTurnFinished(provider.Async, status);
                if (status is VideoOperationErrorResult error)
                    yield return new ToolOutputErrorPart { ToolCallId = id, ProviderExecuted = true, ErrorText = error.Error, ToolMetadata = status.ProviderMetadata };
                else yield return new ToolOutputAvailablePart { ToolCallId = id, ProviderExecuted = true,
                    Preliminary = !final, Output = VideoToolResult(status.Status, operation, status), ToolMetadata = status.ProviderMetadata };
                if (final)
                    yield return new FinishUIPart { FinishReason = status is VideoOperationErrorResult ? "error" : "tool-calls",
                        MessageMetadata = new() { Model = call.Model, Timestamp = DateTimeOffset.UtcNow, Usage = new(), ProviderMetadata = status.ProviderMetadata } };
            }
        }
    }

    private static Task VideoViaChatAsync(GatewayCall call, ChatCompletionOptions request, VideoBackend provider)
    {
        if (request.Stream != true) throw new ContractException(provider.Inline is not null
            ? "This video model requires streaming Chat Completions."
            : "Video Chat Completions require streaming. Alternatively, use the video endpoint.", 422);
        if (request.Tools?.Any() == true || request.Functions?.Any() == true || request.ResponseFormat is not null || request.NumberOfChoices is > 1)
            throw new ContractException("Video turns do not support tools, structured output, or multiple choices.", 422);
        var content = (request.Messages.LastOrDefault(message => message.Role == "user") ?? throw UnsupportedVideoPart()).Content;
        var video = BuildVideo(call, request.AdditionalProperties, content.Text, (content.Parts ?? []).Select(part => part switch
        {
            ChatMessageTextPart text => ((string?)text.Text, (VideoFile?)null),
            ChatMessageImagePart image => (null, VideoInput(image.ImageUrl.Url, "image/png")),
            _ => throw UnsupportedVideoPart()
        }));
        return call.WriteChatStreamAsync(Parts());

        async IAsyncEnumerable<ChatCompletionUpdate> Parts()
        {
            var id = $"chatcmpl_{Guid.NewGuid():N}";
            var tool = $"call_{Guid.NewGuid():N}";
            var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var (operation, started, statuses) = await StartVideoTurnAsync(call, video, provider);
            yield return Chunk(new() { Name = VideoTool, Arguments = JsonSerializer.Serialize(VideoToolInput(call, video), Web) }, started?.ProviderMetadata);
            if (started is not null)
                yield return Chunk(Output(VideoToolResult("submitted", operation, warnings: started.Warnings), true), started.ProviderMetadata);
            await foreach (var status in statuses)
            {
                var failed = status is VideoOperationErrorResult;
                var final = VideoTurnFinished(provider.Async, status);
                yield return Chunk(Output(VideoToolResult(status.Status, operation, status), !final), status.ProviderMetadata);
                if (final) yield return Chunk(null, status.ProviderMetadata, failed ? "error" : "tool_calls");
            }

            ChatCompletionUpdate Chunk(ChatCompletionFunctionCallDelta? function, Dictionary<string, JsonElement>? metadata, string? finish = null)
                => new() { Id = id, Created = created, AdditionalProperties = metadata is null ? null : new() { ["metadata"] = JsonSerializer.SerializeToElement(metadata, Web) },
                    Choices = [new() { FinishReason = finish, Delta = function is null ? new() : new() { ToolCalls = [new ChatCompletionToolCallChunk
                    { Id = tool, Type = "function", Function = function, AdditionalProperties = new() { ["provider_executed"] = JsonSerializer.SerializeToElement(true) } }] } }] };

            static ChatCompletionFunctionCallDelta Output(object result, bool preliminary) => new() { Name = VideoTool,
                AdditionalProperties = new() { ["output"] = JsonSerializer.SerializeToElement(result, Web), ["preliminary"] = JsonSerializer.SerializeToElement(preliminary) } };
        }
    }

    private static Task VideoViaResponsesAsync(GatewayCall call, ResponseRequest request, VideoBackend provider)
    {
        if (request.Stream != true) throw new ContractException(provider.Inline is not null
            ? "This video model requires streaming Responses."
            : "Video Responses require streaming. Alternatively, use the video endpoint.", 422);
        if (request.Tools?.Count > 0 || request.Reasoning is not null || request.Text is not null)
            throw new ContractException("Video turns do not support tools, reasoning, or structured output.", 422);
        var content = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(message => message.Role == ResponseRole.User)?.Content;
        var video = BuildVideo(call, request.AdditionalProperties, request.Input?.Text ?? content?.Text, (content?.Parts ?? []).Select(part => part switch
        {
            InputTextPart text => ((string?)text.Text, (VideoFile?)null),
            InputImagePart { FileId: null } image => (null, VideoInput(image.ImageUrl, "image/png")),
            InputFilePart { FileId: null } file => (null, VideoInput(file.FileUrl ?? file.FileData,
                call.ProviderId == StorkAIProvider.Id ? StorkVideoInputMime(file.Filename ?? file.FileUrl) : null)),
            _ => throw UnsupportedVideoPart()
        }));
        return call.WriteResponsesStreamAsync(Parts());

        async IAsyncEnumerable<ResponseStreamPart> Parts()
        {
            var id = $"resp_{Guid.NewGuid():N}";
            var itemId = $"ctc_{Guid.NewGuid():N}";
            var outputId = $"ctco_{Guid.NewGuid():N}";
            var tool = $"call_{Guid.NewGuid():N}";
            var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var sequence = 0;
            var (operation, started, statuses) = await StartVideoTurnAsync(call, video, provider);
            var toolCall = new ResponseOutputItem<ResponseCustomToolCallItem>(new() { Id = itemId, CallId = tool, Name = VideoTool,
                Input = JsonSerializer.Serialize(VideoToolInput(call, video), Web), AdditionalProperties = new() { ["provider_executed"] = JsonSerializer.SerializeToElement(true) } });
            // Bytez returns its native inference envelope at start; completion only downloads the asset.
            var startMetadata = call.ProviderId == "bytez" ? started?.ProviderMetadata?.ToDictionary(pair => pair.Key, pair => (object?)pair.Value) : null;
            yield return new ResponseCreated { SequenceNumber = sequence++, Response = new() { Id = id, CreatedAt = created,
                Status = "in_progress", Output = [], Metadata = startMetadata } };
            yield return new ResponseOutputItemAdded { SequenceNumber = sequence++, OutputIndex = 0, Item = StreamItem(toolCall) };
            yield return new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = 0, Item = StreamItem(toolCall) };
            await foreach (var status in statuses)
            {
                if (!VideoTurnFinished(provider.Async, status)) continue;
                var failed = status is VideoOperationErrorResult;
                var output = new ResponseOutputCustomToolCallResult { Id = outputId, CallId = tool, Status = failed ? "incomplete" : "completed",
                    Output = JsonSerializer.Serialize(VideoToolResult(status.Status, operation, status), Web) };
                yield return new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = 1, Item = StreamItem(output) };
                var response = new ResponseResult { Id = id, CreatedAt = created, Status = failed ? "incomplete" : "completed", Output = [toolCall, output],
                    Metadata = status.ProviderMetadata?.ToDictionary(pair => pair.Key, pair => (object?)pair.Value) };
                if (failed) yield return new ResponseIncompleteEvent { SequenceNumber = sequence, Response = response };
                else yield return new ResponseCompleted { SequenceNumber = sequence, Response = response };
            }
        }
    }

    private static ResponseStreamItem StreamItem(ResponseOutputItem item)
        => JsonSerializer.SerializeToElement(item, ResponseJson.Default).Deserialize<ResponseStreamItem>(ResponseJson.Default)!;

    private static VideoRequest BuildVideo(GatewayCall call, Dictionary<string, JsonElement>? options, string? text, IEnumerable<(string? Text, VideoFile? File)> parts)
    {
        var input = parts.ToArray();
        var prompt = string.Join('\n', input.Select(item => item.Text).Prepend(text).Where(value => !string.IsNullOrWhiteSpace(value)));
        if (call.ProviderId is not (RendergridProvider.Id or CuddlerProvider.Id or "aderra" or "json2video" or "ltx" or "runway" or "spacexsi" or "together" or "vanceai" or "vidu" or Streaik.Providers.SandAI.SandAIProvider.Id or StorkAIProvider.Id or VoiceMakerProvider.Id)) Need(prompt, "prompt");
        // Native chat protocols can carry the same provider-scoped options inside an extension field.
        if (call.ProviderId is RendergridProvider.Id or CuddlerProvider.Id or "aderra" or "qiniu" or "spacexsi" or "together" or Streaik.Providers.SandAI.SandAIProvider.Id or StorkAIProvider.Id or FastInfraProvider.Id or PerplexityProvider.Id or InferencePortAIProvider.Id or NavyAIProvider.Id or TrueOpenProvider.Id && options?.GetValueOrDefault("providerOptions") is { ValueKind: JsonValueKind.Object } envelope
            && envelope.TryGetProperty(call.ProviderId, out var scoped))
            options = new(options) { [call.ProviderId] = scoped };
        var files = input.Select(item => item.File).OfType<VideoFile>().ToArray();
        if (call.ProviderId is CuddlerProvider.Id or RendergridProvider.Id && files.Length > 1)
            return new() { Model = call.NativeModel, Prompt = prompt, InputReferences = files, ProviderOptions = options };
        if (call.ProviderId == Streaik.Providers.SandAI.SandAIProvider.Id || files.Length > 1 && (call.ProviderId == "vidu" || call.ProviderId == "spacexsi" && files.All(file =>
            file.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true || file.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)))
            return new() { Model = call.NativeModel, Prompt = prompt, InputReferences = files, ProviderOptions = options };
        var image = files.FirstOrDefault(file => file.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true);
        return new() { Model = call.NativeModel, Prompt = prompt, Image = image, InputReferences = files.Where(file => file != image), ProviderOptions = options };
    }

    private static VideoFile VideoInput(string? data, string? mime = null)
    {
        if (data is null) throw UnsupportedVideoPart();
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && data.IndexOf(';') is > 5 and var separator)
            mime = data[5..separator];
        if (mime?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true && mime?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) != true
            && mime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true) throw UnsupportedVideoPart();
        return new() { Data = data, MediaType = mime };
    }

    private static string? StorkVideoInputMime(string? name)
    {
        var path = Uri.TryCreate(name, UriKind.Absolute, out var url) ? url.AbsolutePath : name;
        return Path.GetExtension(path)?.ToLowerInvariant() switch
        {
            ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
            ".mp3" => "audio/mpeg", ".wav" => "audio/wav", ".m4a" => "audio/mp4", ".ogg" => "audio/ogg", ".webm" => "audio/webm",
            _ => null
        };
    }

    private static async IAsyncEnumerable<VideoOperationStatusResult> PollVideoAsync(GatewayCall call, IVideoProvider provider, VideoOperationStartResult started,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(provider is FluenceProvider ? 41 : 10));
        var sand = provider is Streaik.Providers.SandAI.SandAIProvider;
        var interval = TimeSpan.FromSeconds(provider switch
        {
            Streaik.Providers.SandAI.SandAIProvider => Streaik.Providers.SandAI.SandAIProvider.PollSeconds,
            StorkAIProvider => StorkAIProvider.PollSeconds(call.NativeModel),
            FlexAIProvider => FlexAIProvider.VideoPollSeconds,
            TrueOpenProvider => TrueOpenProvider.PollSeconds,
            FastInfraProvider => FastInfraProvider.PollSeconds(call.NativeModel),
            InferwayProvider => (int)InferwayProvider.VideoPollInterval.TotalSeconds,
            _ => 2
        });
        if (provider is ZebracatProvider && ZebracatProvider.VideoWaitsForUser(started.ProviderMetadata))
        {
            yield return new VideoOperationPendingResult { ProviderMetadata = started.ProviderMetadata, Response = started.Response,
                Warnings = ZebracatProvider.VideoPauseWarnings(started.ProviderMetadata) };
            yield break;
        }
        if (MediaPollDelay(provider) is { } firstDelay) await Task.Delay(firstDelay, timeout.Token);
        else if (sand || provider is FastInfraProvider) await Task.Delay(interval, timeout.Token);
        else if (provider is ZebracatProvider && ZebracatProvider.VideoPollDelay(started.ProviderMetadata) is { } initialDelay)
            await Task.Delay(initialDelay, timeout.Token);
        while (true)
        {
            var status = await provider.GetVideoAsync(started.Operation, call.Headers, timeout.Token);
            ObserveVideoDuration(call, status);
            if (call.ProviderId == SpaceXSIProvider.Id && status is not VideoOperationPendingResult)
                status.ProviderMetadata = GatewayPricing.AttachReportedUsage(call.ProviderId, status.ProviderMetadata);
            yield return status;
            if (VideoTurnFinished(provider, status)) yield break;
            var delay = provider switch
            {
                InferwayProvider => InferwayProvider.VideoPollDelay(status),
                ZebracatProvider => ZebracatProvider.VideoPollDelay(status.ProviderMetadata),
                _ => MediaPollDelay(provider)
            };
            await Task.Delay(delay ?? interval, timeout.Token);
        }
    }

    private static async Task<VideoTurn> StartVideoTurnAsync(GatewayCall call, VideoRequest video, VideoBackend backend)
    {
        if (backend.Inline is { } generate)
        {
            var (id, result) = await generate(video, call.Headers, call.Ct);
            var usage = MediaHttp.Property(result.ProviderMetadata?.GetValueOrDefault(call.ProviderId) ?? default, "usage");
            var cost = GatewayPricing.Reported(call.ProviderId, usage);
            result.ProviderMetadata = GatewayPricing.Attach(result.ProviderMetadata, cost);
            call.ObserveUsage(usage, cost);
            return new(id, null, Complete(result));
        }
        var provider = backend.Async!;
        var references = new GatewayReferences(call, "video");
        var started = await provider.StartVideoAsync(video, call.Headers, call.Ct);
        // A chat turn reports the settled job cost, not a second charge on submission.
        if (provider is Streaik.Providers.FOTOhub.FOTOhubProvider) started.ProviderMetadata?.Remove("gateway");
        ObserveVideoStart(call, started);
        return new(ProtectVideo(call, references, started.Operation), started, PollVideoAsync(call, provider, started, call.Ct));

        static async IAsyncEnumerable<VideoOperationStatusResult> Complete(VideoOperationCompletedResult result)
        {
            await Task.CompletedTask;
            yield return result;
        }
    }

    private static bool VideoTurnFinished(IVideoProvider? provider, VideoOperationStatusResult status)
        => status is not VideoOperationPendingResult || provider is ZebracatProvider && ZebracatProvider.VideoWaitsForUser(status.ProviderMetadata);

    private static string ProtectVideo(GatewayCall call, GatewayReferences references, string operation)
        => $"{call.ProviderId}/{references.Protect(new VideoReference(operation, call.Model))}";

    private static object VideoToolInput(GatewayCall call, VideoRequest video) => new { model = call.Model, prompt = video.Prompt };

    private static object VideoToolResult(string status, string operation, VideoOperationStatusResult? result = null, IEnumerable<object>? warnings = null)
    {
        if (result is VideoOperationCompletedResult completed)
        {
            var videos = completed.Videos.ToArray();
            return new { isError = false, content = videos.Select((video, index) => new { type = "resource",
                resource = new { uri = $"video://generated/{Uri.EscapeDataString(operation)}/{index}", mimeType = video.MediaType, blob = video.Data } }),
                structuredContent = new { status, operation, videos = videos.Select((video, index) => new { index, type = "embedded-resource", mediaType = video.MediaType }) } };
        }
        return result is VideoOperationErrorResult error
            ? new { isError = true, content = new[] { new { type = "text", text = error.Error } }, structuredContent = new { status, operation, error = error.Error } }
            : new { isError = false, content = Array.Empty<object>(), structuredContent = new { status, operation, warnings = warnings ?? (result as VideoOperationPendingResult)?.Warnings ?? [] } };
    }

    private static ContractException UnsupportedVideoPart() => new("Video turns accept text and inline or URL media references.", 422);
}
