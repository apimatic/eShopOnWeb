using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A null provider ID reserves a write while it is in flight or its outcome is unknown.
public sealed class BillingClaim
{
    [MaxLength(64)]
    public required string Id { get; init; }
    public required string UserId { get; init; }
    public string? ProductHandle { get; init; }
    public int? ProviderId { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
