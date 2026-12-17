using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LogicAppQueryGui.Services;

namespace LogicAppQueryGui.ViewModels;

public sealed partial class TenantItem : ObservableObject
{
    private readonly Action<TenantItem>? _onVisibilityToggle;

    public TenantItem(AzureTenant tenant, bool isHidden, Action<TenantItem>? onVisibilityToggle = null)
    {
        Tenant = tenant;
        IsHidden = isHidden;
        _onVisibilityToggle = onVisibilityToggle;
    }

    public AzureTenant Tenant { get; }
    public string TenantId => Tenant.TenantId;
    public string DisplayLabel => Tenant.DisplayLabel;
    public string DisplayText => Tenant.ToString();

    [ObservableProperty]
    public partial bool IsHidden { get; set; }

    public bool IsVisible
    {
        get => !IsHidden;
        set
        {
            if (IsHidden == !value) return;
            if (_onVisibilityToggle is not null)
                _onVisibilityToggle(this);
            else
                IsHidden = !value;
        }
    }

    partial void OnIsHiddenChanged(bool value) => OnPropertyChanged(nameof(IsVisible));

    public override string ToString() => DisplayText;
}

public static class CollectionSync
{
    /// <summary>
    /// Makes <paramref name="target"/> equal to <paramref name="desired"/> with minimal removes/inserts, so items that
    /// stay (e.g. a bound SelectedItem) are never removed. Both sequences must share the same relative order.
    /// </summary>
    public static void SyncTo<T>(ObservableCollection<T> target, IReadOnlyList<T> desired) where T : class
    {
        var keep = new HashSet<T>(desired, ReferenceEqualityComparer.Instance);
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(target[i]))
                target.RemoveAt(i);
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (i >= target.Count || !ReferenceEquals(target[i], desired[i]))
                target.Insert(i, desired[i]);
        }
    }
}
