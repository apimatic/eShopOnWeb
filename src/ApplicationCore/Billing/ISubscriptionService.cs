using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public record Shopper(string Id, string Email);
public record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);
public record PlanList(IReadOnlyList<SubscriptionPlan> Plans, bool IsPartial);
public record SubscriptionSummary(int SubscriptionId, string? ProductHandle, string? Name,
    long PriceInCents, string Currency, int? Interval, string? IntervalUnit,
    string State, DateTimeOffset? NextBillingDate);
public record SubscriptionList(IReadOnlyList<SubscriptionSummary> Subscriptions, bool Pending);
public record Enrollment(SubscriptionSummary? Subscription, bool Created);

public interface ISubscriptionService
{
    Task<PlanList> PlansAsync(CancellationToken ct);
    Task<Enrollment> SubscribeAsync(Shopper shopper, string productHandle, CancellationToken ct);
    Task<SubscriptionList> AccountAsync(string userId, CancellationToken ct);
}

public enum BillingError { InvalidPlan, Conflict, Rejected, Unavailable, Timeout, InvalidResponse }

public sealed class BillingException(BillingError error) : Exception
{
    public BillingError Error { get; } = error;
}
