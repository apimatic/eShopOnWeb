using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record BillingSubscription(int Id, string? PlanHandle, string? PlanName, long? PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingDate);

public sealed record Enrollment(BillingSubscription Subscription, bool Created);

public enum BillingFailure { NotConfigured, PlanUnavailable, EmailRequired, EnrollmentRejected, Unavailable, Timeout, Upstream }

public sealed class BillingException : Exception
{
    internal BillingException(BillingFailure failure, HttpStatusCode? upstreamStatus = null) : base(failure.ToString())
    {
        Failure = failure;
        UpstreamStatus = upstreamStatus;
    }

    public BillingFailure Failure { get; }
    public HttpStatusCode? UpstreamStatus { get; }
}
