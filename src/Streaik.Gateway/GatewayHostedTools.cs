using System.Net;
using Microsoft.AspNetCore.DataProtection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Streaik.Messages;
using Streaik.Providers;
using Streaik.Providers.Anthropic;
using Streaik.Providers.OpenAI;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Tools;
using Streaik.Vercel.Models;

namespace Streaik.Gateway;

public static class GatewayHostedToolHosting
{
    /// <summary>Enables named gateway tools. Register a scoped HostedToolAccess for MCP and skill reference resolution.</summary>
    public static IServiceCollection AddStreaikHostedTools(this IServiceCollection services)
    {
        services.AddDataProtection().SetApplicationName("Streaik.Gateway");
        services.TryAddSingleton(new HostedToolsEnabled());
        services.TryAddSingleton<IMcpFormReplayStore, LocalMcpFormReplayStore>();
        return services;
    }

    /// <summary>Enables public HTTPS MCP with caller-supplied credentials, and loopback MCP for same-machine development requests.</summary>
    public static IServiceCollection AddStreaikPublicHostedTools(this IServiceCollection services)
    {
        services.AddStreaikHostedTools().AddHttpContextAccessor();
        services.TryAddScoped<HostedToolAccess>(provider => PublicMcpAccess.Create(
            provider.GetRequiredService<IHostEnvironment>().IsDevelopment()
            && provider.GetRequiredService<IHttpContextAccessor>().HttpContext is { } context && IsLoopbackRequest(context),
            allowRequestCredentials: true));
        return services;
    }

    private static bool IsLoopbackRequest(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
        if (address is null || !IPAddress.IsLoopback(address)) return false;
        // A cross-origin web page can send a request from the local browser, but does not inherit local MCP access.
        var origin = context.Request.Headers.Origin;
        return origin.Count == 0 || origin.Count == 1 && Uri.TryCreate(origin[0], UriKind.Absolute, out var url) && url.IsLoopback;
    }
}

internal sealed class HostedToolsEnabled;

internal static partial class GatewayHostedTools
{
    private const string ReservedPrefix = "streaik_";
    internal const string AnthropicHostedHistoryPurpose = "anthropic-hosted-messages-history";
    private const int MaxRounds = 12;

    internal sealed record Tools(HostedToolDefinition[] Local, McpToolDefinition[] Provider)
    {
        internal bool Any => ResourceReadDefinition.ExecutableTools(Local).Any() || Provider.Length != 0;
        internal bool HasAsync => ResourceReadDefinition.ExecutableTools(Local).Any(definition => definition is WaitToolDefinition or DeferredHostedToolDefinition { Async: true });
    }

    // Selection is a request directive, not a function in the hosted execution loop.
    internal static SelectModelDefinition? ExtractSelection(ResponseRequest request)
    {
        SelectModelDefinition? selection = null;
        request.Tools?.RemoveAll(tool =>
        {
            if (tool?.Type != SelectModelDefinition.Name) return false;
            if (tool.Extra is not { } fields || !fields.TryGetValue("name", out var name)
                || name.ValueKind != JsonValueKind.String || !name.ValueEquals(SelectModelDefinition.Name))
                throw new ContractException("The select_model tool requires matching name and type.");
            selection = ParseSelection(selection, JsonSerializer.SerializeToElement(fields.Where(field => field.Key != "name").ToDictionary()));
            return true;
        });
        if (selection is not null && request.Tools is { Count: 0 }) request.Tools = null;
        return selection;
    }

    internal static SelectModelDefinition? ExtractSelection(ChatRequest request)
    {
        SelectModelDefinition? selection = null;
        request.Tools?.RemoveAll(tool =>
        {
            var schema = tool?.InputSchema;
            if (schema?.AdditionalProperties is not { } keywords || !keywords.TryGetValue(SelectModelDefinition.Name, out var options))
                return false;
            if (tool!.Name != SelectModelDefinition.Name || schema.Type != "object"
                || keywords.Keys.Any(HostedToolsJson.IsHostedKind) || keywords.ContainsKey("x-streaik")
                || tool.AllowedCallers is not null || tool.DeferLoading is not null || tool.OutputSchema is not null)
                throw new ContractException("Use select_model as the tool name and options key in an object inputSchema.");
            selection = ParseSelection(selection, options);
            return true;
        });
        if (selection is not null && request.Tools is { Count: 0 }) request.Tools = null;
        return selection;
    }

    private static SelectModelDefinition ParseSelection(SelectModelDefinition? previous, JsonElement options)
    {
        if (previous is not null) throw new ContractException("Only one select_model tool is allowed per request.");
        try { return SelectModelDefinition.ParseOptions(options); }
        catch (JsonException) { throw new ContractException("Invalid select_model tool: models must contain at least two distinct qualified model IDs and be the only option."); }
    }

    internal static Tools Extract(ResponseRequest request)
    {
        List<HostedToolDefinition> hosted = [];
        List<McpToolDefinition> provider = [];
        request.Tools?.RemoveAll(tool =>
        {
            if (tool.Type is ExtractionDefinition.Kind or FileReadDefinition.Kind && (tool.Extra?.GetValueOrDefault("name") is not { ValueKind: JsonValueKind.String } marker
                || !marker.ValueEquals(tool.Type))) throw new ContractException($"The {tool.Type} tool requires matching name and type.");
            if (!HostedToolsJson.IsHostedKind(tool.Type) || tool.Extra?.GetValueOrDefault("name") is not { ValueKind: JsonValueKind.String } name
                || !name.ValueEquals(tool.Type)) return false;
            Add(ParseNamed(JsonSerializer.SerializeToElement(tool, ResponseJson.Default), tool.Type), hosted, provider);
            return true;
        });
        return new(hosted.ToArray(), provider.ToArray());
    }

    internal static Tools Extract(ChatRequest request)
    {
        List<HostedToolDefinition> hosted = [];
        List<McpToolDefinition> provider = [];
        request.Tools?.RemoveAll(tool =>
        {
            var schema = tool.InputSchema;
            var keywords = schema?.AdditionalProperties;
            if (keywords?.ContainsKey("x-streaik") == true)
                throw new ContractException("Use the hosted tool name as the options key inside inputSchema.");
            var markers = keywords?.Keys.Where(HostedToolsJson.IsHostedKind).ToArray() ?? [];
            if (markers.Length == 0)
            {
                if (schema is null && HostedToolsJson.IsHostedKind(tool.Name))
                    throw new ContractException("Named hosted tools must include their options inside inputSchema.");
                return false;
            }
            if (markers.Length != 1 || markers[0] != tool.Name || schema?.Type != "object")
                throw new ContractException("The hosted options key must match the tool name in an object inputSchema.");
            if (tool.AllowedCallers is not null || tool.DeferLoading is not null || tool.OutputSchema is not null)
                throw new ContractException("Put hosted caller and deferred-loading settings in the named inputSchema options object.");
            try { Add(HostedToolsJson.ParseNamedOptions(tool.Name, keywords![tool.Name]), hosted, provider); }
            catch (JsonException) { throw new ContractException($"Invalid named hosted '{tool.Name}' tool."); }
            return true;
        });
        return new(hosted.ToArray(), provider.ToArray());
    }

    private static void Add(HostedToolDefinition tool, List<HostedToolDefinition> hosted, List<McpToolDefinition> provider)
    {
        if (tool is ExtractionDefinition && hosted.Any(item => item is ExtractionDefinition))
            throw new ContractException("Use a single extraction descriptor per request.");
        if (tool is FileReadDefinition && hosted.Any(item => item is FileReadDefinition))
            throw new ContractException("Use a single file_read descriptor per request.");
        if (tool is ResourceReadDefinition read)
        {
            if (read.Execution == "server") throw new ContractException("resource_read does not support provider execution. Omit execution or use 'client'.");
            if (hosted.Any(item => item is ResourceReadDefinition)) throw new ContractException("Use a single resource_read descriptor per request.");
        }
        if (tool is McpToolDefinition { Execution: "server" } mcp) provider.Add(mcp);
        else hosted.Add(tool);
    }

    internal static void AddProviderTools(List<ResponseToolDefinition> tools, McpToolDefinition[] definitions)
    {
        var labels = tools.Where(tool => tool.Type == "mcp")
            .Select(tool => tool.Extra?.GetValueOrDefault("server_label"))
            .Where(label => label is { ValueKind: JsonValueKind.String })
            .Select(label => label!.Value.GetString()).ToHashSet(StringComparer.Ordinal);
        foreach (var descriptor in definitions)
        {
            if (!labels.Add(descriptor.ServerLabel)) throw new ContractException("Provider MCP server labels must be distinct.");
            var fields = JsonSerializer.SerializeToElement<HostedToolDefinition>(descriptor, HostedToolsJson.Options)
                .EnumerateObject().Where(property => property.Name is not ("type" or "execution"))
                .ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
            tools.Add(new ResponseToolDefinition { Type = "mcp", Extra = fields });
        }
    }

