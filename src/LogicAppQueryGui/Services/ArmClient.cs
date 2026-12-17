using Azure.Core;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LogicAppQueryGui.Services;

public sealed partial class ArmClient(TokenCredential credential, HttpClient http, string baseUrl = "https://management.azure.com") : IArmClient
{
    [GeneratedRegex(@"^[a-zA-Z0-9\-]+$")]
    private static partial Regex AppNameRegex();
    const long MaxInputSizeBytes = 5 * 1024 * 1024; // 5 MB

    private readonly string _baseUrl = baseUrl.TrimEnd('/');
    private readonly string _armScope = $"{baseUrl.TrimEnd('/')}/.default";
    private readonly string _armHost = new Uri(baseUrl).Host;
    private readonly ConcurrentDictionary<string, byte> _workflowHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _hostThrottleUntilTicks = new(StringComparer.OrdinalIgnoreCase);

    public event Action<ThrottleEvent>? ThrottleStatusChanged;

    private Task<AccessToken>? _tokenTask;
    private readonly object _tokenLock = new();

    private static bool NeedsNewToken(Task<AccessToken>? task)
    {
        return task is null || task.IsFaulted || task.IsCanceled ||
               (task.IsCompletedSuccessfully && task.Result.ExpiresOn <= DateTimeOffset.UtcNow.AddMinutes(5));
    }

    async ValueTask<string> GetBearerTokenAsync(CancellationToken ct)
    {
        var task = _tokenTask;

        if (NeedsNewToken(task))
        {
            lock (_tokenLock)
            {
                task = _tokenTask;
                if (NeedsNewToken(task))
                {
                    _tokenTask = task = credential.GetTokenAsync(new TokenRequestContext([_armScope]), CancellationToken.None).AsTask();
                }
            }
        }

        var token = await task!.WaitAsync(ct);
        return token.Token;
    }

    internal static TimeSpan GetRetryDelay(HttpResponseMessage response, int retryCount, DateTimeOffset now)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        if (retryAfter?.Date is { } date)
            return date > now ? date - now : TimeSpan.Zero;

