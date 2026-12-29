using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A null provider ID reserves the write until the outcome has been reconciled.
public sealed class BillingClaim
{
    [MaxLength(64)]
    public required string Id { get; init; }

    [MaxLength(64)]
    public required string Site { get; init; }

    public required string UserId { get; init; }
    public string? ProductHandle { get; init; }
    public int? CustomerId { get; init; }
    public int? ProviderId { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    [ConcurrencyCheck]
    public Guid Version { get; set; } = Guid.NewGuid();
}
