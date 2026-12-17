using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using LogicAppQueryGui.Services;

namespace LogicAppQueryGui.Tests;

internal sealed class FakeArmClient : IArmClient
{
    public List<WorkflowRun> Runs { get; } = [];
    public Dictionary<string, string> ActionOutputs { get; } = [];
    public Dictionary<string, List<WorkflowAction>> DetailedActions { get; } = [];
    public int ListActionsCalls;

    public Task<string> DiscoverResourceGroupAsync(string subscriptionId, string appName, CancellationToken ct) => Task.FromResult("rg");

    public async IAsyncEnumerable<WorkflowRun> ListRunsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName,
        DateTimeOffset? start, DateTimeOffset? end, [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var run in Runs)
        {
            await Task.Yield();
            if ((start is null || run.Properties.StartTime >= start) && (end is null || run.Properties.StartTime <= end))
                yield return run;
        }
    }

    public async IAsyncEnumerable<WorkflowAction> ListActionsAsync(string subscriptionId, string resourceGroup, string appName, string workflowName,
        string runName, [EnumeratorCancellation] CancellationToken ct = default)
    {
        Interlocked.Increment(ref ListActionsCalls);
        await Task.Yield();
        if (DetailedActions.TryGetValue(runName, out var detailed))
        {
            foreach (var action in detailed)
                yield return action;
        }
        else if (ActionOutputs.TryGetValue(runName, out var output))
        {
            using var doc = JsonDocument.Parse(output);
            yield return new WorkflowAction(new WorkflowActionProperties(null, null, null, doc.RootElement.Clone()));
        }
    }

    public Task<string?> FetchContentAsync(ContentLink link, CancellationToken ct) => Task.FromResult<string?>(null);

    public void AddRun(string name, string status, DateTimeOffset start, string outputJson)
    {
        Runs.Add(new WorkflowRun(name, new WorkflowRunProperties(status, start, null)));
        ActionOutputs[name] = outputJson;
    }
}

