using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using LogicAppQueryGui.Services;

namespace LogicAppQueryGui.ViewModels;

public sealed partial class StatusFilterItem : ObservableObject
{
    private readonly Action? _onChanged;

    public StatusFilterItem(string name, Action? onChanged = null)
    {
        Name = name;
        _onChanged = onChanged;
    }

    public string Name { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => _onChanged?.Invoke();
}

public sealed class RunStepViewModel
{
    public RunStepViewModel(RunStepDetail step, string? searchTerm, bool matchCase)
    {
        Step = step;
        InputMatchCount = CountOccurrences(step.Inputs, searchTerm, matchCase);
        OutputMatchCount = CountOccurrences(step.Outputs, searchTerm, matchCase);
        DurationText = FormatDuration(step.StartTime, step.EndTime);
        TimeRangeText = FormatTimeRange(step.StartTime, step.EndTime);
        HttpSummary = BuildHttpSummary(step.Inputs, step.Outputs);
    }

    public RunStepDetail Step { get; }
    public string Name => Step.Name;
    public bool IsTrigger => Step.IsTrigger;
    public string Status => Step.Status;
    public string? Code => Step.Code;
    public string? Error => Step.Error;
    public bool HasError => !string.IsNullOrWhiteSpace(Step.Error);
    public string? Inputs => Step.Inputs;
    public string? Outputs => Step.Outputs;
    public bool HasInputs => !string.IsNullOrEmpty(Step.Inputs);
    public bool HasOutputs => !string.IsNullOrEmpty(Step.Outputs);
    public string DurationText { get; }
    public string TimeRangeText { get; }
    public string? HttpSummary { get; }
    public int InputMatchCount { get; }
    public int OutputMatchCount { get; }
    public int TotalMatchCount => InputMatchCount + OutputMatchCount;
    public bool HasMatches => TotalMatchCount > 0;
    public string MatchBadgeText => TotalMatchCount == 1 ? "1 match" : $"{TotalMatchCount} matches";
    public string OutputsTabLabel => OutputMatchCount > 0 ? $"Outputs ({OutputMatchCount})" : "Outputs";
    public string InputsTabLabel => InputMatchCount > 0 ? $"Inputs ({InputMatchCount})" : "Inputs";

    private static int CountOccurrences(string? text, string? term, bool matchCase)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(term))
            return 0;

        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var count = 0;
        var pos = 0;
        while ((pos = text.IndexOf(term, pos, comparison)) >= 0)
        {
            count++;
            pos += term.Length;
        }
        return count;
    }

    private static string FormatDuration(DateTimeOffset? start, DateTimeOffset? end)
    {
        if (start is not { } s || end is not { } e || e < s)
            return string.Empty;

        var elapsed = e - s;
        if (elapsed.TotalMilliseconds < 1000)
            return $"{elapsed.TotalMilliseconds:0} ms";
        if (elapsed.TotalSeconds < 60)
            return $"{elapsed.TotalSeconds:0.0} s";
        return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s";
    }

    private static string FormatTimeRange(DateTimeOffset? start, DateTimeOffset? end)
    {
        if (start is not { } s)
            return string.Empty;
        var startStr = s.LocalDateTime.ToString("HH:mm:ss.fff");
        if (end is not { } e)
            return startStr;
        return $"{startStr} → {e.LocalDateTime:HH:mm:ss.fff}";
    }

    private static string? BuildHttpSummary(string? inputs, string? outputs)
    {
        string? method = null;
        string? uri = null;
        int? statusCode = null;

        if (!string.IsNullOrWhiteSpace(inputs))
        {
            try
            {
                using var doc = JsonDocument.Parse(inputs);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (!TryReadMethodUri(root, out method, out uri) &&
                        TryGetPropIgnoreCase(root, "request", out var req) &&
                        req.ValueKind == JsonValueKind.Object)
                    {
                        TryReadMethodUri(req, out method, out uri);
                    }
                }
            }
            catch (JsonException) { }
        }

        if (!string.IsNullOrWhiteSpace(outputs))
        {
            try
            {
                using var doc = JsonDocument.Parse(outputs);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    TryGetPropIgnoreCase(root, "statusCode", out var sc) &&
                    sc.ValueKind == JsonValueKind.Number &&
                    sc.TryGetInt32(out var code))
                {
                    statusCode = code;
                }
            }
            catch (JsonException) { }
        }

        if (method is null && uri is null && statusCode is null)
            return null;

        var left = string.Join(" ", new[] { method, uri }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (statusCode.HasValue && !string.IsNullOrEmpty(left))
            return $"{left}  →  HTTP {statusCode.Value}";
        if (statusCode.HasValue)
            return $"HTTP {statusCode.Value}";
        return left;
    }

    private static bool TryReadMethodUri(JsonElement obj, out string? method, out string? uri)
    {
        method = TryGetPropIgnoreCase(obj, "method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        uri = TryGetPropIgnoreCase(obj, "uri", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        return method is not null || uri is not null;
    }

    private static bool TryGetPropIgnoreCase(JsonElement obj, string name, out JsonElement value)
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
        value = default;
        return false;
    }
}
