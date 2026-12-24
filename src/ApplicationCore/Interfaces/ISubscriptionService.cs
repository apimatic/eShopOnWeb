using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record Shopper(string Id, string? Email);
public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);
public record SubscriptionSummary(int Id, string? ProductHandle, string? ProductName, long? PriceInCents,
    string? Currency, int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingDate);
public record Enrollment(SubscriptionSummary? Subscription, bool Created);

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<SubscriptionSummary>> ListAsync(Shopper shopper, CancellationToken ct);
    Task<Enrollment> SubscribeAsync(Shopper shopper, string productHandle, CancellationToken ct);
}
