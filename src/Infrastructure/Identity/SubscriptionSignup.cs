using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable reservation for an outbound create request. Subscription data lives in Maxio.
public sealed class SubscriptionSignup
{
    public long SiteId { get; init; }
    public string Reference { get; init; } = null!;
    public DateTimeOffset ReservedAt { get; init; }
}
