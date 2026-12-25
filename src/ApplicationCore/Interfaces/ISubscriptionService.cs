using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
    Task<SubscriptionAccount> GetAccountAsync(string userId, CancellationToken cancellationToken);
}

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsPartial);
public record SubscriptionDetails(int Id, string ProductHandle, string PlanName, long PriceInCents,
    string? Currency, string State, DateTimeOffset? NextBillingDate, DateTimeOffset? CurrentPeriodEndsAt);
public record SubscriptionAccount(IReadOnlyList<SubscriptionDetails> Subscriptions, bool Pending, bool IsPartial);
public record Enrollment(SubscriptionDetails? Subscription, bool Created)
{
    public bool Pending => Subscription is null;
}
