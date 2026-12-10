using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Responses;
using Streaik.Tools;

namespace Streaik.Gateway;

// Lives inside one HTTP request, and must be disposed before the scoped tool turn.
internal sealed class GatewayAsyncTools(bool anthropic, int waitSeconds, CancellationToken requestCancellation) : IAsyncDisposable
{
    private const string Handle = "task_handle";
    private const int MaxJobs = 16;
    private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
    private readonly Dictionary<string, Job> jobs = new(StringComparer.Ordinal);
    private readonly HashSet<string> earlierHandles = new(StringComparer.Ordinal);
    private readonly HashSet<string> settledHandles = new(StringComparer.Ordinal);
    internal sealed record Execution(ResponseFunctionCallOutputItem? Answer, JsonElement? Output = null, string? Error = null,
        McpExecutionApproval? Approval = null);
    private sealed record Job(ResponseFunctionCallItem Call, Task<Execution> Result)
    {
        public bool Delivered { get; set; }
    }

    internal bool Pending => jobs.Values.Any(job => !job.Delivered);
    internal string WaitName => anthropic ? "wait" : WaitToolDefinition.OpenAIName;

    internal ResponseToolDefinition WaitDeclaration() => anthropic
        ? new() { Type = WaitToolDefinition.AnthropicType, Extra = new()
            { ["name"] = JsonSerializer.SerializeToElement(WaitName), ["max_wait_seconds"] = JsonSerializer.SerializeToElement(waitSeconds) } }
        : ProtocolAdapters.ResponseFunction(WaitName, "Wait for selected pending tasks. Use their distinct task_handles. Results are delivered on the original calls, before this status.",
            JsonSerializer.SerializeToElement(new { type = "object", properties = new { task_handles = new { type = "array", items = new { type = "string" } } },
                required = new[] { "task_handles" }, additionalProperties = false }), strict: true);

    internal static void EnableOpenAI(ResponseToolDefinition tool)
    {
        var fields = tool.Extra!;
        if (JsonNode.Parse(fields["parameters"].GetRawText()) is not JsonObject schema
            || schema["type"]?.ToString() != "object" || schema["properties"] is not (null or JsonObject)
            || schema["required"] is not (null or JsonArray))
            throw new ContractException("An async hosted function needs an object argument schema.", 422);
        var properties = (JsonObject)(schema["properties"] ??= new JsonObject());
        var required = (JsonArray)(schema["required"] ??= new JsonArray());
        if (properties.ContainsKey(Handle) || required.Any(value => value?.ToString() == Handle))
            throw new ContractException("The task_handle argument is reserved on async hosted tools.", 422);
        properties[Handle] = new JsonObject { ["type"] = "string", ["description"] = "A fresh task handle, never reused in this conversation." };
        required.Add(Handle);
        fields["parameters"] = JsonSerializer.SerializeToElement(schema);
        fields["async"] = JsonSerializer.SerializeToElement(true);
    }

