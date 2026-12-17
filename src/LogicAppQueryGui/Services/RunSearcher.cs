using System.Text.Json;

namespace LogicAppQueryGui.Services;

public sealed record SearchRequest(
    string SubscriptionId,
    string ResourceGroup,
    string AppName,
    string WorkflowName,
    string SearchTerm,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    bool UseCache = true,
    bool MatchCase = false,
    IReadOnlyCollection<string>? StatusFilters = null);

public sealed record RunStepDetail(
    string Name,
    bool IsTrigger,
    string Status,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime,
    string? Code,
    string? Error,
    string? Inputs,
    string? Outputs);

public sealed record RunDetail(
    string RunName,
    string Status,
    DateTimeOffset StartTime,
    IReadOnlyList<RunStepDetail> Steps,
    string RawContent);

public sealed record SearchMatch(
    string RunName,
    string Status,
    DateTimeOffset StartTime,
    string Snippet);

public sealed record SearchSummary(
    int RunCount,
    int MatchCount,
    int FetchCount,
    int CacheHits,
    int UnreadableCount,
    int SkippedByStatus);

/// <summary>Thread-safe counters a UI can poll while a search is running.</summary>
public sealed class SearchCounters
{
    internal int RunCount;
    internal int MatchCount;
    internal int FetchCount;
    internal int CacheHits;
    internal int UnreadableCount;
    internal int SkippedByStatus;
    private long _latestRunStartTicks;

    public int Runs => Volatile.Read(ref RunCount);
    public int Matches => Volatile.Read(ref MatchCount);
    public int Fetched => Volatile.Read(ref FetchCount);
    public int FromCache => Volatile.Read(ref CacheHits);
    public int Unreadable => Volatile.Read(ref UnreadableCount);
    public int Skipped => Volatile.Read(ref SkippedByStatus);

