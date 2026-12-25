using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionEnrollment?> SubscribeAsync(BillingShopper shopper, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}

public sealed record BillingShopper(string Id, string Email, string? FirstName, string? LastName);

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record ShopperSubscription(long Id, string? PlanHandle, string? PlanName, long PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingAt);

public sealed record SubscriptionEnrollment(ShopperSubscription Subscription, bool Created);

public enum BillingFailure
{
    Unavailable,
    UpstreamFailure,
    EnrollmentRejected,
    CustomerNameRequired
}

public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(BillingFailure failure) : base("Subscription billing could not complete the request.")
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }
}
