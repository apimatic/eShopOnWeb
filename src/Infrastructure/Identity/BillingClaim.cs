using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// The primary key reserves one remote write. A null ProviderId means the outcome is pending.
public sealed class BillingClaim
{
    [MaxLength(64)]
    public required string Id { get; init; }
    public required string UserId { get; init; }
    public string? ProductHandle { get; init; }
    [ConcurrencyCheck]
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    [ConcurrencyCheck]
    public int? ProviderId { get; set; }
}