    private static HostedToolDefinition ParseNamed(JsonElement value, string name)
    {
        try { return HostedToolsJson.ParseNamed(value, name); }
        catch (JsonException) { throw new ContractException($"Invalid named hosted '{name}' tool."); }
    }

    internal sealed record Round(ResponseResult Result, IReadOnlyList<ResponseStreamPart> Events, IReadOnlyList<UIMessagePart>? Approval = null,
        ResponseInputItem? NativeAssistantTurn = null, IReadOnlySet<string>? HostedNames = null, bool HostedProgramRan = false,
        AnthropicHandoff? Handoff = null, bool AsyncApprovalPause = false, bool FormPause = false, bool MessagesPaused = false);
    internal sealed record AnthropicHandoff(List<MessageParam> Prefix, List<MessageContentBlock> Results);
    internal sealed record HostedMcpResult(ResponseMcpCallItem Item, string Receipt, JsonElement Output, string? Error);

    private static HostedToolAccess GetAccess(GatewayCall call)
    {
        var access = call.Context.RequestServices.GetService<HostedToolAccess>() ?? new HostedToolAccess();
        if (access.ResolveSkill is null)
            access = access with { ResolveSkill = (reference, ct) => StreaikGateway.DownloadHostedSkillAsync(call.Context, reference, ct) };
        if (access.ListSkills is null)
            access = access with { ListSkills = ct => StreaikGateway.DiscoverHostedSkillsAsync(call.Context, ct) };
        return access;
    }

    internal static Task<HostedToolTurn> OpenTurnAsync(GatewayCall call, HostedToolDefinition[] definitions, ToolCaller caller, bool enforceBuiltInApprovals) =>
        HostedToolFailure.RunAsync(() => HostedToolTurn.CreateAsync(definitions, caller, GetAccess(call), call.Ct,
            defaultSearchModel: call.Model, resolveSearchModel: (model, ct) => GatewayHostedSearch.ResolveAsync(call, model, ct),
            enforceBuiltInApprovals: enforceBuiltInApprovals), call.Ct);

