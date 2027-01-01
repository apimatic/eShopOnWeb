using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The eShopOnWeb user on whose behalf a subscription operation runs.</summary>
/// <param name="UserId">Stable identity-store id; used as the billing-system customer reference.</param>
public record SubscriberIdentity(string UserId, string Email, string UserName);

public record SubscriptionPlan(string Handle, string Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit);

/// <summary>Offered plans. <see cref="IsComplete"/> is false when the read was cut short by the page ceiling.</summary>
public record SubscriptionPlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsComplete);

public record SubscriptionView(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public enum SubscriptionFailureKind
{
    /// <summary>The caller asked for something invalid (unknown plan, wrong state). Maps to 4xx.</summary>
    Invalid,
    /// <summary>The subscription/customer does not exist for this caller.</summary>
    NotFound,
    /// <summary>The billing system is unavailable, misconfigured or answered unreadably. Maps to 5xx.</summary>
    Unavailable,
}

public class SubscriptionException : Exception
{
    public SubscriptionFailureKind Kind { get; }
    public int? ProviderStatus { get; }

    public SubscriptionException(SubscriptionFailureKind kind, string message, int? providerStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
    }
}