    internal (string Key, JsonElement Input) LaunchArguments(ResponseFunctionCallItem call)
    {
        if (call.Arguments.Length > 65536 || JsonNode.Parse(call.Arguments) is not JsonObject input)
            throw InvalidCall();
        if (anthropic) return (call.CallId, JsonSerializer.SerializeToElement(input));
        if (input[Handle] is not JsonValue value || !value.TryGetValue<string>(out var handle)
            || handle.Length is 0 or > 128 || handle.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
            throw InvalidCall();
        input.Remove(Handle);
        return (handle, JsonSerializer.SerializeToElement(input));
    }

    internal void ValidateLaunches(IReadOnlyCollection<string> keys)
    {
        if (jobs.Count(job => !job.Key.StartsWith('\0')) + keys.Count > MaxJobs || keys.Distinct(StringComparer.Ordinal).Count() != keys.Count
            || keys.Any(key => jobs.ContainsKey(key) || earlierHandles.Contains(key)))
            throw InvalidCall();
    }

    internal void ValidateWait(ResponseFunctionCallItem wait)
    {
        if (anthropic) _ = TimeoutSeconds(wait.Arguments);
        else _ = RequestedHandles(wait.Arguments);
    }

    internal void ReserveHistory(IEnumerable<ResponseFunctionCallItem> calls, IEnumerable<ResponseFunctionCallOutputItem> outputs)
    {
        if (anthropic) return;
        var settled = outputs.Select(output => output.CallId).ToHashSet(StringComparer.Ordinal);
        foreach (var call in calls)
        {
            try
            {
                using var arguments = JsonDocument.Parse(call.Arguments);
                if (arguments.RootElement.ValueKind == JsonValueKind.Object && arguments.RootElement.TryGetProperty(Handle, out var handle)
                    && handle.ValueKind == JsonValueKind.String && handle.GetString() is { Length: > 0 and <= 128 } key)
                {
                    earlierHandles.Add(key);
                    if (settled.Contains(call.CallId)) settledHandles.Add(key);
                }
            }
            catch (JsonException) { /* Native replay is still validated upstream. */ }
        }
    }

    private static ContractException InvalidCall() => new("The provider returned invalid async hosted tool arguments or reused a task handle.", 502);

    internal async Task<Execution> LaunchAsync(ResponseFunctionCallItem call, string key, bool runInBackground,
        Func<Func<HostedToolActivity, Task>, CancellationToken, Task<McpCallOutcome>> invoke,
        Func<HostedToolActivity, Task>? observe, Func<ResponseFunctionCallItem, Execution, Task> complete)
    {
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = RunAsync();
        var job = new Job(call, result);
        jobs.Add(key, job);
        await Task.WhenAny(dispatched.Task, result).WaitAsync(requestCancellation);
        // Authorization and approval happen before dispatch. Never send 'running' for an approval request.
        if (!dispatched.Task.IsCompleted || !runInBackground)
        {
            job.Delivered = true;
            var execution = await result;
            if (execution.Answer is not null) await complete(call, execution);
            return execution;
        }
        return new(anthropic ? Result(call.CallId, $"Tool call {call.CallId} is still running.", "running") : null);

        async Task<Execution> RunAsync()
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            string? resultError = null;
            async Task Activity(HostedToolActivity activity)
            {
                resultError = activity.Error;
                if (activity is not { Error: null, Output: null }) return;
                if (observe is not null) await observe(activity);
                dispatched.TrySetResult();
            }
            try
            {
                return await invoke(Activity, deadline.Token) switch
                {
                    McpCallOutcome.ApprovalRequired pending => new(null, Approval: pending.Approval),
                    McpCallOutcome.Completed completed => new(Output(HostedToolOutput.Text(completed.Output), resultError is not null),
                        completed.Output, resultError),
                    _ => throw new ContractException("Unexpected hosted tool outcome.", 502)
                };
            }
            catch (OperationCanceledException) when (!lifetime.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                const string error = "The hosted tool timed out.";
                return new(Output(error, true), Error: error);
            }
            catch (HostedToolFailure error) when (dispatched.Task.IsCompleted)
            {
                return new(Output(error.Message, true), Error: error.Message);
            }
        }

        ResponseFunctionCallOutputItem Output(string text, bool failed) => Final(call, key, text, failed);
    }

    internal Execution Deny(ResponseFunctionCallItem call, string key)
    {
        const string denied = "The user declined to run the hosted tool.";
        settledHandles.Add(key);
        return new(Final(call, key, denied, true), Error: denied);
    }

    private ResponseFunctionCallOutputItem Final(ResponseFunctionCallItem call, string key, string text, bool failed) =>
        Result(call.CallId, anthropic || key.StartsWith('\0') ? text : JsonSerializer.Serialize(new { task_handle = key, output = text, is_error = failed }),
            anthropic && failed ? "failed" : null);

