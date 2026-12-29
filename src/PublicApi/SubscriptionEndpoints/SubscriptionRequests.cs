using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body of POST /api/subscriptions.</summary>
public class SubscribeBody
{
    public string? PlanHandle { get; set; }
    // accepted aliases for the same value
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }

    public string? Resolved => First(PlanHandle, ProductHandle, Handle);

    internal static string? First(params string?[] values) =>
        Array.Find(values, v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

/// <summary>Body of POST /api/subscriptions/{id}/switch.</summary>
public class SwitchBody
{
    public string? NewPlanHandle { get; set; }
    // accepted aliases for the same value
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }

    public string? Resolved => SubscribeBody.First(NewPlanHandle, PlanHandle, ProductHandle, Handle);
}

/// <summary>Carries the authenticated caller's identity (from the JWT) into a handler.</summary>
public class SubscriptionRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public System.Collections.Generic.List<PlanDto> Plans { get; set; } = new();
    /// <summary>True only when the page cap was hit and more plans may exist.</summary>
    public bool Truncated { get; set; }
}

public class ListSubscriptionsResponse : BaseResponse
{
    public ListSubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public System.Collections.Generic.List<SubscriptionDto> Subscriptions { get; set; } = new();
}
