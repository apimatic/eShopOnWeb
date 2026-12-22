using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio.Models;

/// <summary>
/// Subset of the spec's Subscription schema (maxio-spec/maxio/components/schemas/Subscription.yaml)
/// consumed by eShopOnWeb. Serialized with a snake_case naming policy (state,
/// product_price_in_cents, current_period_ends_at, ...). The nested Product is nullable —
/// per the spec, subscriptions not associated with a product return it as null.
/// </summary>
public class MaxioSubscription
{
    public int Id { get; set; }

    /// <summary>Subscription state; see the spec's Subscription-State schema (active, canceled, ...).</summary>
    public string? State { get; set; }

    public int ProductPriceInCents { get; set; }

    /// <summary>End of the current recurring period — the next regularly scheduled charge (the "next billing date").</summary>
    public DateTime? CurrentPeriodEndsAt { get; set; }

    public DateTime? CreatedAt { get; set; }
    public DateTime? ActivatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public string? Reference { get; set; }
    public MaxioProduct? Product { get; set; }
}