public sealed class RunSearcherTests : IDisposable
{
    private readonly string _cacheDir = Path.Combine(Path.GetTempPath(), "LogicAppQueryGuiTests", Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset T0 = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static SearchRequest Request(string term, bool useCache = true, bool matchCase = false, IReadOnlyCollection<string>? statuses = null) =>
        new("sub", "rg", "app", "wf", term, null, null, useCache, matchCase, statuses);

    private async Task<(SearchSummary Summary, List<SearchMatch> Matches)> RunAsync(FakeArmClient arm, SearchRequest request)
    {
        var matches = new List<SearchMatch>();
        var summary = await new RunSearcher(arm, _cacheDir).SearchAsync(
            request, new SearchCounters(), m => { lock (matches) matches.Add(m); }, null, CancellationToken.None);
        return (summary, matches);
    }

    [Fact]
    public async Task Search_FindsMatches_AndServesTerminalRunsFromCacheOnSecondSearch()
    {
        var arm = new FakeArmClient();
        arm.AddRun("run1", "Succeeded", T0, """{"orderId":"ABC-123"}""");
        arm.AddRun("run2", "Failed", T0.AddMinutes(1), """{"orderId":"XYZ-999"}""");
        arm.AddRun("run3", "Running", T0.AddMinutes(2), """{"orderId":"abc-123"}""");

        var (first, matches) = await RunAsync(arm, Request("abc-123"));

        Assert.Equal(3, first.RunCount);
        Assert.Equal(2, first.MatchCount);
        Assert.Equal(3, first.FetchCount);
        Assert.Equal(0, first.CacheHits);
        Assert.Equal(["run1", "run3"], matches.Select(m => m.RunName).Order());
        Assert.Contains("ABC-123", matches.Single(m => m.RunName == "run1").Snippet);

        arm.ListActionsCalls = 0;
        var (second, _) = await RunAsync(arm, Request("XYZ"));

        Assert.Equal(1, second.MatchCount);
        Assert.Equal(2, second.CacheHits);  // run1 + run2 are terminal
        Assert.Equal(1, second.FetchCount); // run3 is still running and must be refetched
        Assert.Equal(1, arm.ListActionsCalls);
    }

    [Fact]
    public async Task Search_WithCacheDisabled_DoesNotCreateCache()
    {
        var arm = new FakeArmClient();
        arm.AddRun("run1", "Succeeded", T0, """{"a":"needle"}""");

        var (summary, _) = await RunAsync(arm, Request("needle", useCache: false));

        Assert.Equal(1, summary.MatchCount);
        Assert.False(File.Exists(Path.Combine(_cacheDir, "LogicAppQuery.db")));
    }

    [Fact]
    public async Task Search_EmptyTerm_ListsAllRunsWithoutFetchingContent()
    {
        var arm = new FakeArmClient();
        arm.AddRun("run1", "Succeeded", T0, "{}");
        arm.AddRun("run2", "Failed", T0.AddMinutes(1), "{}");

        var (summary, matches) = await RunAsync(arm, Request(""));

        Assert.Equal(2, summary.MatchCount);
        Assert.Equal(2, matches.Count);
        Assert.Equal(0, arm.ListActionsCalls);
    }

    [Fact]
    public async Task Search_AppliesStatusFilterAndMatchCase()
    {
        var arm = new FakeArmClient();
        arm.AddRun("run1", "Succeeded", T0, """{"a":"Needle"}""");
        arm.AddRun("run2", "Failed", T0.AddMinutes(1), """{"a":"Needle"}""");
        arm.AddRun("run3", "Failed", T0.AddMinutes(2), """{"a":"needle"}""");

        var (summary, matches) = await RunAsync(arm, Request("Needle", matchCase: true, statuses: ["failed"]));

        Assert.Equal(2, summary.RunCount);
        Assert.Equal(1, summary.SkippedByStatus);
        Assert.Equal("run2", Assert.Single(matches).RunName);
    }

    [Fact]
    public async Task Search_AppliesMultipleStatusFilters_AndEmptyCollectionAllowsAll()
    {
        var arm = new FakeArmClient();
        arm.AddRun("run1", "Succeeded", T0, """{"a":"x"}""");
        arm.AddRun("run2", "Failed", T0.AddMinutes(1), """{"a":"x"}""");
        arm.AddRun("run3", "TimedOut", T0.AddMinutes(2), """{"a":"x"}""");
        arm.AddRun("run4", "Cancelled", T0.AddMinutes(3), """{"a":"x"}""");

        var (multiSummary, multiMatches) = await RunAsync(arm, Request("", statuses: ["Failed", "TimedOut"]));
        Assert.Equal(2, multiSummary.RunCount);
        Assert.Equal(2, multiSummary.SkippedByStatus);
        Assert.Equal(["run2", "run3"], multiMatches.Select(m => m.RunName).Order());

        var (emptySummary, emptyMatches) = await RunAsync(arm, Request("", statuses: []));
        Assert.Equal(4, emptySummary.RunCount);
        Assert.Equal(0, emptySummary.SkippedByStatus);
        Assert.Equal(4, emptyMatches.Count);
    }

    [Fact]
    public async Task LoadRunDetail_OrdersTriggerAndActionsChronologically_AndFormatsErrors()
    {
        var arm = new FakeArmClient();
        using var trigDoc = JsonDocument.Parse("""{"body":"hello"}""");
        using var in1 = JsonDocument.Parse("""{"method":"POST","uri":"https://example.test/api"}""");
        using var out1 = JsonDocument.Parse("""{"statusCode":500}""");
        using var err1 = JsonDocument.Parse("""{"code":"BadGateway","message":"Upstream timed out"}""");
        using var out2 = JsonDocument.Parse("""{"ok":true}""");

        arm.Runs.Add(new WorkflowRun(
            "run-detail",
            new WorkflowRunProperties(
                "Failed",
                T0,
                new WorkflowRunTrigger(
                    OutputsLink: null,
                    Outputs: trigDoc.RootElement.Clone(),
                    Name: "manual",
                    Status: "Succeeded",
                    StartTime: T0,
                    EndTime: T0.AddMilliseconds(50)))));

        // Intentionally add out of chronological order
        arm.DetailedActions["run-detail"] =
        [
            new WorkflowAction(
                new WorkflowActionProperties(null, null, in1.RootElement.Clone(), out1.RootElement.Clone(), "Failed", T0.AddSeconds(2), T0.AddSeconds(4), "500", err1.RootElement.Clone()),
                Name: "Call_API"),
            new WorkflowAction(
                new WorkflowActionProperties(null, null, null, out2.RootElement.Clone(), "Succeeded", T0.AddSeconds(1), T0.AddSeconds(1.5)),
                Name: "Prepare_Payload")
        ];

        var match = new SearchMatch("run-detail", "Failed", T0, "");
        var detail = await new RunSearcher(arm, _cacheDir).LoadRunDetailAsync(Request("", useCache: false), match, CancellationToken.None);

        Assert.Equal(["manual", "Prepare_Payload", "Call_API"], detail.Steps.Select(s => s.Name));
        Assert.True(detail.Steps[0].IsTrigger);
        Assert.False(detail.Steps[1].IsTrigger);
        Assert.Equal("BadGateway: Upstream timed out", detail.Steps[2].Error);
        Assert.Contains("POST", detail.Steps[2].Inputs);
        Assert.Contains("500", detail.Steps[2].Outputs);
        Assert.Contains("\"body\":\"hello\"", detail.RawContent);
    }

    [Fact]
    public async Task LoadRunContent_ReturnsCachedContentForTerminalRun()
    {
        var arm = new FakeArmClient();
        arm.AddRun("run1", "Succeeded", T0, """{"a":"needle"}""");
        var (_, matches) = await RunAsync(arm, Request("needle"));
        arm.ListActionsCalls = 0;

        var content = await new RunSearcher(arm, _cacheDir).LoadRunContentAsync(Request("needle"), matches[0], CancellationToken.None);

        Assert.Contains("needle", content);
        Assert.Equal(0, arm.ListActionsCalls);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_cacheDir, recursive: true); } catch (IOException) { }
    }
}

