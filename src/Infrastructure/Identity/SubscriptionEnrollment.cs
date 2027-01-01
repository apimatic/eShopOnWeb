using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// The reservation is committed before contacting Maxio. An unresolved reservation
// must never be retried with a fresh token without first reconciling with Maxio.
public class SubscriptionEnrollment
{
    public string Key { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Site { get; set; } = null!;
    public DateTime CreatedAtUtc { get; set; }
    public long? SubscriptionId { get; set; }
}
