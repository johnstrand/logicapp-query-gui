using System.Text.Json.Serialization;

namespace LogicAppQueryGui.Services;

public interface IPageableResponse<T>
{
    List<T> Value { get; }
    string? NextLink { get; }
}

public record ResourceListResponse(
    [property: JsonPropertyName("value")] List<ResourceItem> Value,
    [property: JsonPropertyName("nextLink")] string? NextLink
) : IPageableResponse<ResourceItem>;

public record ResourceItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string? Kind,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("location")] string? Location = null
);

public record LogicAppSite(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("resourceGroup")] string ResourceGroup,
    [property: JsonPropertyName("location")] string Location
);

public record WorkflowSummary(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("state")] string State
);

public record RunsListResponse(
    [property: JsonPropertyName("value")] List<WorkflowRun> Value,
    [property: JsonPropertyName("nextLink")] string? NextLink
) : IPageableResponse<WorkflowRun>;

public record WorkflowRun(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("properties")] WorkflowRunProperties Properties
);

public record WorkflowRunProperties(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("startTime")] DateTimeOffset StartTime,
    [property: JsonPropertyName("trigger")] WorkflowRunTrigger? Trigger
);

public record WorkflowRunTrigger(
    [property: JsonPropertyName("outputsLink")] ContentLink? OutputsLink,
    [property: JsonPropertyName("outputs")] System.Text.Json.JsonElement? Outputs,  // small payloads are inlined here
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("startTime")] DateTimeOffset? StartTime = null,
    [property: JsonPropertyName("endTime")] DateTimeOffset? EndTime = null,
    [property: JsonPropertyName("inputsLink")] ContentLink? InputsLink = null,
    [property: JsonPropertyName("inputs")] System.Text.Json.JsonElement? Inputs = null,
    [property: JsonPropertyName("error")] System.Text.Json.JsonElement? Error = null
);

public record ContentLink(
    [property: JsonPropertyName("uri")] string? Uri,
    [property: JsonPropertyName("contentSize")] long ContentSize
);

public record ActionListResponse(
    [property: JsonPropertyName("value")] List<WorkflowAction> Value,
    [property: JsonPropertyName("nextLink")] string? NextLink
) : IPageableResponse<WorkflowAction>;

public record WorkflowAction(
    [property: JsonPropertyName("properties")] WorkflowActionProperties Properties,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("type")] string? Type = null
);

public record WorkflowActionProperties(
    [property: JsonPropertyName("inputsLink")] ContentLink? InputsLink,
    [property: JsonPropertyName("outputsLink")] ContentLink? OutputsLink,
    [property: JsonPropertyName("inputs")] System.Text.Json.JsonElement? Inputs,
    [property: JsonPropertyName("outputs")] System.Text.Json.JsonElement? Outputs,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("startTime")] DateTimeOffset? StartTime = null,
    [property: JsonPropertyName("endTime")] DateTimeOffset? EndTime = null,
    [property: JsonPropertyName("code")] string? Code = null,
    [property: JsonPropertyName("error")] System.Text.Json.JsonElement? Error = null
);

public record TenantListResponse(
    [property: JsonPropertyName("value")] List<AzureTenant> Value,
    [property: JsonPropertyName("nextLink")] string? NextLink
) : IPageableResponse<AzureTenant>;

public record AzureTenant(
    [property: JsonPropertyName("tenantId")] string TenantId,
    [property: JsonPropertyName("displayName")] string? DisplayName,
    [property: JsonPropertyName("defaultDomain")] string? DefaultDomain
)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(DisplayName) ? TenantId : DisplayName!;
    public override string ToString() => string.IsNullOrWhiteSpace(DefaultDomain)
        ? $"{DisplayLabel} ({TenantId})"
        : $"{DisplayLabel} ({DefaultDomain})";
}

public record SubscriptionListResponse(
    [property: JsonPropertyName("value")] List<AzureSubscription> Value,
    [property: JsonPropertyName("nextLink")] string? NextLink
) : IPageableResponse<AzureSubscription>;

public record AzureSubscription(
    [property: JsonPropertyName("subscriptionId")] string SubscriptionId,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("tenantId")] string? TenantId
)
{
    public override string ToString() => $"{DisplayName} ({SubscriptionId})";
}