        return TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(retryCount, 6))));
    }

    private DateTimeOffset RecordHostThrottle(string host, DateTimeOffset retryNow, TimeSpan delay)
    {
        var maxDelay = DateTimeOffset.MaxValue - retryNow;
        var candidateRetryAt = delay < maxDelay ? retryNow + delay : DateTimeOffset.MaxValue;
        var targetTicks = candidateRetryAt.UtcTicks;
        var effectiveTicks = _hostThrottleUntilTicks.AddOrUpdate(
            host,
            targetTicks,
            (_, existingTicks) => Math.Max(existingTicks, targetTicks));
        return new DateTimeOffset(effectiveTicks, TimeSpan.Zero);
    }

    async Task<HttpResponseMessage> SendGetAsync(string uri, string? bearer, CancellationToken ct)
    {
        var host = new Uri(uri).Host;
        var retryCount = 0;
        var waitedUntilTicks = 0L;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var now = DateTimeOffset.UtcNow;
            if (_hostThrottleUntilTicks.TryGetValue(host, out var untilTicks) &&
                untilTicks > waitedUntilTicks &&
                untilTicks > now.UtcTicks)
            {
                var preflightDelay = new DateTimeOffset(untilTicks, TimeSpan.Zero) - now;
                await Task.Delay(preflightDelay, ct);
                waitedUntilTicks = untilTicks;
                continue;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (bearer is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != System.Net.HttpStatusCode.TooManyRequests)
                return response;

            var retryNow = DateTimeOffset.UtcNow;
            var delay = GetRetryDelay(response, retryCount, retryNow);
            response.Dispose();
            retryCount = Math.Min(retryCount + 1, 6);

            var retryAt = RecordHostThrottle(host, retryNow, delay);
            var effectiveDelay = retryAt > retryNow ? retryAt - retryNow : TimeSpan.Zero;

            ThrottleStatusChanged?.Invoke(new ThrottleEvent(host, effectiveDelay, retryAt, IsWaiting: true));
            try
            {
                await Task.Delay(effectiveDelay, ct);
            }
            finally
            {
                ThrottleStatusChanged?.Invoke(new ThrottleEvent(host, TimeSpan.Zero, retryAt, IsWaiting: false));
            }

            waitedUntilTicks = retryAt.UtcTicks;
        }
    }

    async Task<T> GetArmJsonAsync<T>(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) ||
            !parsedUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
            !parsedUri.Host.Equals(_armHost, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Invalid ARM API URL. URL must be a valid https URL for {_armHost}");
        }

        var bearer = await GetBearerTokenAsync(ct);
        using var resp = await SendGetAsync(url, bearer, ct);

        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException(
                $"Authentication failed (401) calling ARM API. " +
                $"Ensure you are signed in and have access to the selected tenant and subscription.");

        if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException(
                $"Access denied (403) calling ARM API. " +
                $"Ensure your account has at least Reader role on the subscription or Logic App resource.");

        if (!resp.IsSuccessStatusCode)
        {
            var content = await resp.Content.ReadAsStringAsync(ct);
            var safeContent = content.Length > 256 ? content[..256] + "..." : content;
            throw new HttpRequestException(
                $"ARM API request failed with status code {(int)resp.StatusCode} ({resp.ReasonPhrase}). " +
                $"URL: {url}\nContent: {safeContent}",
                inner: null,
                statusCode: resp.StatusCode);
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: ct)
            ?? throw new InvalidOperationException("Null response from ARM API.");
    }

    async IAsyncEnumerable<TItem> GetPaginatedAsync<TResponse, TItem>(
        string url,
        [EnumeratorCancellation] CancellationToken ct)
        where TResponse : IPageableResponse<TItem>
    {
        string? nextUrl = url;
        while (nextUrl is not null)
        {
            ct.ThrowIfCancellationRequested();
            var page = await GetArmJsonAsync<TResponse>(nextUrl, ct);
            foreach (var item in page.Value)
                yield return item;
            nextUrl = page.NextLink;
        }
    }

    public void RegisterWorkflowHost(string appName)
    {
        if (!AppNameRegex().IsMatch(appName))
        {
            throw new ArgumentException($"Invalid app name format: {appName}. Only alphanumeric characters and hyphens are allowed.", nameof(appName));
        }

        _workflowHosts.TryAdd($"{appName}.azurewebsites.net", 0);
    }

    internal static string ExtractSiteName(string resourceId)
    {
        ArgumentNullException.ThrowIfNull(resourceId);

        var lastSlash = resourceId.LastIndexOf('/');
        while (lastSlash >= 0 && lastSlash == resourceId.Length - 1)
        {
            resourceId = resourceId[..lastSlash];
            lastSlash = resourceId.LastIndexOf('/');
        }

        var name = lastSlash >= 0 ? resourceId[(lastSlash + 1)..] : resourceId;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException($"Could not extract site name from resource ID: {resourceId}");
        }

        return name;
    }

    public async Task<IReadOnlyList<AzureTenant>> ListTenantsAsync(CancellationToken ct = default)
    {
        var results = new List<AzureTenant>();
        await foreach (var t in GetPaginatedAsync<TenantListResponse, AzureTenant>($"{_baseUrl}/tenants?api-version=2022-12-01", ct))
            results.Add(t);
        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayLabel, b.DisplayLabel));
        return results;
    }

    public async Task<IReadOnlyList<AzureSubscription>> ListSubscriptionsAsync(string? tenantId, CancellationToken ct = default)
    {
        var results = new List<AzureSubscription>();
        await foreach (var s in GetPaginatedAsync<SubscriptionListResponse, AzureSubscription>($"{_baseUrl}/subscriptions?api-version=2022-12-01", ct))
        {
            // The token may be valid for several tenants (e.g. guest access); only show the requested one.
            if (tenantId is null || s.TenantId is null || s.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
                results.Add(s);
        }
        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        return results;
    }

    public async IAsyncEnumerable<LogicAppSite> ListLogicAppsAsync(
        string subscriptionId,
        string? resourceGroup,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var filter = Uri.EscapeDataString("resourceType eq 'Microsoft.Web/sites'");
        var url = !string.IsNullOrWhiteSpace(resourceGroup)
            ? $"{_baseUrl}/subscriptions/{Uri.EscapeDataString(subscriptionId)}/resourceGroups/{Uri.EscapeDataString(resourceGroup.Trim())}/resources?$filter={filter}&api-version=2021-04-01"
            : $"{_baseUrl}/subscriptions/{Uri.EscapeDataString(subscriptionId)}/resources?$filter={filter}&api-version=2021-04-01";

        await foreach (var item in GetPaginatedAsync<ResourceListResponse, ResourceItem>(url, ct))
        {
            if (item.Kind?.Contains("workflowapp", StringComparison.OrdinalIgnoreCase) != true)
                continue;

            var rg = ExtractResourceGroup(item.Id);
            var name = !string.IsNullOrWhiteSpace(item.Name) ? item.Name : ExtractSiteName(item.Id);
            yield return new LogicAppSite(name, rg, item.Location ?? string.Empty);
        }
    }

    public async Task<IReadOnlyList<WorkflowSummary>> ListWorkflowsAsync(
        string subscriptionId,
        string resourceGroup,
        string appName,
        CancellationToken ct = default)
    {
        if (!AppNameRegex().IsMatch(appName))
        {
            throw new ArgumentException($"Invalid app name format: {appName}. Only alphanumeric characters and hyphens are allowed.", nameof(appName));
        }

        var results = new List<WorkflowSummary>();
        string? nextUrl = $"{_baseUrl}/subscriptions/{Uri.EscapeDataString(subscriptionId)}/resourceGroups/{Uri.EscapeDataString(resourceGroup)}" +
                          $"/providers/Microsoft.Web/sites/{Uri.EscapeDataString(appName)}" +
                          $"/hostruntime/runtime/webhooks/workflow/api/management/workflows?api-version=2018-11-01";

        while (nextUrl is not null)
        {
            ct.ThrowIfCancellationRequested();
            using var doc = await GetArmJsonAsync<JsonDocument>(nextUrl, ct);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    if (ParseWorkflowSummary(element) is { } summary)
                        results.Add(summary);
                }
                nextUrl = null;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyIgnoreCase(doc.RootElement, "value", out var valueElement) &&
                    valueElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var element in valueElement.EnumerateArray())
                    {
                        if (ParseWorkflowSummary(element) is { } summary)
                            results.Add(summary);
                    }
                }

                nextUrl = TryGetStringIgnoreCase(doc.RootElement, "nextLink");
            }
            else
            {
                nextUrl = null;
            }
        }

        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return results;
    }

    internal static WorkflowSummary? ParseWorkflowSummary(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;

        var rawName = TryGetStringIgnoreCase(element, "name");
        if (string.IsNullOrWhiteSpace(rawName))
            return null;

        var slashIndex = rawName.LastIndexOf('/');
        var name = slashIndex >= 0 && slashIndex < rawName.Length - 1
            ? rawName[(slashIndex + 1)..]
            : rawName;

        TryGetPropertyIgnoreCase(element, "properties", out var props);

        var kind = TryGetStringIgnoreCase(element, "kind")
                   ?? (props.ValueKind == JsonValueKind.Object ? TryGetStringIgnoreCase(props, "kind") : null)
                   ?? string.Empty;

        string? state = null;
        var isDisabled = TryGetBoolIgnoreCase(element, "isDisabled")
                         ?? (props.ValueKind == JsonValueKind.Object ? TryGetBoolIgnoreCase(props, "isDisabled") : null);
        if (isDisabled.HasValue)
        {
            state = isDisabled.Value ? "Disabled" : "Enabled";
        }
        else if (props.ValueKind == JsonValueKind.Object)
        {
            state = TryGetStringIgnoreCase(props, "flowState")
                    ?? TryGetStringIgnoreCase(props, "state");
        }

        JsonElement healthElement = default;
        var hasHealth = TryGetPropertyIgnoreCase(element, "health", out healthElement)
                        || (props.ValueKind == JsonValueKind.Object && TryGetPropertyIgnoreCase(props, "health", out healthElement));
        if (hasHealth && healthElement.ValueKind == JsonValueKind.Object)
        {
            var healthState = TryGetStringIgnoreCase(healthElement, "state");
            if (!string.IsNullOrWhiteSpace(healthState) &&
                !healthState.Equals("Healthy", StringComparison.OrdinalIgnoreCase))
            {
                state = !string.IsNullOrWhiteSpace(state) &&
                        !state.Contains(healthState, StringComparison.OrdinalIgnoreCase)
                    ? $"{state} ({healthState})"
                    : healthState;
            }
        }

        return new WorkflowSummary(name, kind, state ?? string.Empty);
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value))
                return true;

            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? TryGetStringIgnoreCase(JsonElement obj, string name)
    {
        return TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }

    private static bool? TryGetBoolIgnoreCase(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var el))
            return null;

        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    public async Task<string> DiscoverResourceGroupAsync(string subscriptionId, string appName, CancellationToken ct)
    {
        if (!AppNameRegex().IsMatch(appName))
        {
            throw new ArgumentException($"Invalid app name format: {appName}. Only alphanumeric characters and hyphens are allowed.", nameof(appName));
        }

        var escapedAppName = appName.Replace("'", "''");
        var filter = Uri.EscapeDataString($"name eq '{escapedAppName}' and resourceType eq 'Microsoft.Web/sites'");

        // Paginate the resources list — ARM can return empty first pages transiently.
        // Retry up to 3 times to handle eventual-consistency blips.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);

            string? nextUrl = $"{_baseUrl}/subscriptions/{Uri.EscapeDataString(subscriptionId)}/resources?$filter={filter}&api-version=2021-04-01";
            while (nextUrl is not null)
            {
                var page = await GetArmJsonAsync<ResourceListResponse>(nextUrl, ct);
                if (page.Value.Count > 0)
                {
                    var match = page.Value.Count > 1
                        ? page.Value.FirstOrDefault(r =>
                              r.Kind?.Contains("workflowapp", StringComparison.OrdinalIgnoreCase) == true)
                          ?? page.Value[0]
                        : page.Value[0];
                    var resourceGroup = ExtractResourceGroup(match.Id);
                    _workflowHosts.TryAdd($"{appName}.azurewebsites.net", 0);
                    return resourceGroup;
                }
                nextUrl = page.NextLink;
            }
        }

        throw new InvalidOperationException(
            $"No site named '{appName}' found in subscription '{subscriptionId}'. " +
            $"Verify the app name and that your account has access.");
    }

    [GeneratedRegex(@"(?i)/resourceGroups/+([^/]+)")]
    private static partial Regex ResourceGroupRegex();

    internal static string ExtractResourceGroup(string resourceId)
    {
        ArgumentNullException.ThrowIfNull(resourceId);

        var match = ResourceGroupRegex().Match(resourceId);
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        throw new InvalidOperationException($"Could not extract resource group from resource ID: {resourceId}");
    }

    private string BuildWorkflowBaseUrl(string subscriptionId, string resourceGroup, string appName, string workflowName)
    {
        return $"{_baseUrl}/subscriptions/{Uri.EscapeDataString(subscriptionId)}/resourceGroups/{Uri.EscapeDataString(resourceGroup)}" +
               $"/providers/Microsoft.Web/sites/{Uri.EscapeDataString(appName)}" +
               $"/hostruntime/runtime/webhooks/workflow/api/management" +
               $"/workflows/{Uri.EscapeDataString(workflowName)}";
    }

    public IAsyncEnumerable<WorkflowRun> ListRunsAsync(
        string subscriptionId,
        string resourceGroup,
        string appName,
        string workflowName,
        DateTimeOffset? start,
        DateTimeOffset? end,
        CancellationToken ct = default)
    {
        var baseUrl = BuildWorkflowBaseUrl(subscriptionId, resourceGroup, appName, workflowName);
        var url = $"{baseUrl}/runs?api-version=2018-11-01";

        var filters = new List<string>();
        if (start.HasValue) filters.Add($"StartTime ge {start.Value.UtcDateTime:O}");
        if (end.HasValue) filters.Add($"StartTime le {end.Value.UtcDateTime:O}");
        if (filters.Count > 0)
            url += $"&$filter={Uri.EscapeDataString(string.Join(" and ", filters))}";

        return GetPaginatedAsync<RunsListResponse, WorkflowRun>(url, ct);
    }

    public IAsyncEnumerable<WorkflowAction> ListActionsAsync(
        string subscriptionId,
        string resourceGroup,
        string appName,
        string workflowName,
        string runName,
        CancellationToken ct = default)
    {
        var baseUrl = BuildWorkflowBaseUrl(subscriptionId, resourceGroup, appName, workflowName);
        var url = $"{baseUrl}/runs/{Uri.EscapeDataString(runName)}/actions?api-version=2018-11-01";

        return GetPaginatedAsync<ActionListResponse, WorkflowAction>(url, ct);
    }

    private bool IsAllowedHost(string host)
    {
        return host.Equals(_armHost, StringComparison.OrdinalIgnoreCase) ||
               _workflowHosts.ContainsKey(host) ||
               host.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".file.core.windows.net", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string?> FetchContentAsync(ContentLink link, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(link.Uri)) return null;
        if (link.ContentSize > MaxInputSizeBytes) return null;

        if (!Uri.TryCreate(link.Uri, UriKind.Absolute, out var parsedUri) ||
            parsedUri.Scheme != Uri.UriSchemeHttps ||
            !IsAllowedHost(parsedUri.Host))
        {
            return null;
        }

        // Blob/file storage SAS URLs don't accept a Bearer header. We can skip the bearer token
        // retrieval and the first failed request attempt if we detect a signature in the URI.
        if (link.Uri.Contains("sig="))
        {
            return await TryFetchAsync(link.Uri, null, ct);
        }

        if (parsedUri.Host.Equals(_armHost, StringComparison.OrdinalIgnoreCase))
        {
            var bearer = await GetBearerTokenAsync(ct);

            // Try with bearer token first (ARM management content URLs).
            // If that fails, try without auth as a fallback.
            return await TryFetchAsync(link.Uri, bearer, ct)
                ?? await TryFetchAsync(link.Uri, null, ct);
        }

        return await TryFetchAsync(link.Uri, null, ct);
    }

    async Task<string?> TryFetchAsync(string uri, string? bearer, CancellationToken ct)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsedUri) ||
            parsedUri.Scheme != Uri.UriSchemeHttps ||
            !IsAllowedHost(parsedUri.Host))
        {
            return null;
        }

        if (bearer is not null)
        {
            if (!parsedUri.Host.Equals("management.azure.com", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        using var resp = await SendGetAsync(uri, bearer, ct);
        if (!resp.IsSuccessStatusCode)
            return null;

        if (resp.Content.Headers.ContentLength > MaxInputSizeBytes)
            return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int totalRead = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
        {
            totalRead += read;
            if (totalRead > MaxInputSizeBytes)
                return null;
            ms.Write(buffer, 0, read);
        }

        ms.Position = 0;
        using var reader = new StreamReader(ms, System.Text.Encoding.UTF8);
        return await reader.ReadToEndAsync(ct);
    }
}
