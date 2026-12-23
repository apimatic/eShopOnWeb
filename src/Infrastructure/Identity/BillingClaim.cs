using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// The primary key arbitrates competing writes, even with the in-memory provider.
// Only Maxio owns the billing details. A null result denotes an unsettled write.
public sealed class BillingClaim
{
    public required string Id { get; init; }
    public DateTimeOffset ClaimedAt { get; set; }
    public int? ProviderId { get; set; }
}