public sealed class ArmClientSubscriptionTests
{
    private sealed class StaticCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task ListSubscriptions_ReturnsOnlySubscriptionsOfRequestedTenant_SortedByName()
    {
        const string json = """
        {"value":[
          {"subscriptionId":"s1","displayName":"Zeta","state":"Enabled","tenantId":"t1"},
          {"subscriptionId":"s2","displayName":"Other","state":"Enabled","tenantId":"t2"},
          {"subscriptionId":"s3","displayName":"Alpha","state":"Enabled","tenantId":"T1"}
        ]}
        """;
        using var http = new HttpClient(new StubHandler(json));
        var client = new ArmClient(new StaticCredential(), http);

        var subs = await client.ListSubscriptionsAsync("t1");

        Assert.Equal(["Alpha", "Zeta"], subs.Select(s => s.DisplayName));
    }
}

public sealed class FallbackTokenCredentialTests
{
    private sealed class CountingCredential(Func<AccessToken> result) : TokenCredential
    {
        public int Calls;
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            return result();
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    [Fact]
    public async Task FallsThroughOnAuthenticationFailure_AndSticksToWorkingCredential()
    {
        var failing = new CountingCredential(() => throw new AuthenticationFailedException("az: needs re-login"));
        var working = new CountingCredential(() => new AccessToken("tok", DateTimeOffset.UtcNow.AddHours(1)));
        var credential = new FallbackTokenCredential(failing, working);
        var ctx = new TokenRequestContext(["scope"]);

        Assert.Equal("tok", (await credential.GetTokenAsync(ctx, default)).Token);
        Assert.Equal("tok", (await credential.GetTokenAsync(ctx, default)).Token);

        Assert.Equal(1, failing.Calls);
        Assert.Equal(2, working.Calls);
    }

    [Fact]
    public async Task ThrowsWithAllErrors_WhenEveryCredentialFails()
    {
        var a = new CountingCredential(() => throw new CredentialUnavailableException("cli missing"));
        var b = new CountingCredential(() => throw new AuthenticationFailedException("browser closed"));

        var ex = await Assert.ThrowsAsync<AuthenticationFailedException>(
            () => new FallbackTokenCredential(a, b).GetTokenAsync(new TokenRequestContext(["scope"]), default).AsTask());

        Assert.Contains("cli missing", ex.Message);
        Assert.Contains("browser closed", ex.Message);
    }
}

public sealed class HelperTests
{
    [Fact]
    public void PrettyPrint_FormatsConcatenatedJsonDocuments()
    {
        var result = ContentFormatter.PrettyPrint("{\"a\":1}\n[1,2]\n\"text\"");

        Assert.Contains("\"a\": 1", result);
        Assert.Contains("\"text\"", result);
        Assert.Equal(3, result.Split(Environment.NewLine + Environment.NewLine).Length);
    }

    [Fact]
    public void PrettyPrint_ReturnsOriginalForNonJson()
    {
        const string content = "{\"a\":1}\nplain text <xml/>";
        Assert.Equal(content, ContentFormatter.PrettyPrint(content));
    }

    [Fact]
    public void DateInput_DateOnlyEndIncludesWholeDay()
    {
        Assert.True(DateInput.TryParse("2025-03-04", isEnd: true, out var end));
        Assert.Equal(new DateTime(2025, 3, 4, 23, 59, 59), end!.Value.LocalDateTime.AddTicks(-(end.Value.LocalDateTime.Ticks % TimeSpan.TicksPerSecond)));

        Assert.True(DateInput.TryParse("2025-03-04", isEnd: false, out var start));
        Assert.Equal(new DateTime(2025, 3, 4), start!.Value.LocalDateTime);

        Assert.True(DateInput.TryParse("  ", isEnd: false, out var empty));
        Assert.Null(empty);

        Assert.False(DateInput.TryParse("not a date", isEnd: false, out _));
    }

