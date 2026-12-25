using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A write reservation, not a subscription record. Maxio owns the subscription and its state.
public sealed class SubscriptionEnrollment
{
    public SubscriptionEnrollment(string key, long siteId, long customerId, string reference, DateTimeOffset reservedAt)
    {
        Key = key;
        SiteId = siteId;
        CustomerId = customerId;
        Reference = reference;
        ReservedAt = reservedAt;
    }

    public string Key { get; private set; }
    public long SiteId { get; private set; }
    public long CustomerId { get; private set; }
    public string Reference { get; private set; }
    public DateTimeOffset ReservedAt { get; private set; }
}
