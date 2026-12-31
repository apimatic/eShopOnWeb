using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A null provider ID means the write is still running or its outcome is unknown.
public sealed class BillingClaim
{
    [Key, MaxLength(64)]
    public required string Key { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public int? ProviderId { get; set; }
}
