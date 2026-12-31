using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A null ProviderId reserves the write until its outcome is known.
public sealed class BillingClaim
{
    [Key, MaxLength(64)]
    public required string Id { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public int? ProviderId { get; set; }
}
