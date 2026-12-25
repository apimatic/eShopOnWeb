using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A write reservation, not a copy of subscription state (which belongs to Maxio).
public sealed class SubscriptionEnrollment
{
    public string Key { get; set; } = null!;
    public Guid Token { get; set; }
    public DateTimeOffset ReservedAt { get; set; }
}
