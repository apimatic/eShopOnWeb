using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
    Task<SubscriptionAccount> GetAccountAsync(string userId, CancellationToken cancellationToken);
}

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public record SubscriptionSummary(int Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingDate);

public record Enrollment(SubscriptionSummary Subscription, bool Created);

public record SubscriptionAccount(IReadOnlyList<SubscriptionSummary> Subscriptions, bool Pending);

public enum BillingError
{
    PlanUnavailable, Rejected, Conflict, Pending, CatalogIncomplete, InvalidResponse, Unavailable, Timeout
}

public sealed class BillingException(BillingError error) : Exception
{
    public BillingError Error { get; } = error;
}
