using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record SubscriptionPlanDto(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);

public record SubscriptionDto(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    string? State,
    DateTimeOffset? NextBillingDate);

public enum BillingFailure
{
    BadRequest,
    NotFound,
    Rejected,
    Unavailable,
}

/// <summary>Caller-safe failure raised by the billing service.</summary>
public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure, string message, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
    }
}
