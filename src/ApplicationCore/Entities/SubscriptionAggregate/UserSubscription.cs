using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Local correlation between an eShopOnWeb user and a Maxio customer/subscription.
/// Maxio remains the billing system of record; this row is an idempotency and lookup index.
/// </summary>
public class UserSubscription : BaseEntity
{
    public string UserReference { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public long MaxioCustomerId { get; set; }
    public long MaxioSubscriptionId { get; set; }
    public string ProductHandle { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset LastVerifiedAtUtc { get; set; }
}
