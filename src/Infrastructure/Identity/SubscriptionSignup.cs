using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable write reservation, not a copy of the subscription. Billing state lives in Maxio.
public sealed class SubscriptionSignup
{
    public string Key { get; init; } = null!;
    public DateTimeOffset ReservedAt { get; init; }
}
