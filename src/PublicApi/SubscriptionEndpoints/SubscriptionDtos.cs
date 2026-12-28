using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body for subscribe / switch. <c>planHandle</c> is the Maxio product handle of the plan.</summary>
public class PlanHandleBody
{
    public string? PlanHandle { get; set; }

    // Accepted aliases for the same value.
    public string? NewPlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }

    public string Resolve() =>
        new[] { PlanHandle, NewPlanHandle, ProductHandle, Handle }.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";
}

public static class SubscriptionIdentity
{
    /// <summary>The shopper is the JWT's name claim; there is no other identity in the token.</summary>
    public static string Require(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name
            ? name
            : throw new BillingException(401, "The token carries no user identity.");
}

public class SubscriptionRequest : BaseRequest
{
    public string UserName { get; init; } = "";
    public int SubscriptionId { get; init; }
    public string PlanHandle { get; init; } = "";
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public IReadOnlyList<PlanView> Plans { get; set; } = Array.Empty<PlanView>();
    /// <summary>False when the plan walk stopped at its cap; <see cref="NextPage"/> then says where.</summary>
    public bool IsComplete { get; set; }
    public int? NextPage { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public IReadOnlyList<SubscriptionView> Subscriptions { get; set; } = Array.Empty<SubscriptionView>();
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId, SubscriptionView v) : base(correlationId)
    {
        SubscriptionId = v.SubscriptionId;
        PlanHandle = v.PlanHandle;
        PlanName = v.PlanName;
        PriceInCents = v.PriceInCents;
        Price = v.Price;
        State = v.State;
        NextBillingAt = v.NextBillingAt;
        CurrentPeriodEndsAt = v.CurrentPeriodEndsAt;
    }

    public int SubscriptionId { get; }
    public string? PlanHandle { get; }
    public string? PlanName { get; }
    public long? PriceInCents { get; }
    public decimal? Price { get; }
    public string State { get; }
    public DateTimeOffset? NextBillingAt { get; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; }
}
