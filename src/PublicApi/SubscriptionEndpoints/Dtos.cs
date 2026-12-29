using System.Linq;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price => PriceInCents / 100m;
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class PlanListResult
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>False only when our own page cap stopped a walk where every page arrived.</summary>
    public bool IsComplete { get; set; } = true;
}

public class Caller
{
    public Caller(string reference, string userName, string? email)
    {
        Reference = reference;
        UserName = userName;
        Email = email;
    }

    /// <summary>Stable eShopOnWeb user id; used as the Maxio customer reference.</summary>
    public string Reference { get; }
    public string UserName { get; }
    public string? Email { get; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<PlanDto> Plans { get; set; } = new();
    public bool IsComplete { get; set; } = true;
}

public class SubscriptionDetailsResponse : BaseResponse
{
    public SubscriptionDetailsResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDetailsResponse() { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

/// <summary>Body carrying a plan handle. Aliases are accepted so callers may name it plan/product handle.</summary>
public class PlanHandleBody
{
    public string? PlanHandle { get; set; }
    public string? NewPlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }

    public string? Resolve() =>
        new[] { PlanHandle, NewPlanHandle, ProductHandle, Handle }.FirstOrDefault(h => !string.IsNullOrWhiteSpace(h))?.Trim();
}

public class SubscribeRequest : BaseRequest
{
    public SubscribeRequest(string? planHandle) { PlanHandle = planHandle; }
    public string? PlanHandle { get; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    public SwitchSubscriptionRequest(int subscriptionId, string? planHandle)
    {
        SubscriptionId = subscriptionId;
        PlanHandle = planHandle;
    }
    public int SubscriptionId { get; }
    public string? PlanHandle { get; }
}

public class CancelMySubscriptionRequest : BaseRequest
{
    public CancelMySubscriptionRequest(int subscriptionId) { SubscriptionId = subscriptionId; }
    public int SubscriptionId { get; }
}