    [Fact]
    public void JwtClaims_ReadsUserPrincipalName()
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var jwt = $"{B64("{\"alg\":\"none\"}")}.{B64("{\"name\":\"Jane\",\"upn\":\"jane@contoso.com\"}")}.sig";

        Assert.Equal("jane@contoso.com", JwtClaims.GetDisplayName(jwt));
        Assert.Null(JwtClaims.GetDisplayName("garbage"));
    }
}

public sealed class CollectionSyncTests
{
    [Fact]
    public void SyncTo_RemovesAndInserts_WithoutRemovingRetainedItems()
    {
        var a = new object(); var b = new object(); var c = new object(); var d = new object();
        var target = new System.Collections.ObjectModel.ObservableCollection<object> { a, b, c };
        var removed = new List<object>();
        target.CollectionChanged += (_, e) => { if (e.OldItems is { } old) removed.AddRange(old.Cast<object>()); };

        LogicAppQueryGui.ViewModels.CollectionSync.SyncTo(target, [a, c, d]);
        Assert.Equal([a, c, d], target);
        Assert.Equal([b], removed);

        LogicAppQueryGui.ViewModels.CollectionSync.SyncTo(target, [a, b, c, d]);
        Assert.Equal([a, b, c, d], target);
        Assert.Equal([b], removed);
    }
}

public sealed class JsonTreeAndTenantTests
{
    [Fact]
    public void JsonTreeBuilder_CollapsesHeadersUnlessMatching_AndExpandsMatchAncestors()
    {
        const string json = """
        {
          "headers": { "x-trace": "123", "x-target": "needle" },
          "body": { "nested": { "deep": { "value": "needle" } } },
          "items": [1, true, null]
        }
        """;

        var withoutTerm = JsonTreeBuilder.Build(json);
        var headersWithout = withoutTerm.Single(n => n.Key == "headers");
        Assert.False(headersWithout.IsExpanded);

        var withTerm = JsonTreeBuilder.Build(json, "needle", matchCase: false);
        var headersWith = withTerm.Single(n => n.Key == "headers");
        var bodyWith = withTerm.Single(n => n.Key == "body");
        Assert.True(headersWith.IsExpanded);
        Assert.True(headersWith.ContainsMatch);
        Assert.True(bodyWith.IsExpanded);
        Assert.True(bodyWith.Children.Single(c => c.Key == "nested").IsExpanded);
    }

    [Fact]
    public void JsonTreeBuilder_FallsBackToRawNodeForNonJson()
    {
        var nodes = JsonTreeBuilder.Build("plain text payload", "payload");
        var node = Assert.Single(nodes);
        Assert.Equal(JsonNodeKind.RawText, node.Kind);
        Assert.True(node.ContainsMatch);
    }

    [Fact]
    public void TenantItem_IsVisibleInvokesToggleCallback_WithoutMutatingDirectly()
    {
        var tenant = new AzureTenant("t-1", "Contoso", "contoso.com");
        LogicAppQueryGui.ViewModels.TenantItem? toggled = null;
        var item = new LogicAppQueryGui.ViewModels.TenantItem(tenant, isHidden: false, t =>
        {
            toggled = t;
            t.IsHidden = !t.IsHidden;
        });

        Assert.True(item.IsVisible);
        item.IsVisible = false;

        Assert.Same(item, toggled);
        Assert.True(item.IsHidden);
        Assert.False(item.IsVisible);
    }

    [Fact]
    public void AppVersion_FormatWindowTitle_StripsBuildMetadata()
    {
        Assert.Equal("Logic App Query v0.9.0", AppVersion.FormatWindowTitle("0.9.0+abc1234", null));
    }

    [Fact]
    public void AppVersion_FormatWindowTitle_PreservesPlainVersion()
    {
        Assert.Equal("Logic App Query v1.2.0", AppVersion.FormatWindowTitle("1.2.0", null));
    }

    [Fact]
    public void AppVersion_FormatWindowTitle_FallsBackToAssemblyVersion()
    {
        Assert.Equal("Logic App Query v1.3.0", AppVersion.FormatWindowTitle(null, new Version(1, 3, 0, 0)));
        Assert.Equal("Logic App Query v1.3.0", AppVersion.FormatWindowTitle("   ", new Version(1, 3, 0, 0)));
    }

    [Fact]
    public void AppVersion_FormatWindowTitle_FallsBackToBaseTitleWhenNoVersionsPresent()
    {
        Assert.Equal("Logic App Query", AppVersion.FormatWindowTitle(null, null));
    }

    [Fact]
    public void AppVersion_WindowTitle_IncludesVersionPrefix()
    {
        Assert.StartsWith("Logic App Query v", AppVersion.WindowTitle);
    }
}
