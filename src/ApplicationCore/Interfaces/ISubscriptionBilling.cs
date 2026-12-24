using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record BillingShopper(string Id, string? Email);
public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public record PlanListResponse(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);
public record SubscriptionDetails(int Id, SubscriptionPlan Plan, string State, string? Currency,
    DateTimeOffset? NextBillingDate, DateTimeOffset? CurrentPeriodEndsAt);
public record Enrollment(SubscriptionDetails Subscription, bool Created);
public record SubscriptionListResponse(IReadOnlyList<SubscriptionDetails> Subscriptions, bool Pending, bool IsIncomplete);

public interface ISubscriptionBilling
{
    Task<PlanListResponse> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionListResponse> ListMineAsync(BillingShopper shopper, CancellationToken ct);
    Task<Enrollment> SubscribeAsync(BillingShopper shopper, string productHandle, CancellationToken ct);
}

public enum BillingFailure
{
    PlanNotOffered, CatalogIncomplete, InvalidContact, Rejected, Conflict, Pending,
    InvalidResponse, Unavailable, Timeout
}

public sealed class BillingException(BillingFailure failure) : Exception(failure.ToString())
{
    public BillingFailure Failure { get; } = failure;
}