    internal static async Task<Round> RunAsync(GatewayCall call, ResponseRequest request, HostedToolDefinition[] definitions,
        HostedMcpChatApproval? chatApproval = null, Func<HostedToolActivity, Task>? observe = null, NativeMcpApprovals? nativeApprovals = null,
        IReadOnlyList<NativeMcpApprovals.Decision>? decisions = null, Func<ResponseRequest, Task<Round>>? readRound = null,
        bool nativeProtocol = false, IEnumerable<string?>? clientFunctionNames = null, IEnumerable<string?>? clientHistoryNames = null,
        Func<HostedMcpResult, Task>? reportMcpResult = null, bool anthropicProgrammatic = false,
        IReadOnlyList<MessageParam>? anthropicHistory = null, JsonElement? anthropicContainer = null,
        IReadOnlyList<JsonElement>? anthropicClientTools = null, GatewayContainerArtifacts.Turn? artifacts = null)
    {
        var services = call.Context.RequestServices;
        if (services.GetService<HostedToolsEnabled>() is null) throw new ContractException("Streaik hosted tools are not enabled on this gateway.", 422);
        HostedMcpForms.ValidateTools(call, definitions);
        if (call.ProviderId == OpenAIProvider.Id) await GatewayContainerArtifacts.PrepareAsync(call, request);
        var initial = InputItems(request.Input);
        bool Flat(ResponseFunctionCallItem function) => function.Namespace is null
            || call.ProviderId == OpenAIProvider.Id && function.Namespace.Length == 0;
        if (chatApproval is null && initial.OfType<ResponseFunctionCallItem>().Any(f => Flat(f) && IsReserved(f.Name)))
            throw new ContractException("Hosted function history must be generated by the gateway.");
        var providerTools = (request.Tools ?? []).ToArray();
        var waitDefinitions = definitions.OfType<WaitToolDefinition>().ToArray();
        var hostedAsync = ResourceReadDefinition.ExecutableTools(definitions).OfType<DeferredHostedToolDefinition>().Any(definition => definition.Async);
        if (waitDefinitions.Length > 1 || hostedAsync && waitDefinitions.Length == 0)
            throw new ContractException("Async hosted tools require exactly one hosted Wait tool.", 422);
        var wait = waitDefinitions.SingleOrDefault();
        var anthropic = call.ProviderId == AnthropicProvider.Id;
        if (wait is not null && (call.ProviderId is not (OpenAIProvider.Id or AnthropicProvider.Id) || call.PreferChatBridge
            || anthropic && readRound is null))
            throw new ContractException("Hosted Wait requires native OpenAI Responses or Anthropic Messages.", 422);
        if (wait is not null && call.ProviderId == OpenAIProvider.Id)
        {
            request.Store = false;
            const string reasoning = "reasoning.encrypted_content";
            request.Include = [.. (request.Include ?? []).Append(reasoning).Distinct(StringComparer.Ordinal)];
        }
        var programmatic = call.ProviderId == OpenAIProvider.Id && providerTools.Any(tool => tool.Type == "programmatic_tool_calling");
        var nativeSearch = call.ProviderId == OpenAIProvider.Id && providerTools.Any(tool => tool.Type == "tool_search"
            && (tool.Extra?.GetValueOrDefault("execution") is not { ValueKind: JsonValueKind.String } execution || !execution.ValueEquals("client")));
        var hostedSearch = UsesHostedClientSearch(call, providerTools, definitions);
        var clientNamespaces = providerTools.Where(tool => tool.Type == "namespace").Select(FunctionName)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool UnclaimedScope(ResponseFunctionCallItem function) => function.Namespace is { Length: > 0 } scope && !clientNamespaces.Contains(scope);
        var clientNames = providerTools.Where(tool => tool.Type is "function" or "custom").Select(FunctionName)
            .Concat(clientFunctionNames ?? []).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (clientNames.Any(IsReserved))
            throw new ContractException("Client function names cannot use the Streaik hosted function prefix.");
        var clientHistory = (clientHistoryNames ?? []).Concat(chatApproval is null
                ? initial.OfType<ResponseFunctionCallItem>().Where(tool => Flat(tool) || nativeSearch && UnclaimedScope(tool)).Select(tool => tool.Name) : [])
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        try
        {
            await using var ownedTurn = chatApproval?.Turn is null ? await OpenTurnAsync(call, definitions, ToolCaller.Direct, !nativeProtocol) : null;
            var turn = ownedTurn ?? chatApproval!.Turn!;
            await using var asyncTools = wait is null ? null : new GatewayAsyncTools(anthropic, wait.MaxWaitSeconds ?? 600, call.Ct);
            if (asyncTools is not null && (clientNames.Contains(asyncTools.WaitName) || clientHistory.Contains(asyncTools.WaitName)
                || providerTools.Any(tool => FunctionName(tool) == asyncTools.WaitName)))
                throw new ContractException("The hosted Wait name conflicts with an existing tool.", 422);
            var programDefinitions = programmatic || anthropicProgrammatic
                ? definitions.Where(tool => tool.AllowedCallers?.Contains(ToolCaller.Programmatic) == true
                    && !(anthropicProgrammatic && tool is ToolSearchDefinition)).ToArray() : [];
            if (programDefinitions.Length != 0)
                programDefinitions = [.. programDefinitions, .. definitions.OfType<ResourceReadDefinition>()];
            await using var programTurn = programDefinitions.Length == 0 ? null :
                await OpenTurnAsync(call, programDefinitions, ToolCaller.Programmatic, !nativeProtocol);
            turn.ConfigureMcpNames(clientNames.Concat(providerTools.Select(FunctionName).OfType<string>())
                .Concat(asyncTools is null ? [] : [asyncTools.WaitName]), programTurn is null ? [] : [programTurn]);
            void CheckHostedName(string name)
            {
                if (clientNames.Contains(name)) throw new ContractException($"Client function '{name}' conflicts with a hosted function.");
                if (clientHistory.Contains(name)) throw new ContractException("Hosted function history must be generated by the gateway.");
            }
            foreach (var function in turn.Functions()) CheckHostedName(function.Name);
            List<ResponseInputItem> history = nativeApprovals?.RestoreHistory(request, initial).Items?.ToList() ?? initial;
            if (hostedSearch)
            {
                const string reasoning = "reasoning.encrypted_content";
                request.Include = [.. (request.Include ?? []).Append(reasoning).Distinct(StringComparer.Ordinal)];
            }
            var searchIds = hostedSearch ? history.OfType<ResponseToolSearchCallItem>().Where(item => item.Execution == "client")
                .Select(item => item.CallId).OfType<string>().ToHashSet(StringComparer.Ordinal) : [];
            var prefixLength = history.Count;
            var formRound = 0;
            Round FormPause(McpCallOutcome.InputRequired pending, GatewayAsyncContinuation.Frame[] frames)
            {
                var parts = HostedMcpForms.Issue(call, pending, frames, formRound);
                if (HostedMcpForms.Get(call.Context) is not { Protocol: Protocol.Vercel })
                    throw new HostedMcpFormPause(call, HostedMcpForms.Get(call.Context)!, parts);
                var result = new ResponseResult { Status = "completed", Output = [] };
                return new(result, [new ResponseCompleted { Response = result, SequenceNumber = 0 }], HostedMcpForms.VercelParts(parts), FormPause: true);
            }
            if (chatApproval?.PendingForm is { } approvedForm)
                return FormPause(approvedForm.Outcome, GatewayAsyncContinuation.Pack([approvedForm.Invocation]));
            if (await HostedMcpForms.ResumeAsync(call, turn) is { } resume)
            {
                formRound = resume.Pause.Round;
                if (resume.Outcome is McpCallOutcome.InputRequired pending) return FormPause(pending, resume.Pause.History);
                if (resume.Outcome is not McpCallOutcome.Completed done) throw HostedMcpForms.Invalid();
                history.AddRange(GatewayAsyncContinuation.Unpack(resume.Pause.History));
                history.Add(Output(resume.Pause.Operation.CallId, HostedToolOutput.Text(done.Output)));
                RelaxToolChoice(request);
            }
            var inputHash = asyncTools is null ? "" : NativeMcpApprovals.Hash(new { history = GatewayAsyncContinuation.Pack(history), anthropicHistory });
            List<ResponseMcpCallItem> completed = [];
            Dictionary<string, string> receipts = new(StringComparer.Ordinal);
            List<GatewayAsyncContinuation.Decision> asyncDecisions = chatApproval?.AsyncDecisions.ToList() ?? [];
            foreach (var decision in (decisions ?? []).Where(decision => decision.Proof.AsyncBatch is not null))
            {
                var proof = decision.Proof;
                var input = JsonSerializer.Deserialize<JsonElement>(decision.Item.Arguments!);
                asyncDecisions.Add(new(proof.AsyncBatch!, proof.AsyncTicket, new(decision.Item.Id!, proof.CallId!, proof.Server,
                    proof.EndpointBinding!, proof.Name, ToolCaller.Direct, input), decision.Approve));
            }
            if (asyncDecisions.Count > 0 && (asyncTools is null || (decisions ?? []).Any(decision => decision.Proof.AsyncBatch is null)
                || initial.Any(item => item is ResponseMcpApprovalRequestItem or ResponseMcpApprovalResponseItem)))
                throw GatewayAsyncContinuation.Invalid();
            foreach (var decision in (decisions ?? []).Where(decision => decision.Proof.AsyncBatch is null))
            {
                if (formRound != 0) continue; // A form continuation cannot re-dispatch its earlier approval.
                var proof = decision.Proof;
                var item = decision.Item;
                var arguments = item.Arguments!;
                var builtIn = HostedToolTurn.IsBuiltInApproval(proof.EndpointBinding);
                var name = builtIn ? proof.Name : proof.Function ?? HostedToolTurn.McpFunctionName("", proof.Server, proof.Name);
                if (builtIn && (name != proof.Function || proof.Server != HostedToolTurn.BuiltInServerLabel))
                    throw new ContractException("Invalid hosted built-in approval.", 403);
                CheckHostedName(name);
                var caller = proof.Caller?.Type == "program" ? ToolCaller.Programmatic : ToolCaller.Direct;
                var owner = (caller == ToolCaller.Programmatic ? programTurn : turn)
                    ?? throw new ContractException("This programmatic hosted tool is no longer enabled.", 403);
                var denied = builtIn ? "The user declined to run the hosted tool." : "The user declined to run the MCP tool.";
                JsonElement? output = null;
                if (decision.Approve)
                {
                    using var input = JsonDocument.Parse(arguments);
                    // The proof authenticates the exact call. The new turn still checks current access, including deferred tools.
                    var executed = await owner.ResumeApprovedAsync(new(item.Id!, proof.CallId!, proof.Server, proof.EndpointBinding!,
                        proof.Name, caller, input.RootElement), call.Ct);
                    if (executed is McpCallOutcome.InputRequired pending)
                    {
                        history.Add(new ResponseFunctionCallItem { CallId = proof.CallId!, Name = name, Arguments = arguments,
                            Id = proof.FunctionItemId, Namespace = proof.Namespace, Status = proof.Status, Caller = proof.Caller });
                        return FormPause(pending, GatewayAsyncContinuation.Pack(history.Skip(prefixLength)));
                    }
                    if (executed is not McpCallOutcome.Completed execution) throw new ContractException("The approved MCP call did not complete.", 502);
                    output = execution.Output;
                }
                history.Add(new ResponseFunctionCallItem { CallId = proof.CallId!, Name = name, Arguments = arguments,
                    Id = proof.FunctionItemId, Namespace = proof.Namespace, Status = proof.Status, Caller = proof.Caller });
                history.Add(Output(proof.CallId!, output is { } value ? HostedToolOutput.Text(value) : denied, proof.Caller));
                completed.Add(nativeApprovals!.Complete(new ResponseMcpCallItem { ServerLabel = proof.Server, Name = proof.Name,
                    ApprovalRequestId = item.Id, Arguments = arguments, Status = decision.Approve ? "completed" : "failed",
                    Output = output is { } resultValue ? JsonSerializer.SerializeToElement(resultValue.GetRawText()) : null,
                    Error = decision.Approve ? null : JsonSerializer.SerializeToElement(denied) }, decision, receipts));
            }
            if (turn.Instructions is { } instructions)
                request.Instructions = string.IsNullOrWhiteSpace(request.Instructions) ? instructions : $"{request.Instructions}\n\n{instructions}";
            var programOnly = programTurn?.McpContext.Where(block => !turn.McpContext.Any(direct =>
                direct.ModelContextProtocolServer.ServerLabel == block.ModelContextProtocolServer.ServerLabel)).ToArray() ?? [];
            if (programOnly.Length != 0)
                request.Instructions = string.Join("\n\n", new[] { request.Instructions, turn.McpContext.Count == 0 ? McpContextBlock.Guidance : null }
                    .Where(text => !string.IsNullOrWhiteSpace(text)).Concat(programOnly.Select(block => block.ToText())));
            call.CaptureMcpContext([.. turn.McpContext, .. programOnly]);
            // Only the host dispatches its functions. Keep client and hosted batches separate.
            request.ParallelToolCalls = false;
            List<ResponseInputItem> priorNativeOutput = [];
            List<GatewayAsyncContinuation.Publication> asyncPublications = [];
            var carriedPublications = 0;
            Dictionary<string, (string Id, string? Server, string Name, JsonElement Input, string? ApprovalId)> asyncActivities = new(StringComparer.Ordinal);
            var asyncReplay = asyncTools is not null && !nativeProtocol ? NativeMcpApprovals.HistoryProtection(call) : null;
            async Task ReportAsyncCompletion(ResponseFunctionCallItem function, GatewayAsyncTools.Execution execution)
            {
                if (!asyncActivities.Remove(function.CallId, out var entry)) return;
                if (entry.Server is not null && asyncReplay is not null)
                {
                    var item = new ResponseMcpCallItem { Id = entry.Id, ServerLabel = entry.Server, Name = entry.Name,
                        Arguments = entry.Input.GetRawText(), ApprovalRequestId = entry.ApprovalId,
                        Output = execution.Output is { } output ? JsonSerializer.SerializeToElement(HostedToolOutput.Text(output)) : null,
                        Error = execution.Error is null ? null : JsonSerializer.SerializeToElement(execution.Error),
                        Status = execution.Error is null ? "completed" : "failed" };
                    asyncPublications.Add(new(item, function.Name, execution.Output, execution.Error));
                    if (reportMcpResult is not null)
                    {
                        // A signed result is emitted once the complete provider transcript is available.
                        return;
                    }
                }
                if (observe is not null && (execution.Output is not null || execution.Error is not null))
                    await observe(new(function.Name, entry.Id, entry.Input, execution.Error is null ? execution.Output : null, execution.Error));
            }

            void RegisterActivity(ResponseFunctionCallItem function, JsonElement input, McpExecutionApproval? approval = null)
            {
                var identity = turn.McpIdentity(function.Name);
                if (approval is not null && !HostedToolTurn.IsBuiltInApproval(approval.EndpointBinding)) identity = (approval.ServerLabel, approval.ToolName);
                var server = identity?.ServerLabel;
                asyncActivities.Add(function.CallId, (server is not null && asyncReplay is not null ? NativeMcpApprovals.NewHostedId() : function.CallId,
                    server, identity?.Name ?? function.Name, input, chatApproval is null ? approval?.ApprovalId : null));
            }
            Task ReportAsyncStart(HostedToolActivity activity) => observe is null ? Task.CompletedTask
                : observe(activity with { CallId = asyncActivities[activity.CallId].Id });
            (string Key, JsonElement Input) Arguments(ResponseFunctionCallItem function, bool background) => background
                ? asyncTools!.LaunchArguments(function) : ("\0" + function.CallId, JsonSerializer.Deserialize<JsonElement>(function.Arguments));

            var hostedProgramRan = false;
            var seenAnthropicIds = (anthropicHistory ?? []).Where(message => message.Role == "assistant")
                .SelectMany(message => message.Content.Blocks ?? []).Where(block => block.Type == "tool_use")
                .Select(block => block.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (asyncDecisions.Count > 0)
            {
                var pause = GatewayAsyncContinuation.Read(call, asyncDecisions, inputHash, anthropic);
                history.AddRange(GatewayAsyncContinuation.Unpack(pause.History));
                asyncPublications.AddRange(pause.Publications);
                carriedPublications = asyncPublications.Count;
                priorNativeOutput.AddRange(history.Skip(prefixLength).Where(item => item is ResponseInputMessage { Role: ResponseRole.Assistant } || IsNativeActivity(item)));
                var byId = asyncDecisions.ToDictionary(decision => decision.Approval.CallId, StringComparer.Ordinal);
                foreach (var pending in pause.Pending)
                {
                    var function = pending.Call;
                    var decision = byId[function.CallId];
                    var (_, arguments) = Arguments(function, pending.Async);
                    if (!JsonElement.DeepEquals(arguments, decision.Approval.Input)) throw GatewayAsyncContinuation.Invalid();
                }
                asyncTools!.ReserveHistory(history.OfType<ResponseFunctionCallItem>().Where(function => function.Async == true),
                    history.OfType<ResponseFunctionCallOutputItem>());
                foreach (var pending in pause.Pending)
                {
                    var function = pending.Call;
                    var decision = byId[function.CallId];
                    var (key, arguments) = Arguments(function, pending.Async);
                    RegisterActivity(function, arguments, decision.Approval);
                    GatewayAsyncTools.Execution execution;
                    if (decision.Approved)
                        execution = await asyncTools.LaunchAsync(function, key, pending.Async && (anthropic || function.Async == true),
                            (start, token) => turn.ResumeApprovedAsync(function.Name, decision.Approval, start, token), ReportAsyncStart, ReportAsyncCompletion);
                    else
                    {
                        execution = asyncTools.Deny(function, key);
                        // A denied decision has history but never emits a dispatch notification.
                        if (chatApproval is not null && observe is not null)
                            await observe(new(function.Name, asyncActivities[function.CallId].Id, arguments));
                        await ReportAsyncCompletion(function, execution);
                    }
                    if (execution.Approval is not null) throw GatewayAsyncContinuation.Invalid();
                    if (execution.Answer is { } answer) history.Add(answer);
                }
                history.AddRange(await asyncTools.CollectAsync(pause.Wait, ReportAsyncCompletion,
                    hold: !anthropic && pause.Wait is not null, exclude: anthropic ? byId.Keys.ToHashSet(StringComparer.Ordinal) : null));
                if (anthropic)
                    foreach (var id in history.OfType<ProtocolAdapters.NativeAssistantTurn>().SelectMany(turn => turn.Blocks)
                        .Where(block => block.Type == "tool_use").Select(block => block.Id).OfType<string>()) seenAnthropicIds.Add(id);
                RelaxToolChoice(request);
            }
            var seenAsyncIds = history.OfType<ResponseFunctionCallItem>().Select(function => function.CallId).ToHashSet(StringComparer.Ordinal);
            asyncTools?.ReserveHistory(history.OfType<ResponseFunctionCallItem>().Where(function => function.Async == true), history.OfType<ResponseFunctionCallOutputItem>());
            var codeContainer = ProtocolAdapters.AnthropicContainerId(anthropicContainer);
            var codeParents = ProtocolAdapters.ResumingCodeParents(anthropicHistory, codeContainer);
            if (codeParents.Count == 0) codeContainer = null;
            var replayMessages = anthropic && nativeApprovals is not null && readRound is not null;
            var replay = !nativeProtocol && (nativeSearch || hostedSearch || programmatic && programTurn is not null || replayMessages)
                ? NativeMcpApprovals.HistoryProtection(call) : null;
            var automaticCompaction = call.ProviderId == OpenAIProvider.Id && readRound is null && OpenAICompaction.IsAutomatic(request);
            var checkpoints = request.ExecutionMetadata?.GetValueOrDefault(OpenAICompaction.CheckpointsKey) as HashSet<ResponseInputItem>
                ?? new HashSet<ResponseInputItem>(ReferenceEqualityComparer.Instance);
            for (var round = 0; round <= MaxRounds; round++)
            {
                var programFunctions = (programTurn?.Functions() ?? []).ToDictionary(f => f.Name, StringComparer.Ordinal);
                var directFunctions = turn.Functions().ToDictionary(f => f.Name, StringComparer.Ordinal);
                var functions = directFunctions.Values.Concat(programFunctions.Values.Where(f => !directFunctions.ContainsKey(f.Name))).ToArray();
                var hostedNames = functions.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var name in hostedNames) CheckHostedName(name);
                if (asyncTools is not null) hostedNames.Add(asyncTools.WaitName);
                ResponseToolDefinition Declaration(HostedFunction f)
                {
                    var tool = ProtocolAdapters.ResponseFunction(f.Name, f.Description, f.InputSchema, deferLoading: f.DeferLoading);
                    if (programFunctions.ContainsKey(f.Name)) (tool.Extra ??= [])["allowed_callers"] = JsonSerializer.SerializeToElement(
                        directFunctions.ContainsKey(f.Name) ? new[] { "direct", "programmatic" } : new[] { "programmatic" });
                    if (asyncTools is not null && !anthropic && f.Async && !programFunctions.ContainsKey(f.Name)) GatewayAsyncTools.EnableOpenAI(tool);
                    return tool;
                }
                bool SearchOnly(HostedFunction f) => hostedSearch && !nativeSearch && f.DeferLoading == true && directFunctions.ContainsKey(f.Name)
                    && !programFunctions.ContainsKey(f.Name);
                var searchCatalog = hostedSearch ? directFunctions.Values.Where(f => f.DeferLoading == true)
                    .ToDictionary(f => f.Name, Declaration, StringComparer.Ordinal) : new Dictionary<string, ResponseToolDefinition>(StringComparer.Ordinal);
                // Replay is a selection of currently allowed definitions, not a way to inject a new hosted tool or schema.
                if (hostedSearch && round == 0)
                    foreach (var item in history.OfType<ResponseToolSearchOutputItem>().Where(item => item.Execution == "client"))
                        item.Tools = ResolveSearchSelection(item.Tools.Where(tool => tool.Type == "function").Select(FunctionName), searchCatalog);
                var loaded = hostedSearch ? history.OfType<ResponseToolSearchOutputItem>().Where(item => item.Execution == "client"
                        && item.Status == "completed" && item.CallId is { } id && searchIds.Contains(id))
                    .SelectMany(item => item.Tools).Where(tool => tool.Type == "function").Select(FunctionName).OfType<string>()
                    .Where(searchCatalog.ContainsKey).ToHashSet(StringComparer.Ordinal) : [];
                request.Tools = [.. providerTools, .. functions.Where(f => !hostedSearch || f.Name != HostedToolTurn.ToolSearch && !SearchOnly(f)).Select(Declaration),
                    .. asyncTools is null ? [] : new[] { asyncTools.WaitDeclaration() }];
                // Keep the validated transcript for tool dispatch, receipt hashes and protected continuations.
                // Only shorten the upstream window, never a caller's initial native input.
                request.Input = new ResponseInput(asyncTools is null ? OpenAICompaction.Prune(history, checkpoints) : history);
                var result = await (readRound is null ? ReadRoundAsync(call, request) : readRound(request));
                // This stop is a boundary in a single Anthropic generation, not a tool round.
                if (result.MessagesPaused) return result with { HostedNames = hostedNames, HostedProgramRan = hostedProgramRan };
                // An internal round's container may not appear in the published response.
                artifacts?.ObserveRound(result.Result, result.Events);
                // A native approval response is a single upstream decision, not part of later internal tool rounds.
                if (history.RemoveAll(item => item is ResponseMcpApprovalResponseItem or ResponseMcpApprovalRequestItem) > 0)
                    history.AddRange(result.Result.OutputItems.OfType<ResponseMcpCallItem>());
                var outputItems = result.Result.OutputItems.ToArray();
                if (automaticCompaction)
                    foreach (var checkpoint in outputItems.OfType<ResponseCompactionItem>().Where(item => !string.IsNullOrEmpty(item.EncryptedContent)))
                        checkpoints.Add(checkpoint);
                if (nativeProtocol) RejectApproval(result);
                var calls = outputItems.OfType<ResponseFunctionCallItem>().ToArray();
                if (hostedSearch && outputItems.OfType<ResponseToolSearchCallItem>().Where(item => item.Execution == "client").ToArray() is { Length: > 0 } searches)
                {
                    if (round == MaxRounds || result.Result.Status != "completed" || result.Result.Error is not null
                        || searches is not [var search] || search is not { Status: "completed", CallId: { Length: > 0 } id, Arguments.ValueKind: JsonValueKind.Object }
                        || !PermitsSearch(request.ToolChoice) || !searchIds.Add(id) || calls.Length != 0
                        || outputItems.Any(item => item is ResponseToolSearchOutputItem { Execution: "client" } or ResponseCustomToolCallItem
                            or ResponseMcpApprovalRequestItem or ResponseApplyPatchCallItem))
                        throw new ContractException("The provider returned an invalid hosted tool search call.", 502);

                    var searchOutcome = await turn.InvokeAsync(HostedToolTurn.ToolSearch, id, search.Arguments, call.Ct);
                    if (searchOutcome is not McpCallOutcome.Completed match || !match.Output.TryGetProperty("selectedTools", out var selected))
                        throw new ContractException("Hosted tool search could not load tool definitions.", 502);
                    var answer = new ResponseToolSearchOutputItem { CallId = id, Execution = "client", Status = "completed",
                        Tools = ResolveSearchSelection(selected.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()), searchCatalog) };
                    var transcript = outputItems.Where(item => item is not ResponseReasoningItem { EncryptedContent: null or "" }).ToArray();
                    history.AddRange(transcript);
                    history.Add(answer);
                    priorNativeOutput.AddRange(transcript);
                    priorNativeOutput.Add(answer);
                    if (ForcedSearch(request.ToolChoice)) request.ToolChoice = "auto";
                    else RelaxToolChoice(request);
                    continue;
                }
                if (nativeProtocol && calls.Any(f => f.Namespace is not null && IsReserved(f.Name)))
                    throw new ContractException("The provider returned an unexpected hosted tool call.", 502);
                bool HostedTarget(ResponseFunctionCallItem function) => Flat(function)
                    ? hostedNames.Contains(function.Name) || IsReserved(function.Name)
                    : UnclaimedScope(function) && hostedNames.Contains(function.Name);
                // A deferred flat function can carry a search-assigned scope. The exact current
                // declaration is authoritative, never a namespace or function name from history.
                bool HostedScope(ResponseFunctionCallItem function) =>
                    (!hostedSearch || function.Name != HostedToolTurn.ToolSearch &&
                        (!directFunctions.TryGetValue(function.Name, out var direct) || !SearchOnly(direct) || loaded.Contains(function.Name)))
                    && (Flat(function) || UnclaimedScope(function) &&
                        (nativeSearch && functions.Any(tool => tool.Name == function.Name && tool.DeferLoading == true)
                            || hostedSearch && function.Namespace == function.Name && loaded.Contains(function.Name)));
                if (asyncTools is not null)
                {
                    bool AsyncLaunch(ResponseFunctionCallItem function) => directFunctions.GetValueOrDefault(function.Name)?.Async == true
                        && !programFunctions.ContainsKey(function.Name) && HostedScope(function) && HostedTarget(function);
                    bool WaitCall(ResponseFunctionCallItem function) => Flat(function) && function.Name == asyncTools.WaitName;
                    if (asyncTools.Pending || calls.Any(function => WaitCall(function) || AsyncLaunch(function)))
                    {
                        var response = result.NativeAssistantTurn as ProtocolAdapters.NativeAssistantTurn;
                        var waits = calls.Where(WaitCall).ToArray();
                        if (round == MaxRounds || result.Result.Status != "completed" || result.Result.Error is not null || waits.Length > 1 || calls.Length > 16
                            || outputItems.Any(item => item is ResponseMcpApprovalRequestItem or ResponseCustomToolCallItem)
                            || anthropic && (response is null || response.Blocks.Count == 0 || response.StopReason is not ("end_turn" or "tool_use")
                                || response.Blocks.Count(block => block.Type == "tool_use") != calls.Length
                                || response.Blocks.Any(block => block.Type is "server_tool_use" or "mcp_tool_use")))
                            throw new ContractException("This response cannot continue an async hosted tool round.", 422);
                        if (calls.Any(function => !HostedTarget(function) || !WaitCall(function) &&
                            (!HostedScope(function) || !directFunctions.ContainsKey(function.Name) || programFunctions.ContainsKey(function.Name))))
                            throw new ContractException("This route cannot hand off or mix other tool calls while handling an async hosted batch.", 422);
                        foreach (var asyncCall in calls)
                        {
                            if (asyncCall.CallId is not { Length: > 0 } || !seenAsyncIds.Add(asyncCall.CallId)
                                || !Permits(request.ToolChoice, asyncCall.Name) || asyncCall.Caller is not (null or { Type: "direct" })
                                || WaitCall(asyncCall) && asyncCall.Async == true)
                                throw new ContractException("The provider returned an unauthorized async hosted call.", 502);
                        }
                        if (anthropic && response!.Blocks.Any(block => block.Type == "tool_use"
                            && (!seenAnthropicIds.Add(block.Id!) || block.Caller is not (null or { Type: "direct" }))))
                            throw new ContractException("The provider returned an unauthorized Anthropic async hosted call.", 502);
                        var launches = calls.Where(AsyncLaunch).Select(function => (Function: function, Arguments: asyncTools.LaunchArguments(function))).ToArray();
                        asyncTools.ValidateLaunches(launches.Select(launch => launch.Arguments.Key).ToArray());
                        var synchronous = calls.Where(function => !AsyncLaunch(function) && !WaitCall(function)).Select(function =>
                            (Function: function, Input: JsonSerializer.Deserialize<JsonElement>(function.Arguments))).ToArray();
                        if (synchronous.Any(entry => entry.Input.ValueKind != JsonValueKind.Object))
                            throw new ContractException("The provider returned invalid hosted tool arguments.", 502);
                        if (waits.SingleOrDefault() is { } waitInvocation) asyncTools.ValidateWait(waitInvocation);
                        if (response is not null) history.Add(response);
                        else
                        {
                            history.AddRange(outputItems.Where(item => item is not ResponseReasoningItem { EncryptedContent: null or "" }));
                            priorNativeOutput.AddRange(outputItems.Where(item => item is ResponseInputMessage { Role: ResponseRole.Assistant } || IsNativeActivity(item)));
                        }
                        var firstResults = history.Count;
                        List<(McpExecutionApproval Approval, GatewayAsyncContinuation.Invocation Invocation)> batchApprovals = [];
                        foreach (var (functionCall, key, arguments, background) in launches.Select(launch =>
                            (launch.Function, launch.Arguments.Key, launch.Arguments.Input, true)).Concat(synchronous.Select(entry =>
                            (entry.Function, "\0" + entry.Function.CallId, entry.Input, false))))
                        {
                            RegisterActivity(functionCall, arguments);
                            var execution = await asyncTools.LaunchAsync(functionCall, key, background && (anthropic || functionCall.Async == true),
                                (start, token) => turn.InvokeAsync(functionCall.Name, functionCall.CallId, arguments, start, token), ReportAsyncStart, ReportAsyncCompletion);
                            if (execution.Answer is { } answer) history.Add(answer);
                            if (execution.Approval is { } proposal)
                            {
                                asyncActivities.Remove(functionCall.CallId);
                                batchApprovals.Add((proposal, new(functionCall, background)));
                            }
                        }
                        var waitCall = waits.SingleOrDefault();
                        if (batchApprovals.Count > 0)
                        {
                            if (nativeProtocol || chatApproval is null && nativeApprovals is null) throw ApprovalRequiresResponses();
                            // Do not carry a live job across the approval boundary. A Messages running result
                            // from this turn hasn't been sent yet; replace it with its final result before resuming.
                            var settled = await asyncTools.CollectAsync(null, ReportAsyncCompletion, hold: true, drain: true);
                            if (anthropic)
                                for (var i = history.Count - 1; i >= firstResults; i--)
                                    if (history[i] is ResponseFunctionCallOutputItem { Status: "running" }) history.RemoveAt(i);
                            history.AddRange(settled);
                            if (reportMcpResult is not null && observe is not null)
                                foreach (var publication in asyncPublications.Skip(carriedPublications))
                                    await observe(new(publication.Function, publication.Item.Id!, JsonSerializer.Deserialize<JsonElement>(publication.Item.Arguments!),
                                        publication.Error is null ? publication.Output : null, publication.Error));
                            var batch = Guid.NewGuid().ToString("N");
                            var ticket = GatewayAsyncContinuation.Protect(call, new(batch, call.NativeModel, inputHash,
                                GatewayAsyncContinuation.Pack(history.Skip(prefixLength)), batchApprovals.Select(item => item.Invocation).ToArray(),
                                waitCall, anthropic, asyncPublications.ToArray()));
                            result.Result.Output = [];
                            var pausedBatch = new Round(result.Result, request.Stream == true ? [new ResponseCompleted { Response = result.Result, SequenceNumber = 0 }] : [],
                                HostedNames: hostedNames, AsyncApprovalPause: true);
                            if (chatApproval is not null)
                                return pausedBatch with { Approval = batchApprovals.SelectMany((item, i) =>
                                    chatApproval.IssueAsyncBatch(item.Approval, batch, i == 0 ? ticket : null)).ToArray() };
                            var publicItems = batchApprovals.Select(item => new ResponseMcpApprovalRequestItem { Id = NativeMcpApprovals.PendingId(item.Approval),
                                ServerLabel = item.Approval.ServerLabel, Name = item.Approval.ToolName, Arguments = item.Approval.Input.GetRawText() }).ToArray();
                            nativeApprovals!.ObserveAsyncBatch(result.Result, batchApprovals.Select(item => (item.Approval, item.Invocation.Call)).ToArray(), batch, ticket);
                            return WithMcpItems(pausedBatch, publicItems);
                        }
                        var answers = await asyncTools.CollectAsync(waitCall, ReportAsyncCompletion,
                            hold: calls.Length == 0 || waits.Length == 1 && (!anthropic || calls.Length == 1)
                                || !anthropic && synchronous.Length == 0, drain: calls.Length == 0,
                            exclude: anthropic ? launches.Select(launch => launch.Function.CallId).ToHashSet(StringComparer.Ordinal) : null);
                        if (anthropic) history.InsertRange(firstResults, answers);
                        else history.AddRange(answers);
                        RelaxToolChoice(request);
                        continue;
                    }
                }
                if (call.ProviderId == "anthropic" && result.NativeAssistantTurn is ProtocolAdapters.NativeAssistantTurn native)
                {
                    static bool FromCode(MessageContentBlock block) => block.Type == "tool_use" && AnthropicProvider.IsProgrammaticCaller(block.Caller?.Type);
                    var nativeCalls = native.Blocks.Where(block => block.Type == "tool_use").ToArray();
                    var hasProgramCall = nativeCalls.Any(FromCode);
                    var hasHostedCall = calls.Any(HostedTarget);
                    if (hasHostedCall && nativeCalls.Any(block => block.Caller is not (null or { Type: "direct" }) && !FromCode(block)))
                        throw new ContractException("The Anthropic provider returned an unsupported caller for a hosted batch.", 502);
                    if (hostedProgramRan && native.StopReason == "pause_turn")
                        throw new ContractException("An Anthropic program started by the gateway cannot pause for external continuation.", 422);
                    if (native.Container?.Id is { Length: > 0 } container && container != codeContainer)
                    {
                        codeParents.Clear();
                        codeContainer = container;
                    }
                    if (hasHostedCall && (hasProgramCall || hostedProgramRan || anthropicProgrammatic && calls.Length > 1)
                        || nativeCalls.Length > 0 && (hostedProgramRan || anthropicClientTools is not null && hasProgramCall && history.Count > 0))
                    {
                        var handoff = calls.Any(function => !HostedTarget(function));
                        if (handoff && anthropicClientTools is null)
                            throw new ContractException("An Anthropic tool batch cannot mix client and gateway-hosted calls or hand off a hosted program on this route.", 422);
                        if (!anthropicProgrammatic || round == MaxRounds || calls.Length is 0 or > 16 || nativeCalls.Length != calls.Length
                            || native.StopReason != "tool_use" || result.Result.Status != "completed" || result.Result.Error is not null
                            || hasProgramCall && native.Container?.Id is not { Length: > 0 })
                            throw new ContractException("Invalid Anthropic hosted tool batch.", 502);

                        var batch = new List<(MessageContentBlock Block, HostedToolTurn Owner)>();
                        ContractException UnauthorizedCall(string reason)
                        {
                            services.GetService<ILogger<HostedToolsEnabled>>()?.LogWarning(
                                "Rejected Anthropic hosted batch before dispatch ({Reason}); request {TraceId}.", reason, call.Context.TraceIdentifier);
                            return new ContractException("The Anthropic provider returned an unauthorized hosted tool call.", 502);
                        }
                        foreach (var block in native.Blocks)
                        {
                            ProtocolAdapters.TrackCodeParent(codeParents, block);
                            if (block.Type != "tool_use") continue;
                            var fromCode = FromCode(block);
                            if (block.Id is not { Length: > 0 } id || block.Name is not { Length: > 0 } name
                                || !seenAnthropicIds.Add(id)) throw UnauthorizedCall("invalid-or-duplicate-call-id");
                            if (block.Input?.ValueKind != JsonValueKind.Object) throw UnauthorizedCall("invalid-input-kind");
                            if (!Permits(request.ToolChoice, name)) throw UnauthorizedCall("tool-choice");
                            if (fromCode ? block.Caller?.ToolId is not { } callerId || !codeParents.Contains(callerId)
                                : block.Caller is not (null or { Type: "direct" })) throw UnauthorizedCall("caller-link");
                            if (!hostedNames.Contains(name) && !IsReserved(name))
                            {
                                if (anthropicClientTools?.Any(tool => ProtocolAdapters.PermitsAnthropicFunction(tool, block)) != true)
                                    throw UnauthorizedCall("client-tool-not-declared-for-caller");
                                continue;
                            }
                            var owner = fromCode ? programTurn : turn;
                            if (owner?.Owns(name) != true) throw UnauthorizedCall("hosted-tool-not-declared-for-caller");
                            batch.Add((block, owner));
                        }
                        AnthropicHandoff? handoffHistory = null;
                        if (handoff)
                        {
                            // Check that the caller can carry authenticated history before invoking a hosted tool.
                            _ = new GatewayReferences(call, AnthropicHostedHistoryPurpose);
                            handoffHistory = new(ProtocolAdapters.HostedMessagesPrefix(history, request.Tools), []);
                        }
                        // Check the whole batch and its caller links before dispatch. Per-tool authorization still runs on every invocation.
                        history.Add(native);
                        foreach (var (block, owner) in batch)
                        {
                            var batchOutcome = await (observe is null
                                ? owner.InvokeAsync(block.Name!, block.Id!, block.Input!.Value, call.Ct)
                                : owner.InvokeAsync(block.Name!, block.Id!, block.Input!.Value, observe, call.Ct));
                            if (batchOutcome is not McpCallOutcome.Completed execution)
                                throw new ContractException("This Anthropic hosted batch requires approval and cannot continue within this request.", 422);
                            var output = Output(block.Id!, HostedToolOutput.Text(execution.Output), null);
                            if (execution.Output.ValueKind == JsonValueKind.Object && execution.Output.TryGetProperty("isError", out var failed)
                                && failed.ValueKind == JsonValueKind.True) output.Status = "failed";
                            history.Add(output);
                            handoffHistory?.Results.Add(new() { Type = "tool_result", ToolUseId = block.Id,
                                Content = new MessagesContent(output.Output), IsError = output.Status == "failed" ? true : null });
                        }
                        if (handoffHistory is not null) return result with { HostedNames = hostedNames, Handoff = handoffHistory };
                        hostedProgramRan |= hasProgramCall;
                        if (request.ToolChoice is "required" || request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } required && required.ValueEquals("required"))
                            request.ToolChoice = "auto";
                        continue;
                    }
                    if (!hasHostedCall && hasProgramCall && anthropicClientTools is not null
                        && nativeCalls.Any(block => !anthropicClientTools.Any(tool => ProtocolAdapters.PermitsAnthropicFunction(tool, block))))
                        throw new ContractException("The Anthropic provider returned an unauthorized tool call.", 502);
                    foreach (var block in native.Blocks) ProtocolAdapters.TrackCodeParent(codeParents, block);
                    if (hostedProgramRan && calls.Any(function => !HostedTarget(function)))
                        throw new ContractException("An Anthropic program started by the gateway cannot be handed off on this route.", 422);
                    // The client sees only the last native assistant turn. Carry earlier
                    // provider rounds and their results even for ordinary direct hosted calls.
                    if (!hasHostedCall && anthropicClientTools is not null && native.Blocks.Count > 0
                        && history.Skip(prefixLength).Any(item => item is ProtocolAdapters.NativeAssistantTurn)
                        && (native.StopReason is "end_turn" or "stop_sequence" || native.StopReason == "tool_use" && calls.Length != 0))
                    {
                        // Replay completed hosted rounds when the caller has a stable protection scope.
                        // Hosts without one can still run hosted-only batches, but cannot export protected history.
                        try
                        {
                            _ = new GatewayReferences(call, AnthropicHostedHistoryPurpose);
                            result = result with { Handoff = new(ProtocolAdapters.HostedMessagesPrefix(history.Skip(prefixLength), request.Tools), []) };
                        }
                        catch (ContractException error) when (error.Status is 403 or 501) { }
                        catch (ProviderCredentialException) { }
                    }
                }
                if (!calls.Any(HostedTarget))
                {
                    if (asyncReplay is not null && asyncPublications.Count > 0)
                    {
                        // API Chat may resume in a fresh assistant message. Do not emit output for a
                        // card in an older message; the new anchor carries that work in the transcript.
                        var published = reportMcpResult is null ? asyncPublications : asyncPublications.Skip(carriedPublications).ToList();
                        if (published.Count == 0 && reportMcpResult is not null && observe is not null)
                        {
                            var anchor = asyncPublications[0];
                            await observe(new(anchor.Function, anchor.Item.Id!, JsonSerializer.Deserialize<JsonElement>(anchor.Item.Arguments!)));
                            published.Add(anchor);
                        }
                        NativeMcpApprovals.RecordAsyncHistory(call, asyncReplay, published, history.Skip(prefixLength), receipts);
                        priorNativeOutput.AddRange(published.Select(publication => publication.Item));
                        if (reportMcpResult is not null)
                            foreach (var publication in published)
                                await reportMcpResult(new(publication.Item, receipts[publication.Item.Id!],
                                    publication.Output ?? JsonSerializer.SerializeToElement(publication.Error), publication.Error));
                        if (anthropic && chatApproval is not null)
                            result = result with { Handoff = new(ProtocolAdapters.HostedMessagesPrefix(history.Skip(prefixLength), request.Tools), []) };
                    }
                    nativeApprovals?.Observe(result.Result);
                    NativeMcpApprovals.AttachHistory(result.Result, receipts);
                    return WithPriorNativeOutput(WithMcpItems(result with { HostedNames = hostedNames, HostedProgramRan = hostedProgramRan }, completed), priorNativeOutput);
                }
                var function = calls[0];
                var programCall = function.Caller?.Type == "program";
                var ownerTurn = programCall ? programTurn : turn;
                if (round == MaxRounds || result.Result.Status != "completed" || result.Result.Error is not null || calls.Length != 1
                    || !HostedScope(function) || ownerTurn?.Owns(function.Name) != true || string.IsNullOrEmpty(function.CallId) || !Permits(request.ToolChoice, function.Name)
                    || call.ProviderId == AnthropicProvider.Id && !seenAnthropicIds.Add(function.CallId)
                    || outputItems.OfType<ResponseMcpApprovalRequestItem>().Any())
                    throw new ContractException("The provider returned an unexpected hosted tool call.", 502);
                if (programCall && (replay is null || string.IsNullOrEmpty(function.Caller!.CallerId) ||
                    !history.Concat(outputItems).OfType<ResponseProgramItem>().Any(program => program.CallId == function.Caller.CallerId)))
                    throw new ContractException("The hosted tool call is missing authenticated program replay context.", 502);
                using var input = JsonDocument.Parse(function.Arguments);
                // Give the synthetic result and its live chat card the same ID. Native Responses
                // keeps the opt-in activity events independent of its terminal output.
                var mcp = replay is not null ? ownerTurn.McpIdentity(function.Name) : null;
                if (programCall || replayMessages && result.NativeAssistantTurn is ProtocolAdapters.NativeAssistantTurn)
                    mcp ??= ("streaik", function.Name);
                var replayId = mcp is not null ? NativeMcpApprovals.NewHostedId() : null;
                string? activityError = null;
                var activityStarted = false;
                async Task ObserveExecution(HostedToolActivity activity)
                {
                    activityError = activity.Error;
                    if (observe is null) return;
                    if (reportMcpResult is null) await observe(replayMessages ? activity with { CallId = replayId! } : activity);
                    else if (activity.Output is null && activity.Error is null)
                    {
                        await observe(activity with { CallId = replayId! });
                        activityStarted = true;
                    }
                }
                Func<HostedToolActivity, Task>? activityObserver = replayId is not null ? ObserveExecution : observe;
                McpCallOutcome outcome;
                try
                {
                    outcome = await (activityObserver is null
                        ? ownerTurn.InvokeAsync(function.Name, function.CallId, input.RootElement, call.Ct)
                        : ownerTurn.InvokeAsync(function.Name, function.CallId, input.RootElement, activityObserver, call.Ct));
                }
                catch (UnauthorizedAccessException) when (nativeProtocol && definitions.OfType<McpToolDefinition>().Any(tool => tool.RequireApproval is McpApprovalPolicy.Never))
                {
                    // A host can require approval even when the descriptor forbids prompting for it.
                    throw new ContractException("The host did not authorize this hosted tool operation. If approval is required, use /v1/responses with an approval-enabled descriptor.", 403);
                }
                catch (Exception error) when (replayId is not null && reportMcpResult is not null && observe is not null && !call.Ct.IsCancellationRequested)
                {
                    if (activityStarted)
                        await observe(new HostedToolActivity(function.Name, replayId, input.RootElement, Error: activityError
                            ?? (error is HostedToolFailure failure ? failure.Message : "The hosted tool could not complete.")));
                    throw;
                }
                if (result.NativeAssistantTurn is { } assistant) history.Add(assistant);
                else if (call.ProviderId == OpenAIProvider.Id)
                {
                    var hostedShell = outputItems.OfType<ResponseShellCallItem>()
                        .Where(item => item.Environment?.Type is "container_reference" or "container_auto")
                        .Select(item => item.CallId).ToHashSet(StringComparer.Ordinal);
                    bool NativeActivity(ResponseInputItem item) => IsNativeActivity(item) || programmatic && (item is
                        ResponseCodeInterpreterCallItem { Caller.Type: "program" } || item is ResponseShellCallItem shell && hostedShell.Contains(shell.CallId)
                        || item is ResponseShellCallOutputItem shellOutput && hostedShell.Contains(shellOutput.CallId));
                    priorNativeOutput.AddRange(outputItems.Where(item => item is ResponseCompactionItem or ResponseConfigurationUpdateItem
                        || !nativeProtocol && (NativeActivity(item) || replayId is not null
                            && item is ResponseReasoningItem { Id: { Length: > 0 }, EncryptedContent.Length: > 0 })));
                    history.AddRange(outputItems.Where(item => NativeActivity(item) || item is ResponseInputMessage
                        or ResponseReasoningItem { EncryptedContent.Length: > 0 } || ReferenceEquals(item, function)));
                }
                else if (nativeProtocol)
                    history.AddRange(outputItems.Where(item => item is ResponseReasoningItem or ResponseInputMessage or ResponseMcpListToolsItem
                        or ResponseMcpCallItem or ResponseToolSearchCallItem or ResponseToolSearchOutputItem || ReferenceEquals(item, function)));
                else if (call.ProviderId is "deepseek" or "together")
                {
                    // These native Responses APIs accept the preceding reasoning items as inline history.
                    history.AddRange(outputItems.Where(item => item is ResponseReasoningItem or ResponseInputMessage || ReferenceEquals(item, function)));
                }
                else
                {
                    history.AddRange(outputItems.Where(item => item is ResponseInputMessage or ResponseToolSearchCallItem
                        or ResponseToolSearchOutputItem || ReferenceEquals(item, function)));
                }
                if (outcome is McpCallOutcome.InputRequired form)
                    return FormPause(form, GatewayAsyncContinuation.Pack(history.Skip(prefixLength)));
                if (outcome is McpCallOutcome.Completed done)
                {
                    var resultOutput = HostedToolOutput.Text(done.Output);
                    var output = Output(function.CallId, resultOutput, function.Caller);
                    if (anthropic && done.Output.ValueKind == JsonValueKind.Object
                        && done.Output.TryGetProperty("isError", out var failed) && failed.ValueKind == JsonValueKind.True)
                        output.Status = "failed";
                    history.Add(output);
                    if (replayId is not null && mcp is { } identity)
                    {
                        var transcript = replayMessages && result.NativeAssistantTurn is ProtocolAdapters.NativeAssistantTurn roundTurn
                            ? GatewayAsyncContinuation.Pack([roundTurn, output]) : null;
                        var item = NativeMcpApprovals.RecordExecution(call, replay!, replayId, identity.ServerLabel, identity.Name,
                            function, resultOutput, activityError, receipts, transcript);
                        priorNativeOutput.Add(item);
                        if (reportMcpResult is not null) await reportMcpResult(new(item, receipts[replayId], done.Output, activityError));
                    }
                    // This request's required tool choice has been satisfied by the hidden invocation.
                    if ((nativeProtocol || programCall) && request.ToolChoice is "required") request.ToolChoice = "auto";
                    continue;
                }
                if (outcome is not McpCallOutcome.ApprovalRequired { Approval: var approval })
                    throw new ContractException("Unexpected hosted MCP approval data.", 502);
                if (chatApproval is not null)
                {
                    if (programCall) throw new ContractException("This programmatic tool requires approval on the native Responses route.", 422);
                    var parts = chatApproval.Issue(approval);
                    result.Result.Output = outputItems.Where(item => !ReferenceEquals(item, function)).ToArray();
                    return WithPriorNativeOutput(new(result.Result, [new ResponseCompleted { Response = result.Result, SequenceNumber = 0 }],
                        parts, HostedNames: hostedNames), priorNativeOutput);
                }
                if (nativeProtocol) throw ApprovalRequiresResponses();
                if (nativeApprovals is null) throw new ContractException("MCP execution approval is unavailable.", 422);
                var pending = new ResponseMcpApprovalRequestItem { Id = NativeMcpApprovals.PendingId(approval), ServerLabel = approval.ServerLabel,
                    Name = approval.ToolName, Arguments = function.Arguments };
                var index = Array.IndexOf(outputItems, function);
                result.Result.Output = outputItems.Where(item => !ReferenceEquals(item, function)).ToArray();
                var safeEvents = result.Events.Where(part => part is not ResponseStreamIndexedPart { OutputIndex: var itemIndex } || itemIndex != index).ToArray();
                var paused = WithMcpItems(result with { Events = safeEvents }, [.. completed, pending]);
                nativeApprovals.Observe(paused.Result, approval, function.Name, function);
                NativeMcpApprovals.AttachHistory(paused.Result, receipts);
                return WithPriorNativeOutput(paused, priorNativeOutput);
            }
            throw new ContractException("The hosted tool round limit was reached.", 502);
        }
        catch (UnauthorizedAccessException) { throw new ContractException("The host did not authorize this hosted tool operation.", 403); }
        catch (InvalidDataException) { throw new ContractException("Invalid hosted tool data.", 422); }
    }

    private static bool IsNativeActivity(ResponseInputItem item) => item is
        ResponseProgramItem or ResponseProgramOutputItem or ResponseCompactionItem or ResponseConfigurationUpdateItem or
        ResponseToolSearchCallItem { Execution: "server", Status: "completed" } or
        ResponseToolSearchOutputItem { Execution: "server", Status: "completed" } ||
        item is ResponseMcpListToolsItem { ServerLabel: { Length: > 0 } server } && server != "streaik" ||
        item is ResponseMcpCallItem { ApprovalRequestId: null, ServerLabel: { Length: > 0 } label } mcp && label != "streaik"
            && !NativeMcpApprovals.IsHostedHistoryId(mcp.Id);

    internal static string? ActivityId(ResponseInputItem item) => item switch
    {
        ResponseToolSearchCallItem value => value.Id, ResponseToolSearchOutputItem value => value.Id,
        ResponseProgramItem value => value.Id, ResponseProgramOutputItem value => value.Id,
        ResponseCompactionItem value => value.Id, ResponseConfigurationUpdateItem value => value.Id,
        ResponseCodeInterpreterCallItem value => value.Id, ResponseShellCallItem value => value.Id, ResponseShellCallOutputItem value => value.Id,
        ResponseMcpListToolsItem value => value.Id, ResponseMcpCallItem value => value.Id, ResponseReasoningItem value => value.Id,
        ResponseInputMessage value => value.Id, _ => null
    };

    private static Round WithPriorNativeOutput(Round round, List<ResponseInputItem> previous)
    {
        if (previous.Count == 0) return round;
        var seen = round.Result.OutputItems.Select(ActivityId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var added = previous.Where(item => ActivityId(item) is not { } id || seen.Add(id)).ToArray();
        if (added.Length == 0) return round;
        round.Result.Output = [.. added, .. round.Result.Output];
        if (round.Events.Count == 0) return round;

        // The published answer has one Responses envelope. Keep native item order and
        // shift final-round indices; never publish the gateway's internal function calls.
        var events = new List<ResponseStreamPart>();
        var inserted = false;
        foreach (var part in round.Events)
        {
            if (!inserted && part is ResponseCreated or ResponseQueuedEvent or ResponseInProgress)
            {
                events.Add(part);
                continue;
            }
            var raw = JsonSerializer.SerializeToNode(part, ResponseJson.Default)!.AsObject();
            var sequence = (int?)raw["sequence_number"] ?? 0;
            if (!inserted)
            {
                for (var index = 0; index < added.Length; index++)
                {
                    var item = JsonSerializer.SerializeToElement(added[index], ResponseJson.Default).Deserialize<ResponseStreamItem>(ResponseJson.Default)!;
                    events.Add(new ResponseOutputItemAdded { Item = item, OutputIndex = index, SequenceNumber = sequence++ });
                    events.Add(new ResponseOutputItemDone { Item = item, OutputIndex = index, SequenceNumber = sequence++ });
                }
                inserted = true;
            }
            if (raw["output_index"] is JsonValue outputIndex && outputIndex.TryGetValue<int>(out var value)) raw["output_index"] = value + added.Length;
            if (raw["sequence_number"] is JsonValue number && number.TryGetValue<int>(out var original)) raw["sequence_number"] = original + 2 * added.Length;
            events.Add(raw.Deserialize<ResponseStreamPart>(ResponseJson.Default)!);
        }
        return round with { Events = events };
    }

    private static Round WithMcpItems(Round round, IReadOnlyList<ResponseInputItem> added)
    {
        if (added.Count == 0) return round;
        var index = round.Result.Output.Count();
        round.Result.Output = [.. round.Result.Output, .. added];
        if (round.Events.Count == 0) return round;
        var events = round.Events.ToList();
        var terminal = events[^1];
        events.RemoveAt(events.Count - 1);
        var sequence = terminal is ResponseCompleted done ? done.SequenceNumber : ((ResponseIncompleteEvent)terminal).SequenceNumber;
        foreach (var item in added)
        {
            var streamItem = JsonSerializer.SerializeToElement(item, ResponseJson.Default).Deserialize<ResponseStreamItem>(ResponseJson.Default)!;
            events.Add(new ResponseOutputItemAdded { SequenceNumber = sequence++, OutputIndex = index, Item = streamItem });
            events.Add(new ResponseOutputItemDone { SequenceNumber = sequence++, OutputIndex = index++, Item = streamItem });
        }
        events.Add(terminal is ResponseIncompleteEvent
            ? new ResponseIncompleteEvent { SequenceNumber = sequence, Response = round.Result, AdditionalProperties = terminal.AdditionalProperties }
            : new ResponseCompleted { SequenceNumber = sequence, Response = round.Result, AdditionalProperties = terminal.AdditionalProperties });
        return round with { Events = events };
    }

    internal static async Task<Round> ReadRoundAsync(GatewayCall call, ResponseRequest request)
    {
        if (request.Stream != true) return new(await ProtocolAdapters.HostedResponseRoundAsync(call, request), []);
        List<ResponseStreamPart> events = [];
        await foreach (var part in ProtocolAdapters.HostedResponseStreamAsync(call, request).WithCancellation(call.Ct))
        {
            if (events.Count == 16384) throw new ContractException("The hosted response exceeded the stream event limit.", 502);
            events.Add(part);
            if (part is ResponseCompleted completed) return new(completed.Response, events);
            if (part is ResponseIncompleteEvent incomplete) return new(incomplete.Response, events);
            if (part is ResponseFailed failed) throw new UpstreamStreamException(failed.Response.Error?.Message);
            if (part is ResponseError error) throw new UpstreamStreamException(error.Message);
        }
        throw new ContractException("The upstream hosted response did not complete.", 502);
    }

    internal static async IAsyncEnumerable<ResponseStreamPart> Events(IEnumerable<ResponseStreamPart> parts, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        foreach (var part in parts) { ct.ThrowIfCancellationRequested(); yield return part; }
    }

    // Keep legacy/internal names reserved. Upstream names are owned by the active turn, not by a prefix.
    internal static bool IsReserved(string? name) => name?.StartsWith(ReservedPrefix, StringComparison.Ordinal) == true;
    internal static bool IsClientSearch(ResponseToolDefinition tool) => tool.Type == "tool_search"
        && tool.Extra?.GetValueOrDefault("execution") is { ValueKind: JsonValueKind.String } value && value.ValueEquals("client");
    internal static bool UsesHostedClientSearch(GatewayCall call, IEnumerable<ResponseToolDefinition>? tools, IEnumerable<HostedToolDefinition>? hosted) =>
        call.ProviderId == OpenAIProvider.Id && tools?.Any(IsClientSearch) == true &&
        hosted?.OfType<ToolSearchDefinition>().Any(definition => definition.Allows(ToolCaller.Direct)) == true;
    private static List<ResponseToolDefinition> ResolveSearchSelection(IEnumerable<string?> names, IReadOnlyDictionary<string, ResponseToolDefinition> catalog) =>
        names.OfType<string>().Distinct(StringComparer.Ordinal).Where(catalog.ContainsKey).Take(10).Select(name => catalog[name]).ToList();
    internal static string? FunctionName(ResponseToolDefinition tool) => tool.Extra?.GetValueOrDefault("name") is { ValueKind: JsonValueKind.String } name
        ? name.GetString() : null;
    private static ResponseFunctionCallOutputItem Output(string callId, string output, ResponseCaller? caller = null) => new() { CallId = callId, Output = output, Caller = caller };
    private static void RelaxToolChoice(ResponseRequest request)
    {
        if (request.ToolChoice is "required" || request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } required && required.ValueEquals("required"))
            request.ToolChoice = "auto";
    }
    private static bool ForcedSearch(object? choice) => choice is JsonElement { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("tool_search");
    private static bool PermitsSearch(object? choice) => ForcedSearch(choice) || Permits(choice, "tool_search");
    private static bool Permits(object? choice, string name) => choice switch
    {
        null => true,
        string s => s is "auto" or "required" || s == name,
        JsonElement { ValueKind: JsonValueKind.String } s => s.ValueEquals("auto") || s.ValueEquals("required") || s.ValueEquals(name),
        JsonElement { ValueKind: JsonValueKind.Object } obj => obj.TryGetProperty("name", out var selected) && selected.ValueKind == JsonValueKind.String && selected.ValueEquals(name),
        JsonElement => false,
        _ => Permits(JsonSerializer.SerializeToElement(choice), name)
    };

    internal static List<ResponseInputItem> InputItems(ResponseInput? input) => input?.Items?.ToList()
        ?? (input?.Text is { } text ? [new ResponseInputMessage { Role = ResponseRole.User, Content = new ResponseMessageContent([new InputTextPart(text)]) }] : []);
}
