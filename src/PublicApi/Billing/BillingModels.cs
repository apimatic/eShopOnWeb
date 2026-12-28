using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int? Interval,
    string? IntervalUnit);

public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

public record UserSubscription(
    int Id,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CanceledAt);

public enum BillingFailure
{
    InvalidRequest,   // 400
    NotFound,         // 404
    Conflict,         // 409
    Rejected,         // 422 - Maxio refused the request
    Unavailable,      // 502 - provider down / our credentials / our quota
    Timeout           // 504
}

/// <summary>Caller-safe failure; the message never carries SDK type names or URLs.</summary>
public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }
}
