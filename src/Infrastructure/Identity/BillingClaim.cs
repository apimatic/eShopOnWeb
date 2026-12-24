using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// The primary key serializes creates across requests and app instances. A null
// provider ID means a write is in flight or its outcome still needs reconciling.
public sealed class BillingClaim
{
    [Key, MaxLength(64)]
    public required string Key { get; init; }
    public int? ProviderId { get; set; }
}