    internal async Task<List<ResponseFunctionCallOutputItem>> CollectAsync(ResponseFunctionCallItem? wait,
        Func<ResponseFunctionCallItem, Execution, Task> complete, bool hold, bool drain = false, HashSet<string>? exclude = null)
    {
        var requested = !anthropic && wait is not null ? RequestedHandles(wait.Arguments) : null;
        var eligible = jobs.Where(entry => !entry.Value.Delivered && (requested is null || requested.Contains(entry.Key))
            && exclude?.Contains(entry.Value.Call.CallId) != true).ToArray();
        var clock = Stopwatch.StartNew();
        if (eligible.Length > 0 && hold && (drain || !anthropic && wait is not null || !eligible.Any(entry => entry.Value.Result.IsCompleted)))
        {
            var deadline = TimeSpan.FromSeconds(anthropic && wait is not null ? TimeoutSeconds(wait.Arguments) : waitSeconds);
            var tasks = eligible.Select(entry => entry.Value.Result).ToArray();
            Task pending = drain || !anthropic && wait is not null ? Task.WhenAll(tasks) : Task.WhenAny(tasks);
            try { await pending.WaitAsync(deadline, requestCancellation); }
            catch (TimeoutException) when (!drain) { }
            catch (TimeoutException)
            {
                // The caller cannot take ownership of gateway jobs. Cancel and join before leaving this request.
                await lifetime.CancelAsync();
                throw new ContractException("Async hosted tools did not settle before the request deadline.", 504);
            }
        }

        List<ResponseFunctionCallOutputItem> output = [];
        List<string> handles = [];
        foreach (var (key, job) in eligible.Where(entry => entry.Value.Result.IsCompleted))
        {
            var execution = await job.Result;
            await complete(job.Call, execution);
            output.Add(execution.Answer!);
            handles.Add(key);
            job.Delivered = true;
        }
        if (wait is not null)
        {
            var status = anthropic
                ? output.Count > 0 ? "A result arrived." : Pending ? $"No news. The wait ended after {(int)clock.Elapsed.TotalSeconds} seconds." : "No call is running."
                : JsonSerializer.Serialize(new { status = eligible.All(entry => entry.Value.Delivered) && requested!.All(key => jobs.ContainsKey(key) || settledHandles.Contains(key))
                    ? "completed" : "pending_or_unknown", completed_task_handles = handles });
            var result = Result(wait.CallId, status);
            if (anthropic) output.Insert(0, result);
            else output.Add(result);
        }
        return output;
    }

    private int TimeoutSeconds(string arguments)
    {
        using var json = JsonDocument.Parse(arguments);
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw InvalidCall();
        if (!json.RootElement.TryGetProperty("timeout_seconds", out var value)) return waitSeconds;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var seconds) || seconds < 0) throw InvalidCall();
        return Math.Min(seconds, waitSeconds);
    }

    private static HashSet<string> RequestedHandles(string arguments)
    {
        using var json = JsonDocument.Parse(arguments);
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("task_handles", out var value)
            || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is 0 or > MaxJobs) throw InvalidCall();
        HashSet<string> handles = new(StringComparer.Ordinal);
        foreach (var element in value.EnumerateArray())
            if (element.ValueKind != JsonValueKind.String || element.GetString() is not { Length: > 0 and <= 128 } handle || !handles.Add(handle))
                throw InvalidCall();
        return handles;
    }

    private static ResponseFunctionCallOutputItem Result(string id, string output, string? status = null) =>
        new() { CallId = id, Output = output, Status = status };

    public async ValueTask DisposeAsync()
    {
        try
        {
            await lifetime.CancelAsync();
            try { await Task.WhenAll(jobs.Values.Select(job => job.Result)); }
            catch { /* The dispatch path owns errors. Observe abandoned tasks during cleanup. */ }
        }
        finally { lifetime.Dispose(); }
    }
}