    public DateTimeOffset? LatestRunStart
    {
        get
        {
            var ticks = Interlocked.Read(ref _latestRunStartTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    internal void ReportRunStart(DateTimeOffset start) => Interlocked.Exchange(ref _latestRunStartTicks, start.UtcTicks);

    public SearchSummary ToSummary() => new(Runs, Matches, Fetched, FromCache, Unreadable, Skipped);
}

/// <summary>
/// Searches the run history of a Logic App Standard workflow. Run content (trigger outputs and
/// action inputs/outputs) is fetched from Azure, or read from <see cref="RunCache"/> for runs in a terminal state.
/// </summary>
public sealed class RunSearcher(IArmClient armClient, string? cacheDirectory = null)
{
    const int SnippetRadius = 100;
    const int MaxSnippetLength = 300;

    public int MaxDegreeOfParallelism { get; init; } = Environment.ProcessorCount * 2;

    /// <summary>
    /// Runs a search. An empty search term matches every run without downloading any content.
    /// </summary>
    public async Task<SearchSummary> SearchAsync(
        SearchRequest request,
        SearchCounters counters,
        Action<SearchMatch> onMatch,
        Action<string>? onWarning,
        CancellationToken ct)
    {
        armClient.RegisterWorkflowHost(request.AppName);
        var listOnly = string.IsNullOrEmpty(request.SearchTerm);
        var comparison = request.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        await using var cache = request.UseCache && !listOnly
            ? await RunCache.LoadAsync(request.AppName, request.WorkflowName, cacheDirectory, ct)
            : null;

        var options = new ParallelOptions { MaxDegreeOfParallelism = MaxDegreeOfParallelism, CancellationToken = ct };
        HashSet<string>? allowedStatuses = request.StatusFilters is { Count: > 0 }
            ? new HashSet<string>(request.StatusFilters, StringComparer.OrdinalIgnoreCase)
            : null;
        var runs = armClient.ListRunsAsync(
            request.SubscriptionId, request.ResourceGroup, request.AppName, request.WorkflowName,
            request.Start, request.End, ct);

        await Parallel.ForEachAsync(runs, options, async (run, token) =>
        {
            if (allowedStatuses is not null && !allowedStatuses.Contains(run.Properties.Status))
            {
                Interlocked.Increment(ref counters.SkippedByStatus);
                return;
            }

            Interlocked.Increment(ref counters.RunCount);
            counters.ReportRunStart(run.Properties.StartTime);

            if (listOnly)
            {
                Interlocked.Increment(ref counters.MatchCount);
                onMatch(new SearchMatch(run.Name, run.Properties.Status, run.Properties.StartTime, string.Empty));
                return;
            }

            string? content;
            try
            {
                content = await GetRunContentAsync(request, run, cache, counters, onWarning, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                onWarning?.Invoke($"Run {run.Name}: {ex.Message}");
                content = null;
            }

            if (content is null)
            {
                Interlocked.Increment(ref counters.UnreadableCount);
                return;
            }

            var index = content.IndexOf(request.SearchTerm, comparison);
            if (index < 0)
                return;

            Interlocked.Increment(ref counters.MatchCount);
            onMatch(new SearchMatch(
                run.Name, run.Properties.Status, run.Properties.StartTime,
                BuildSnippet(content, request.SearchTerm, index)));
        });

        return counters.ToSummary();
    }

    /// <summary>
    /// Loads the full content for a single run (from cache when possible), e.g. to show details for a match.
    /// </summary>
    public async Task<string?> LoadRunContentAsync(SearchRequest request, SearchMatch match, CancellationToken ct)
    {
        armClient.RegisterWorkflowHost(request.AppName);
        await using var cache = request.UseCache
            ? await RunCache.LoadAsync(request.AppName, request.WorkflowName, cacheDirectory, ct)
            : null;

        var run = new WorkflowRun(match.RunName, new WorkflowRunProperties(match.Status, match.StartTime, null));
        if (cache is not null && RunCache.IsTerminal(match.Status) &&
            await cache.TryGetAsync(match.RunName, ct) is { } cached)
        {
            return cached.Content;
        }

        // The trigger outputs link is only present on the run listing, so re-read the run when not cached.
        await foreach (var r in armClient.ListRunsAsync(
            request.SubscriptionId, request.ResourceGroup, request.AppName, request.WorkflowName,
            match.StartTime.AddSeconds(-1), match.StartTime.AddSeconds(1), ct))
        {
            if (r.Name.Equals(match.RunName, StringComparison.OrdinalIgnoreCase))
            {
                run = r;
                break;
            }
        }

        var content = await BuildRunContentAsync(run, request, null, ct);
        if (content is not null && cache is not null && RunCache.IsTerminal(run.Properties.Status))
            await cache.SetAsync(run.Name, new CachedRun(run.Properties.Status, run.Properties.StartTime, content), ct);
        return content;
    }

    /// <summary>
    /// Loads structured step-by-step run details (trigger + actions with status, timing, errors, inputs, and outputs).
    /// </summary>
    public async Task<RunDetail> LoadRunDetailAsync(SearchRequest request, SearchMatch match, CancellationToken ct)
    {
        armClient.RegisterWorkflowHost(request.AppName);

        var run = new WorkflowRun(match.RunName, new WorkflowRunProperties(match.Status, match.StartTime, null));
        await foreach (var r in armClient.ListRunsAsync(
            request.SubscriptionId, request.ResourceGroup, request.AppName, request.WorkflowName,
            match.StartTime.AddSeconds(-1), match.StartTime.AddSeconds(1), ct))
        {
            if (r.Name.Equals(match.RunName, StringComparison.OrdinalIgnoreCase))
            {
                run = r;
                break;
            }
        }

        var actions = new List<WorkflowAction>();
        await foreach (var action in armClient.ListActionsAsync(
            request.SubscriptionId, request.ResourceGroup, request.AppName, request.WorkflowName, run.Name, ct))
        {
            actions.Add(action);
        }

        using var semaphore = new SemaphoreSlim(10, 10);
        async Task<string?> FetchPartAsync(ContentLink? link, JsonElement? inlined, CancellationToken token)
        {
            await semaphore.WaitAsync(token);
            try
            {
                var fetched = await FetchContentPartAsync(link, inlined, null, token);
                return string.IsNullOrEmpty(fetched) ? null : fetched;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                semaphore.Release();
            }
        }

        var trigger = run.Properties.Trigger;
        var triggerInputsTask = trigger is not null
            ? FetchPartAsync(trigger.InputsLink, trigger.Inputs, ct)
            : Task.FromResult<string?>(null);
        var triggerOutputsTask = trigger is not null
            ? FetchPartAsync(trigger.OutputsLink, trigger.Outputs, ct)
            : Task.FromResult<string?>(null);

        var actionTasks = actions.Select(async action =>
        {
            var inputsTask = FetchPartAsync(action.Properties.InputsLink, action.Properties.Inputs, ct);
            var outputsTask = FetchPartAsync(action.Properties.OutputsLink, action.Properties.Outputs, ct);
            await Task.WhenAll(inputsTask, outputsTask);
            return (action, Inputs: inputsTask.Result, Outputs: outputsTask.Result);
        }).ToList();

        await Task.WhenAll(triggerInputsTask, triggerOutputsTask);
        var actionResults = await Task.WhenAll(actionTasks);

        var steps = new List<RunStepDetail>();
        var rawParts = new List<string>();

        if (trigger is not null &&
            (!string.IsNullOrWhiteSpace(trigger.Name) ||
             !string.IsNullOrWhiteSpace(trigger.Status) ||
             triggerInputsTask.Result is not null ||
             triggerOutputsTask.Result is not null ||
             trigger.Error is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null }))
        {
            var triggerOutputs = triggerOutputsTask.Result;
            if (!string.IsNullOrEmpty(triggerOutputs))
                rawParts.Add(triggerOutputs);

            steps.Add(new RunStepDetail(
                Name: string.IsNullOrWhiteSpace(trigger.Name) ? "Trigger" : trigger.Name!,
                IsTrigger: true,
                Status: string.IsNullOrWhiteSpace(trigger.Status) ? run.Properties.Status : trigger.Status!,
                StartTime: trigger.StartTime ?? run.Properties.StartTime,
                EndTime: trigger.EndTime,
                Code: null,
                Error: FormatError(trigger.Error),
                Inputs: triggerInputsTask.Result,
                Outputs: triggerOutputs));
        }

        var orderedActions = actionResults
            .Select((item, index) => (item, index))
            .OrderBy(x => x.item.action.Properties.StartTime ?? DateTimeOffset.MaxValue)
            .ThenBy(x => x.index);

        var actionOrdinal = 1;
        foreach (var ((action, inputs, outputs), _) in orderedActions)
        {
            var name = string.IsNullOrWhiteSpace(action.Name) ? $"Action {actionOrdinal}" : action.Name!;
            actionOrdinal++;

            if (!string.IsNullOrEmpty(inputs))
                rawParts.Add(inputs);
            if (!string.IsNullOrEmpty(outputs))
                rawParts.Add(outputs);

            steps.Add(new RunStepDetail(
                Name: name,
                IsTrigger: false,
                Status: string.IsNullOrWhiteSpace(action.Properties.Status) ? "Unknown" : action.Properties.Status!,
                StartTime: action.Properties.StartTime,
                EndTime: action.Properties.EndTime,
                Code: action.Properties.Code,
                Error: FormatError(action.Properties.Error),
                Inputs: inputs,
                Outputs: outputs));
        }

        var rawContent = string.Join("\n", rawParts);

        if (request.UseCache && RunCache.IsTerminal(run.Properties.Status) && !string.IsNullOrEmpty(rawContent))
        {
            await using var cache = await RunCache.LoadAsync(request.AppName, request.WorkflowName, cacheDirectory, ct);
            await cache.SetAsync(run.Name, new CachedRun(run.Properties.Status, run.Properties.StartTime, rawContent), ct);
        }

        return new RunDetail(run.Name, run.Properties.Status, run.Properties.StartTime, steps, rawContent);
    }

    internal static string? FormatError(JsonElement? error)
    {
        if (error is not { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } el)
            return null;

        if (el.ValueKind == JsonValueKind.String)
            return el.GetString();

        if (el.ValueKind == JsonValueKind.Object)
        {
            string? code = null;
            string? message = null;
            foreach (var prop in el.EnumerateObject())
            {
                if (prop.Name.Equals("code", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                    code = prop.Value.GetString();
                else if (prop.Name.Equals("message", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                    message = prop.Value.GetString();
            }

            if (!string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(message))
                return $"{code}: {message}";
            if (!string.IsNullOrWhiteSpace(message))
                return message;
            if (!string.IsNullOrWhiteSpace(code))
                return code;
        }

        return el.GetRawText();
    }

    private async Task<string?> GetRunContentAsync(
        SearchRequest request,
        WorkflowRun run,
        RunCache? cache,
        SearchCounters counters,
        Action<string>? onWarning,
        CancellationToken ct)
    {
        var isTerminal = RunCache.IsTerminal(run.Properties.Status);
        if (isTerminal && cache is not null && await cache.TryGetAsync(run.Name, ct) is { } cached)
        {
            Interlocked.Increment(ref counters.CacheHits);
            return cached.Content;
        }

        var content = await BuildRunContentAsync(run, request, onWarning, ct);
        if (content is null)
            return null;

        Interlocked.Increment(ref counters.FetchCount);
        if (isTerminal && cache is not null)
            await cache.SetAsync(run.Name, new CachedRun(run.Properties.Status, run.Properties.StartTime, content), ct);

        return content;
    }

    internal async Task<string?> BuildRunContentAsync(
        WorkflowRun run,
        SearchRequest request,
        Action<string>? onWarning,
        CancellationToken ct)
    {
        var tasks = new List<Task<string?>>();
        using var semaphore = new SemaphoreSlim(10, 10);

        async Task<string?> FetchWithSemaphoreAsync(ContentLink? link, JsonElement? inlined, CancellationToken token)
        {
            await semaphore.WaitAsync(token);
            try
            {
                return await FetchContentPartAsync(link, inlined, onWarning, token);
            }
            finally
            {
                semaphore.Release();
            }
        }

        tasks.Add(FetchWithSemaphoreAsync(run.Properties.Trigger?.OutputsLink, run.Properties.Trigger?.Outputs, ct));

        await foreach (var action in armClient.ListActionsAsync(
            request.SubscriptionId, request.ResourceGroup, request.AppName, request.WorkflowName, run.Name, ct))
        {
            tasks.Add(FetchWithSemaphoreAsync(action.Properties.InputsLink, action.Properties.Inputs, ct));
            tasks.Add(FetchWithSemaphoreAsync(action.Properties.OutputsLink, action.Properties.Outputs, ct));
        }

        var results = await Task.WhenAll(tasks);
        var parts = results.Where(result => !string.IsNullOrEmpty(result)).ToList();

        if (parts.Count > 0)
            return string.Join("\n", parts);

        return results.All(result => result is not null) ? string.Empty : null;
    }

    async Task<string?> FetchContentPartAsync(
        ContentLink? link,
        JsonElement? inlined,
        Action<string>? onWarning,
        CancellationToken ct)
    {
        if (link is not null)
        {
            try
            {
                var fetched = await armClient.FetchContentAsync(link, ct);
                if (fetched is not null) return fetched;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                onWarning?.Invoke($"Failed to fetch content link ({ex.Message}). Falling back to inlined content.");
            }
        }

        if (inlined is { ValueKind: not JsonValueKind.Undefined } el)
            return el.GetRawText();

        return link is null ? string.Empty : null;
    }

    internal static string BuildSnippet(string content, string searchTerm, int matchIndex)
    {
        var start = Math.Max(0, matchIndex - SnippetRadius);
        var end = Math.Min(content.Length, matchIndex + searchTerm.Length + SnippetRadius);
        var raw = content[start..end].ReplaceLineEndings(" ");
        var snippet = $"{(start > 0 ? "..." : "")}{raw}{(end < content.Length ? "..." : "")}";
        if (snippet.Length > MaxSnippetLength)
            snippet = $"{snippet.AsSpan(0, MaxSnippetLength)}...";

        return new string(snippet.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
    }
}
