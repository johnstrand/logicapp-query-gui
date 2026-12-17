using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Azure.Identity;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogicAppQueryGui.Services;

namespace LogicAppQueryGui.ViewModels;

public sealed record TimeRangeOption(string Label, TimeSpan? Duration, bool IsCustom = false)
{
    public override string ToString() => Label;
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly AuthenticationRecordStore _recordStore = new(AuthenticationRecordStore.DefaultPath);
    private readonly DispatcherTimer _progressTimer;
    private readonly ConcurrentQueue<SearchMatch> _pendingMatches = new();
    private readonly ConcurrentQueue<string> _pendingLog = new();
    private readonly Dictionary<string, DateTimeOffset> _throttledHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RunDetail> _detailCache = new(StringComparer.OrdinalIgnoreCase);

    private AzureSession? _session;
    private CancellationTokenSource? _subscriptionsCts, _appsCts, _workflowsCts, _detailCts;
    private SearchCounters? _counters;
    private SearchRequest? _lastRequest;

    // Selections to restore from the previous session, consumed once each list loads.
    private string? _restoreTenant, _restoreSubscription, _restoreApp, _restoreWorkflow;

    public MainViewModel()
    {
        UseCache = _settings.UseCache;
        SelectedTimeRange = TimeRanges[2];
        PrettyPrint = true;
        IsStepsView = true;

        StatusOptions =
        [
            new StatusFilterItem("Succeeded", OnStatusSelectionChanged),
            new StatusFilterItem("Failed", OnStatusSelectionChanged),
            new StatusFilterItem("Running", OnStatusSelectionChanged),
            new StatusFilterItem("Waiting", OnStatusSelectionChanged),
            new StatusFilterItem("Cancelled", OnStatusSelectionChanged),
            new StatusFilterItem("TimedOut", OnStatusSelectionChanged),
            new StatusFilterItem("Skipped", OnStatusSelectionChanged),
            new StatusFilterItem("Aborted", OnStatusSelectionChanged)
        ];

        AllTenantsView = CollectionViewSource.GetDefaultView(AllTenants);
        AllTenantsView.Filter = FilterTenant;

        LogicAppsView = CollectionViewSource.GetDefaultView(LogicApps);
        LogicAppsView.Filter = FilterLogicApp;
        LogicAppsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LogicAppSite.ResourceGroup), null, StringComparison.OrdinalIgnoreCase));

        _restoreTenant = _settings.TenantId;
        _restoreSubscription = _settings.SubscriptionId;
        _restoreApp = _settings.AppName;
        _restoreWorkflow = _settings.WorkflowName;

        _progressTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _progressTimer.Tick += (_, _) => FlushPending();
        _progressTimer.Start();
    }

    // ---------- Sign in ----------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand), nameof(SignOutCommand), nameof(RefreshTenantsCommand))]
    public partial bool IsSignedIn { get; set; }

    [ObservableProperty]
    public partial string? SignedInUser { get; set; }

    [ObservableProperty]
    public partial string? BusyText { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    public ObservableCollection<string> LogEntries { get; } = [];

    private bool CanSignIn() => !IsSignedIn;

    [RelayCommand(CanExecute = nameof(CanSignIn), IncludeCancelCommand = true)]
    private async Task SignInAsync(CancellationToken ct)
    {
        ErrorMessage = null;
        _session?.Dispose();
        _session = new AzureSession(AuthMode.Auto, _recordStore);
        try
        {
            BusyText = "Signing in (complete the browser prompt if one appears)...";
            SignedInUser = await _session.SignInAsync(ct);
            IsSignedIn = true;
            _settings.AuthMode = AuthMode.Auto;
            _settings.Save();
            Log($"Signed in as {SignedInUser}.");
            await LoadTenantsAsync(ct);
        }
        catch (Exception ex)
        {
            _session.Dispose();
            _session = null;
            ShowError(ex is OperationCanceledException ? "Sign-in cancelled." : $"Sign-in failed: {ex.Message}");
        }
        finally
        {
            BusyText = null;
        }
    }

    [RelayCommand(CanExecute = nameof(IsSignedIn))]
    private void SignOut()
    {
        CancelAll();
        if (_session?.Mode == AuthMode.InteractiveBrowser || _session?.Mode == AuthMode.Auto)
            _recordStore.Clear();
        _session?.Dispose();
        _session = null;
        IsSignedIn = false;
        SignedInUser = null;
        Tenants.Clear();
        AllTenants.Clear();
        _allTenants.Clear();
        HiddenTenantCount = 0;
        TenantManageFilter = null;
        Subscriptions.Clear();
        LogicApps.Clear();
        Workflows.Clear();
        Results.Clear();
        ClearDetailState();
        _detailCache.Clear();
        Log("Signed out.");
    }

    // ---------- Tenants / subscriptions ----------

    public ObservableCollection<TenantItem> Tenants { get; } = [];
    public ObservableCollection<TenantItem> AllTenants { get; } = [];
    public ICollectionView AllTenantsView { get; }
    public ObservableCollection<AzureSubscription> Subscriptions { get; } = [];

    private readonly List<TenantItem> _allTenants = [];

    [ObservableProperty]
    public partial TenantItem? SelectedTenant { get; set; }

    [ObservableProperty]
    public partial AzureSubscription? SelectedSubscription { get; set; }

    [ObservableProperty]
    public partial string? TenantManageFilter { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ManageTenantsLabel), nameof(HasHiddenTenants))]
    [NotifyCanExecuteChangedFor(nameof(ShowAllTenantsCommand))]
    public partial int HiddenTenantCount { get; set; }

    public bool HasHiddenTenants => HiddenTenantCount > 0;

    public string ManageTenantsLabel => HiddenTenantCount > 0 ? $"Manage ({HiddenTenantCount} hidden)" : "Manage";

    partial void OnTenantManageFilterChanged(string? value) => AllTenantsView.Refresh();

    private bool FilterTenant(object item)
    {
        var filter = TenantManageFilter?.Trim();
        return string.IsNullOrEmpty(filter) ||
               item is TenantItem tenant &&
               (tenant.DisplayText.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                tenant.TenantId.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private void ToggleTenantHidden(TenantItem? tenant)
    {
        if (tenant is null) return;

        tenant.IsHidden = !tenant.IsHidden;
        _settings.HiddenTenantIds.RemoveAll(id => id.Equals(tenant.TenantId, StringComparison.OrdinalIgnoreCase));
        if (tenant.IsHidden)
            _settings.HiddenTenantIds.Add(tenant.TenantId);
        _settings.Save();
        Log(tenant.IsHidden ? $"Hid tenant {tenant.DisplayLabel}." : $"Unhid tenant {tenant.DisplayLabel}.");

        SyncVisibleTenants();
    }

    [RelayCommand(CanExecute = nameof(HasHiddenTenants))]
    private void ShowAllTenants()
    {
        if (_allTenants.Count == 0) return;
        foreach (var tenant in _allTenants)
            tenant.IsHidden = false;
        _settings.HiddenTenantIds.Clear();
        _settings.Save();
        Log("Unhid all tenants.");
        SyncVisibleTenants();
    }

    private void SyncVisibleTenants()
    {
        HiddenTenantCount = _allTenants.Count(t => t.IsHidden);
        CollectionSync.SyncTo(Tenants, _allTenants.Where(t => !t.IsHidden).ToList());
    }

    [RelayCommand(CanExecute = nameof(IsSignedIn))]
    private Task RefreshTenantsAsync() => LoadTenantsAsync(CancellationToken.None);

    private async Task LoadTenantsAsync(CancellationToken ct)
    {
        if (_session is null) return;
        var previous = SelectedTenant?.TenantId ?? _restoreTenant;
        try
        {
            BusyText = "Loading tenants...";
            var tenants = await _session.GetArmClient(null).ListTenantsAsync(ct);
            var hidden = new HashSet<string>(_settings.HiddenTenantIds, StringComparer.OrdinalIgnoreCase);
            _allTenants.Clear();
            _allTenants.AddRange(tenants.Select(t => new TenantItem(t, hidden.Contains(t.TenantId), ToggleTenantHidden)));
            AllTenants.Clear();
            foreach (var item in _allTenants)
                AllTenants.Add(item);
            Tenants.Clear();
            SyncVisibleTenants();
            SelectedTenant = Tenants.FirstOrDefault(t => t.TenantId.Equals(previous, StringComparison.OrdinalIgnoreCase))
                             ?? (Tenants.Count == 1 ? Tenants[0] : null);
            _restoreTenant = null;
            Log($"Found {tenants.Count} tenant(s)" + (HiddenTenantCount > 0 ? $", {HiddenTenantCount} hidden." : "."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowError($"Could not list tenants: {ex.Message}");
        }
        finally
        {
            BusyText = null;
        }
    }

    partial void OnSelectedTenantChanged(TenantItem? value)
    {
        Subscriptions.Clear();
        SelectedSubscription = null;
        if (value is not null)
            _ = LoadSubscriptionsAsync(value);
    }

    [RelayCommand]
    private Task RefreshSubscriptionsAsync() => SelectedTenant is { } t ? LoadSubscriptionsAsync(t) : Task.CompletedTask;

    private async Task LoadSubscriptionsAsync(TenantItem tenant)
    {
        if (_session is null) return;
        var ct = Restart(ref _subscriptionsCts);
        var previous = SelectedSubscription?.SubscriptionId ?? _restoreSubscription;
        try
        {
            BusyText = $"Loading subscriptions for {tenant.DisplayLabel}...";
            var subs = await _session.GetArmClient(tenant.TenantId).ListSubscriptionsAsync(tenant.TenantId, ct);
            ct.ThrowIfCancellationRequested();
            Subscriptions.Clear();
            foreach (var s in subs) Subscriptions.Add(s);
            SelectedSubscription = Subscriptions.FirstOrDefault(s => s.SubscriptionId.Equals(previous, StringComparison.OrdinalIgnoreCase))
                                   ?? (Subscriptions.Count == 1 ? Subscriptions[0] : null);
            _restoreSubscription = null;
            _settings.TenantId = tenant.TenantId;
            _settings.Save();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowError($"Could not list subscriptions for {tenant.DisplayLabel}: {DescribeAuthError(ex)}");
        }
        finally
        {
            if (!ct.IsCancellationRequested) BusyText = null;
        }
    }

    // ---------- Logic apps / workflows ----------

    public ObservableCollection<LogicAppSite> LogicApps { get; } = [];
    public ICollectionView LogicAppsView { get; }
    public ObservableCollection<WorkflowSummary> Workflows { get; } = [];

    [ObservableProperty]
    public partial string? LogicAppFilter { get; set; }

    [ObservableProperty]
    public partial LogicAppSite? SelectedLogicApp { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand), nameof(ClearCacheCommand), nameof(OpenInPortalCommand))]
    public partial WorkflowSummary? SelectedWorkflow { get; set; }

    partial void OnSelectedSubscriptionChanged(AzureSubscription? value)
    {
        LogicApps.Clear();
        SelectedLogicApp = null;
        if (value is not null)
            _ = LoadLogicAppsAsync(value);
    }

    partial void OnLogicAppFilterChanged(string? value) => LogicAppsView.Refresh();

    private bool FilterLogicApp(object item)
    {
        var filter = LogicAppFilter?.Trim();
        return string.IsNullOrEmpty(filter) ||
               item is LogicAppSite app &&
               (app.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                app.ResourceGroup.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private Task RefreshLogicAppsAsync() => SelectedSubscription is { } s ? LoadLogicAppsAsync(s) : Task.CompletedTask;

    private async Task LoadLogicAppsAsync(AzureSubscription subscription)
    {
        if (_session is null || SelectedTenant is not { } tenant) return;
        var ct = Restart(ref _appsCts);
        var previous = SelectedLogicApp?.Name ?? _restoreApp;
        try
        {
            BusyText = $"Loading Logic Apps (Standard) in {subscription.DisplayName}...";
            var apps = new List<LogicAppSite>();
            await foreach (var app in _session.GetArmClient(tenant.TenantId).ListLogicAppsAsync(subscription.SubscriptionId, null, ct))
                apps.Add(app);
            ct.ThrowIfCancellationRequested();

            apps.Sort((a, b) =>
            {
                var rg = StringComparer.OrdinalIgnoreCase.Compare(a.ResourceGroup, b.ResourceGroup);
                return rg != 0 ? rg : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });
            LogicApps.Clear();
            foreach (var a in apps) LogicApps.Add(a);
            SelectedLogicApp = LogicApps.FirstOrDefault(a => a.Name.Equals(previous, StringComparison.OrdinalIgnoreCase));
            _restoreApp = null;
            _settings.SubscriptionId = subscription.SubscriptionId;
            _settings.Save();
            Log($"Found {apps.Count} Logic App(s) (Standard) in {subscription.DisplayName}.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowError($"Could not list Logic Apps: {DescribeAuthError(ex)}");
        }
        finally
        {
            if (!ct.IsCancellationRequested) BusyText = null;
        }
    }

    partial void OnSelectedLogicAppChanged(LogicAppSite? value)
    {
        Workflows.Clear();
        SelectedWorkflow = null;
        if (value is not null)
            _ = LoadWorkflowsAsync(value);
    }

    [RelayCommand]
    private Task RefreshWorkflowsAsync() => SelectedLogicApp is { } a ? LoadWorkflowsAsync(a) : Task.CompletedTask;

    private async Task LoadWorkflowsAsync(LogicAppSite app)
    {
        if (_session is null || SelectedTenant is not { } tenant || SelectedSubscription is not { } sub) return;
        var ct = Restart(ref _workflowsCts);
        var previous = SelectedWorkflow?.Name ?? _restoreWorkflow;
        try
        {
            BusyText = $"Loading workflows in {app.Name}...";
            var workflows = await _session.GetArmClient(tenant.TenantId)
                .ListWorkflowsAsync(sub.SubscriptionId, app.ResourceGroup, app.Name, ct);
            ct.ThrowIfCancellationRequested();
            Workflows.Clear();
            foreach (var w in workflows) Workflows.Add(w);
            SelectedWorkflow = Workflows.FirstOrDefault(w => w.Name.Equals(previous, StringComparison.OrdinalIgnoreCase))
                               ?? (Workflows.Count == 1 ? Workflows[0] : null);
            _restoreWorkflow = null;
            _settings.AppName = app.Name;
            _settings.Save();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowError($"Could not list workflows in {app.Name}: {DescribeAuthError(ex)}");
        }
        finally
        {
            if (!ct.IsCancellationRequested) BusyText = null;
        }
    }

    partial void OnSelectedWorkflowChanged(WorkflowSummary? value)
    {
        _detailCache.Clear();
        if (value is null) return;
        _settings.WorkflowName = value.Name;
        _settings.Save();
    }

    // ---------- Search ----------

    public IReadOnlyList<TimeRangeOption> TimeRanges { get; } =
    [
        new("Last hour", TimeSpan.FromHours(1)),
        new("Last 24 hours", TimeSpan.FromDays(1)),
        new("Last 7 days", TimeSpan.FromDays(7)),
        new("Last 30 days", TimeSpan.FromDays(30)),
        new("Last 90 days", TimeSpan.FromDays(90)),
        new("All run history", null),
        new("Custom range", null, IsCustom: true)
    ];

    public ObservableCollection<StatusFilterItem> StatusOptions { get; }

    public bool HasStatusFilter => StatusOptions.Any(s => s.IsSelected);

    public string StatusFilterLabel
    {
        get
        {
            var selected = StatusOptions.Where(s => s.IsSelected).Select(s => s.Name).ToList();
            if (selected.Count == 0 || selected.Count == StatusOptions.Count)
                return "All statuses";
            if (selected.Count <= 2)
                return string.Join(", ", selected);
            return $"{selected.Count} statuses";
        }
    }

    public string StatusFilterTooltip
    {
        get
        {
            var selected = StatusOptions.Where(s => s.IsSelected).Select(s => s.Name).ToList();
            return selected.Count == 0 || selected.Count == StatusOptions.Count
                ? "All statuses (no filter)"
                : "Filtered to: " + string.Join(", ", selected);
        }
    }

    private void OnStatusSelectionChanged()
    {
        OnPropertyChanged(nameof(HasStatusFilter));
        OnPropertyChanged(nameof(StatusFilterLabel));
        OnPropertyChanged(nameof(StatusFilterTooltip));
        ClearStatusFilterCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasStatusFilter))]
    private void ClearStatusFilter()
    {
        foreach (var status in StatusOptions)
            status.IsSelected = false;
    }

    [ObservableProperty]
    public partial string? SearchTerm { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomRange))]
    public partial TimeRangeOption SelectedTimeRange { get; set; }

    public bool IsCustomRange => SelectedTimeRange?.IsCustom == true;

    [ObservableProperty]
    public partial string? CustomFrom { get; set; }

    [ObservableProperty]
    public partial string? CustomTo { get; set; }

    [ObservableProperty]
    public partial bool MatchCase { get; set; }

    [ObservableProperty]
    public partial bool UseCache { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand), nameof(ClearCacheCommand))]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    public partial string? SearchStatus { get; set; }

    [ObservableProperty]
    public partial string? ThrottleStatus { get; set; }

    public ObservableCollection<SearchMatch> Results { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyRunIdCommand))]
    public partial SearchMatch? SelectedResult { get; set; }

    // ---------- Run Content Inspector ----------

    public ObservableCollection<RunStepViewModel> RunSteps { get; } = [];

    [ObservableProperty]
    public partial RunStepViewModel? SelectedStep { get; set; }

    [ObservableProperty]
    public partial RunDetail? SelectedRunDetail { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRawView), nameof(ShowJsonTree), nameof(ShowRichText))]
    public partial bool IsStepsView { get; set; }

    public bool IsRawView
    {
        get => !IsStepsView;
        set => IsStepsView = !value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsJsonTextView), nameof(ShowJsonTree), nameof(ShowRichText))]
    public partial bool IsTreeView { get; set; }

    public bool IsJsonTextView
    {
        get => !IsTreeView;
        set => IsTreeView = !value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOutputsTab))]
    public partial bool ShowInputsTab { get; set; }

    public bool ShowOutputsTab => !ShowInputsTab;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRichText), nameof(CanCopyActivePayload))]
    [NotifyCanExecuteChangedFor(nameof(CopyActivePayloadCommand))]
    public partial string? ActivePayloadText { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<JsonTreeNode> ActiveJsonTree { get; set; } = [];

    [ObservableProperty]
    public partial string? DetailMessage { get; set; }

    [ObservableProperty]
    public partial string? RunSummaryText { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingDetail { get; set; }

    [ObservableProperty]
    public partial bool PrettyPrint { get; set; }

    public bool ShowJsonTree => IsStepsView && IsTreeView && DetailMessage is null && ActiveJsonTree.Count > 0;
    public bool ShowRichText => (!IsStepsView || !IsTreeView) && DetailMessage is null && ActivePayloadText is not null;
    public bool CanCopyActivePayload => !string.IsNullOrEmpty(ActivePayloadText);

    partial void OnUseCacheChanged(bool value)
    {
        _settings.UseCache = value;
        _settings.Save();
    }

    private bool CanSearch() => SelectedWorkflow is not null && !IsSearching;

    [RelayCommand(CanExecute = nameof(CanSearch), IncludeCancelCommand = true)]
    private async Task SearchAsync(CancellationToken ct)
    {
        if (_session is null || SelectedTenant is not { } tenant || SelectedSubscription is not { } sub ||
            SelectedLogicApp is not { } app || SelectedWorkflow is not { } workflow)
            return;

        ErrorMessage = null;
        DateTimeOffset? start = null, end = null;
        if (IsCustomRange)
        {
            if (!DateInput.TryParse(CustomFrom, isEnd: false, out start) || !DateInput.TryParse(CustomTo, isEnd: true, out end))
            {
                ShowError("Invalid date. Use yyyy-MM-dd or yyyy-MM-dd HH:mm (local time), or an ISO 8601 timestamp.");
                return;
            }
            if (start > end)
            {
                ShowError("'From' must be before 'To'.");
                return;
            }
        }
        else if (SelectedTimeRange.Duration is { } duration)
        {
            start = DateTimeOffset.Now - duration;
        }

        var selectedStatuses = StatusOptions.Where(s => s.IsSelected).Select(s => s.Name).ToList();
        var statusFilters = selectedStatuses.Count == 0 || selectedStatuses.Count == StatusOptions.Count
            ? null
            : selectedStatuses;

        if (!UseCache)
            _detailCache.Clear();

        var request = new SearchRequest(
            sub.SubscriptionId, app.ResourceGroup, app.Name, workflow.Name,
            SearchTerm ?? string.Empty, start, end, UseCache, MatchCase, statusFilters);

        var armClient = _session.GetArmClient(tenant.TenantId);
        var counters = new SearchCounters();
        _counters = counters;
        _lastRequest = request;
        _pendingMatches.Clear();
        Results.Clear();
        SelectedResult = null;
        ClearDetailState();
        IsSearching = true;
        lock (_throttledHosts) _throttledHosts.Clear();
        armClient.ThrottleStatusChanged += OnThrottleStatusChanged;

        var stopwatch = Stopwatch.StartNew();
        var outcome = "completed";
        try
        {
            Log(string.IsNullOrEmpty(request.SearchTerm)
                ? $"Listing runs of {app.Name}/{workflow.Name}..."
                : $"Searching {app.Name}/{workflow.Name} for \"{request.SearchTerm}\"...");
            await Task.Run(() => new RunSearcher(armClient).SearchAsync(
                request, counters, _pendingMatches.Enqueue, msg => _pendingLog.Enqueue(msg), ct), ct);
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
        }
        catch (Exception ex)
        {
            outcome = "failed";
            ShowError($"Search failed: {DescribeAuthError(ex)}");
        }
        finally
        {
            armClient.ThrottleStatusChanged -= OnThrottleStatusChanged;
            IsSearching = false;
            ThrottleStatus = null;
            FlushPending();
            var s = counters.ToSummary();
            SearchStatus = $"Search {outcome} in {stopwatch.Elapsed.TotalSeconds:0.0}s. " + FormatCounters(s.RunCount, s.MatchCount, s.FetchCount, s.CacheHits, s.UnreadableCount);
            Log(SearchStatus);
        }
    }

    private static string FormatCounters(int runs, int matches, int fetched, int cached, int unreadable) =>
        $"{runs} run(s) searched, {matches} match(es) — {fetched} fetched, {cached} from cache" +
        (unreadable > 0 ? $", {unreadable} unreadable" : "") + ".";

    private void OnThrottleStatusChanged(ThrottleEvent ev)
    {
        lock (_throttledHosts)
        {
            if (ev.IsWaiting)
                _throttledHosts[ev.Host] = ev.RetryAt;
            else
                _throttledHosts.Remove(ev.Host);
        }
        if (ev.IsWaiting)
            _pendingLog.Enqueue($"HTTP 429 from {ev.Host}; waiting {ev.Delay.TotalSeconds:0}s before retrying.");
    }

    private void FlushPending()
    {
        while (_pendingLog.TryDequeue(out var msg))
            Log(msg);

        var added = 0;
        while (added < 500 && _pendingMatches.TryDequeue(out var match))
        {
            InsertSorted(match);
            added++;
        }

        if (IsSearching && _counters is { } c)
        {
            var latest = c.LatestRunStart is { } l ? $"at {l.ToLocalTime():yyyy-MM-dd HH:mm}  |  " : "";
            SearchStatus = $"Searching... {latest}" + FormatCounters(c.Runs, c.Matches, c.Fetched, c.FromCache, c.Unreadable);

            lock (_throttledHosts)
            {
                if (_throttledHosts.Count == 0)
                {
                    ThrottleStatus = null;
                }
                else
                {
                    var (host, retryAt) = _throttledHosts.MaxBy(kv => kv.Value);
                    var remaining = retryAt - DateTimeOffset.UtcNow;
                    ThrottleStatus = $"Rate limited (HTTP 429) by {host} — retrying in {Math.Max(0, Math.Ceiling(remaining.TotalSeconds)):0}s";
                }
            }
        }
    }

    private void InsertSorted(SearchMatch match)
    {
        // Newest first; runs arrive mostly in order so search from the end.
        var i = Results.Count;
        while (i > 0 && Results[i - 1].StartTime < match.StartTime)
            i--;
        Results.Insert(i, match);
    }

    private void ClearDetailState()
    {
        RunSteps.Clear();
        SelectedStep = null;
        SelectedRunDetail = null;
        ActivePayloadText = null;
        ActiveJsonTree = [];
        DetailMessage = null;
        RunSummaryText = null;
        OnPropertyChanged(nameof(ShowJsonTree));
        OnPropertyChanged(nameof(ShowRichText));
    }

    partial void OnSelectedResultChanged(SearchMatch? value)
    {
        ClearDetailState();
        if (value is not null)
            _ = LoadDetailAsync(value);
    }

    partial void OnSelectedStepChanged(RunStepViewModel? value)
    {
        if (value is not null)
        {
            if (value.OutputMatchCount > 0)
                ShowInputsTab = false;
            else if (value.InputMatchCount > 0)
                ShowInputsTab = true;
            else if (value.HasOutputs)
                ShowInputsTab = false;
            else if (value.HasInputs)
                ShowInputsTab = true;
            else
                ShowInputsTab = false;
        }
        RefreshActivePayload();
    }

    partial void OnIsStepsViewChanged(bool value) => RefreshActivePayload();
    partial void OnIsTreeViewChanged(bool value) => RefreshActivePayload();
    partial void OnShowInputsTabChanged(bool value) => RefreshActivePayload();
    partial void OnPrettyPrintChanged(bool value) => RefreshActivePayload();

    partial void OnSearchTermChanged(string? value)
    {
        if (SelectedRunDetail is not null && IsStepsView && IsTreeView)
            RefreshActivePayload();
    }

    partial void OnMatchCaseChanged(bool value)
    {
        if (SelectedRunDetail is not null && IsStepsView && IsTreeView)
            RefreshActivePayload();
    }

    private void RefreshActivePayload()
    {
        if (SelectedRunDetail is null)
        {
            ActivePayloadText = null;
            ActiveJsonTree = [];
            OnPropertyChanged(nameof(ShowJsonTree));
            OnPropertyChanged(nameof(ShowRichText));
            return;
        }

        string? raw;
        if (IsStepsView && SelectedStep is not null)
        {
            raw = ShowInputsTab ? SelectedStep.Inputs : SelectedStep.Outputs;
            if (string.IsNullOrEmpty(raw))
            {
                DetailMessage = ShowInputsTab ? "(No inputs for this step.)" : "(No outputs for this step.)";
                ActivePayloadText = null;
                ActiveJsonTree = [];
                OnPropertyChanged(nameof(ShowJsonTree));
                OnPropertyChanged(nameof(ShowRichText));
                return;
            }
            DetailMessage = null;
        }
        else
        {
            raw = SelectedRunDetail.RawContent;
            if (string.IsNullOrEmpty(raw))
            {
                DetailMessage = "(This run has no inputs or outputs.)";
                ActivePayloadText = null;
                ActiveJsonTree = [];
                OnPropertyChanged(nameof(ShowJsonTree));
                OnPropertyChanged(nameof(ShowRichText));
                return;
            }
            DetailMessage = null;
        }

        ActivePayloadText = PrettyPrint ? ContentFormatter.PrettyPrint(raw) : raw;
        ActiveJsonTree = IsStepsView && IsTreeView
            ? JsonTreeBuilder.Build(raw, SearchTerm, MatchCase)
            : [];
        OnPropertyChanged(nameof(ShowJsonTree));
        OnPropertyChanged(nameof(ShowRichText));
    }

    [RelayCommand]
    private void SelectOutputsTab() => ShowInputsTab = false;

    [RelayCommand]
    private void SelectInputsTab() => ShowInputsTab = true;

    [RelayCommand]
    private void ExpandAllTree() => JsonTreeBuilder.SetExpandedRecursive(ActiveJsonTree, expanded: true);

    [RelayCommand]
    private void CollapseAllTree() => JsonTreeBuilder.SetExpandedRecursive(ActiveJsonTree, expanded: false);

    [RelayCommand(CanExecute = nameof(CanCopyActivePayload))]
    private void CopyActivePayload()
    {
        if (!string.IsNullOrEmpty(ActivePayloadText))
            Clipboard.SetText(ActivePayloadText);
    }

    private async Task LoadDetailAsync(SearchMatch match)
    {
        if (_session is null || SelectedTenant is not { } tenant || _lastRequest is not { } request) return;
        var ct = Restart(ref _detailCts);
        IsLoadingDetail = true;
        try
        {
            RunDetail detail;
            if (UseCache && RunCache.IsTerminal(match.Status) && _detailCache.TryGetValue(match.RunName, out var memCached))
            {
                detail = memCached;
            }
            else
            {
                var searcher = new RunSearcher(_session.GetArmClient(tenant.TenantId));
                try
                {
                    detail = await Task.Run(() => searcher.LoadRunDetailAsync(request, match, ct), ct);
                }
                catch (Exception) when (UseCache && !ct.IsCancellationRequested)
                {
                    var cachedContent = await Task.Run(() => searcher.LoadRunContentAsync(request, match, ct), ct);
                    if (cachedContent is null)
                        throw;
                    detail = new RunDetail(match.RunName, match.Status, match.StartTime, [], cachedContent);
                }

                if (ct.IsCancellationRequested) return;
                if (UseCache && RunCache.IsTerminal(detail.Status))
                    _detailCache[match.RunName] = detail;
            }

            SelectedRunDetail = detail;
            RunSteps.Clear();

            var stepsSource = detail.Steps;
            if (stepsSource.Count == 0 && !string.IsNullOrEmpty(detail.RawContent))
            {
                stepsSource =
                [
                    new RunStepDetail("Run content", false, detail.Status, detail.StartTime, null, null, null, null, detail.RawContent)
                ];
            }

            foreach (var step in stepsSource)
                RunSteps.Add(new RunStepViewModel(step, SearchTerm, MatchCase));

            var failedCount = RunSteps.Count(s => s.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase));
            RunSummaryText = RunSteps.Count > 0
                ? $"{RunSteps.Count} {(RunSteps.Count == 1 ? "step" : "steps")}" + (failedCount > 0 ? $" · {failedCount} failed" : "")
                : null;

            if (RunSteps.Count == 0 && string.IsNullOrEmpty(detail.RawContent))
            {
                DetailMessage = "(This run has no inputs or outputs.)";
                ActivePayloadText = null;
                ActiveJsonTree = [];
                OnPropertyChanged(nameof(ShowJsonTree));
                OnPropertyChanged(nameof(ShowRichText));
            }
            else
            {
                SelectedStep = RunSteps.FirstOrDefault(s => s.HasMatches)
                               ?? RunSteps.FirstOrDefault(s => s.Status.Equals("Failed", StringComparison.OrdinalIgnoreCase))
                               ?? RunSteps.FirstOrDefault();
                RefreshActivePayload();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                DetailMessage = $"(Failed to load run content: {ex.Message})";
                OnPropertyChanged(nameof(ShowJsonTree));
                OnPropertyChanged(nameof(ShowRichText));
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested) IsLoadingDetail = false;
        }
    }

    private bool CanClearCache() => SelectedWorkflow is not null && !IsSearching;

    [RelayCommand(CanExecute = nameof(CanClearCache))]
    private async Task ClearCacheAsync()
    {
        if (SelectedLogicApp is not { } app || SelectedWorkflow is not { } workflow) return;
        if (MessageBox.Show(
                $"Delete all cached runs for {app.Name}/{workflow.Name}?\n\nThe cache is shared with the LogicAppQuery CLI.",
                "Clear cache", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        try
        {
            await using var cache = await RunCache.LoadAsync(app.Name, workflow.Name);
            var removed = await cache.ClearAsync();
            _detailCache.Clear();
            Log($"Removed {removed} cached run(s) for {app.Name}/{workflow.Name}.");
        }
        catch (Exception ex)
        {
            ShowError($"Could not clear cache: {ex.Message}");
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelectedResult))]
    private void CopyRunId()
    {
        if (SelectedResult is { } r)
            Clipboard.SetText(r.RunName);
    }

    private bool HasSelectedResult() => SelectedResult is not null;

    private bool CanOpenInPortal() => SelectedWorkflow is not null;

    [RelayCommand(CanExecute = nameof(CanOpenInPortal))]
    private void OpenInPortal()
    {
        if (SelectedTenant is not { } tenant || SelectedSubscription is not { } sub ||
            SelectedLogicApp is not { } app || SelectedWorkflow is not { } workflow)
            return;

        var url = $"https://portal.azure.com/#@{tenant.TenantId}/resource/subscriptions/{sub.SubscriptionId}" +
                  $"/resourceGroups/{Uri.EscapeDataString(app.ResourceGroup)}/providers/Microsoft.Web/sites/{Uri.EscapeDataString(app.Name)}" +
                  $"/workflows/{Uri.EscapeDataString(workflow.Name)}";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    [RelayCommand]
    private void DismissError() => ErrorMessage = null;

    // ---------- Helpers ----------

    private static CancellationToken Restart(ref CancellationTokenSource? cts)
    {
        cts?.Cancel();
        cts?.Dispose();
        cts = new CancellationTokenSource();
        return cts.Token;
    }

    private void CancelAll()
    {
        SearchCancelCommand.Execute(null);
        _subscriptionsCts?.Cancel();
        _appsCts?.Cancel();
        _workflowsCts?.Cancel();
        _detailCts?.Cancel();
    }

    private static string DescribeAuthError(Exception ex) => ex switch
    {
        AuthenticationFailedException => $"{ex.Message} (you may need to sign in to this tenant again, e.g. 'az login --tenant <id>' or sign out and sign in again)",
        _ => ex.Message
    };

    private void ShowError(string message)
    {
        ErrorMessage = message;
        Log("ERROR: " + message);
    }

    private void Log(string message)
    {
        LogEntries.Add($"{DateTime.Now:HH:mm:ss}  {message}");
        while (LogEntries.Count > 1000)
            LogEntries.RemoveAt(0);
    }

    public void Dispose()
    {
        CancelAll();
        _progressTimer.Stop();
        _session?.Dispose();
    }
}
