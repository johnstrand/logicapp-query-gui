namespace LogicAppQueryGui.Services;

public readonly record struct ThrottleEvent(
    string Host,
    TimeSpan Delay,
    DateTimeOffset RetryAt,
    bool IsWaiting);

public interface IArmClient
{
    event Action<ThrottleEvent>? ThrottleStatusChanged { add { } remove { } }

    Task<string> DiscoverResourceGroupAsync(string subscriptionId, string appName, CancellationToken ct);

    IAsyncEnumerable<WorkflowRun> ListRunsAsync(
        string subscriptionId,
        string resourceGroup,
        string appName,
        string workflowName,
        DateTimeOffset? start,
        DateTimeOffset? end,
        CancellationToken ct = default);

    IAsyncEnumerable<WorkflowAction> ListActionsAsync(
        string subscriptionId,
        string resourceGroup,
        string appName,
        string workflowName,
        string runName,
        CancellationToken ct = default);

    Task<string?> FetchContentAsync(ContentLink link, CancellationToken ct);

    void RegisterWorkflowHost(string appName) { }

    IAsyncEnumerable<LogicAppSite> ListLogicAppsAsync(
        string subscriptionId,
        string? resourceGroup,
        CancellationToken ct = default) => throw new NotImplementedException();

    Task<IReadOnlyList<AzureTenant>> ListTenantsAsync(CancellationToken ct = default) => throw new NotImplementedException();

    Task<IReadOnlyList<AzureSubscription>> ListSubscriptionsAsync(string? tenantId, CancellationToken ct = default) => throw new NotImplementedException();

    Task<IReadOnlyList<WorkflowSummary>> ListWorkflowsAsync(
        string subscriptionId,
        string resourceGroup,
        string appName,
        CancellationToken ct = default) => throw new NotImplementedException();
}
