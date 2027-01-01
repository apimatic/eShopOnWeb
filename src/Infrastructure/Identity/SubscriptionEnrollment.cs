using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A reservation is retained even if the remote outcome is unknown.
public class SubscriptionEnrollment
{
    public string Key { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public DateTime CreatedAtUtc { get; set; }
}
