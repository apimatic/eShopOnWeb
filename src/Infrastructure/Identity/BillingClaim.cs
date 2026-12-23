using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A null result means the write is in flight or its outcome needs reconciliation.
public sealed class BillingClaim
{
    [Key, MaxLength(80)]
    public required string Reference { get; init; }
    [MaxLength(64)]
    public required string SiteKey { get; init; }
    public int? CustomerId { get; init; }
    public DateTimeOffset NextCheckAt { get; set; } = DateTimeOffset.UtcNow.AddMinutes(1);
    public int? ProviderId { get; set; }
}
