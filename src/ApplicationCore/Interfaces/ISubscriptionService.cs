using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Subscription billing operations. Maxio Advanced Billing is the system of record;
/// the eShopOnWeb identity (the e-mail in the JWT) is the correlation key.
/// </summary>
public interface ISubscriptionService
{
    /// <summary>Lists the plans offered by the configured product family.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for <paramref name="userEmail"/>, then subscribes
    /// them to <paramref name="planHandle"/>. Repeated calls (including rapid double-clicks)
    /// reuse the existing Maxio customer and active subscription. The Maxio spec has no
    /// atomic idempotency key, so simultaneous calls from independent app instances are
    /// bounded by the deterministic subscription reference and lookup, not serialized.
    /// </summary>
    Task<SubscriptionResult> SubscribeAsync(string userEmail, string? planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the subscriptions belonging to <paramref name="userEmail"/>.</summary>
    Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(string userEmail, CancellationToken cancellationToken = default);
}

public sealed class SubscriptionPlan
{
    // Stable Maxio identifiers resolved from handles at read time; used only for
    // correlation/deduplication, never exposed to API clients.
    public long ProductId { get; set; }
    public long PricePointId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string PricePointHandle { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Interval { get; set; } = string.Empty;
    public string IntervalUnit { get; set; } = string.Empty;
}

public sealed class SubscriptionDetails
{
    public long Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public string PricePointHandle { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Interval { get; set; } = string.Empty;
    public string IntervalUnit { get; set; } = string.Empty;
    public System.DateTimeOffset? NextBillingDate { get; set; }
    public System.DateTimeOffset CreatedAt { get; set; }
}

public sealed class SubscriptionResult
{
    public bool Created { get; set; }
    public SubscriptionDetails Subscription { get; set; } = new();
}
