using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public record PlanCatalog(string Currency, IReadOnlyList<SubscriptionPlan> Plans);
public record SubscriptionDetails(long Id, SubscriptionPlan Plan, string Currency, string State, DateTimeOffset? NextBillingDate);
public record Enrollment(SubscriptionDetails Subscription, bool Created);

public interface ISubscriptionBilling
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}
