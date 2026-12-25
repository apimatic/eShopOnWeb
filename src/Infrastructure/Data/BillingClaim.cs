using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A claim is saved before the provider write. Unknown outcomes are deliberately retained.
public class BillingClaim
{
    public string Key { get; set; } = null!;
    public string Reference { get; set; } = null!;
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }
}
