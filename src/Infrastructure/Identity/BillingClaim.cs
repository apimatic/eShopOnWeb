using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// The primary key serializes creates across API instances. A null ProviderId
// means the write may still be in progress or its outcome is unknown.
public sealed class BillingClaim
{
    [Key, MaxLength(64)]
    public required string Id { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public int? ProviderId { get; set; }
}
