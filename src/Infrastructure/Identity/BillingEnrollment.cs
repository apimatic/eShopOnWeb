using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable write reservation, not a mirror of Maxio's subscription state.
public sealed class BillingEnrollment
{
    public string Id { get; init; } = null!;
    public string SubscriptionReference { get; init; } = null!;
    public DateTimeOffset CreatedAtUtc { get; init; }
}
