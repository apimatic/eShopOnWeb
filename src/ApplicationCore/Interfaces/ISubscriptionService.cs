using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken ct);
    Task<Enrollment> SubscribeAsync(Shopper shopper, string productHandle, CancellationToken ct);
    Task<SubscriptionAccount> GetAccountAsync(string userId, CancellationToken ct);
}

public record Shopper(string UserId, string Email, string? FirstName, string? LastName);
public record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public record PlanCatalog(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);
public record SubscriptionDetails(int SubscriptionId, string ProductHandle, string Name, long PriceInCents,
    string? Currency, int Interval, string IntervalUnit, string State, DateTimeOffset? NextBillingAt);
public record SubscriptionAccount(IReadOnlyList<SubscriptionDetails> Subscriptions, bool Pending);
public record Enrollment(SubscriptionDetails? Subscription, bool Created);

public enum BillingFailure
{
    InvalidPlan, MissingNames, IncompleteCatalog, OwnershipConflict, Rejected, Unavailable, Timeout, InvalidResponse
}

public sealed class BillingException(BillingFailure failure) : Exception
{
    public BillingFailure Failure { get; } = failure;
}
