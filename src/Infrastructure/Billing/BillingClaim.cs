using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// A committed row with no ProviderId means the POST might already have reached Maxio.
// Keep the identifiers for reconciliation, never a local copy of price or state.
[PrimaryKey(nameof(Site), nameof(Reference))]
[Index(nameof(Site), nameof(ProviderId), nameof(CheckedAt))]
public sealed class BillingClaim
{
    [MaxLength(64)] public required string Site { get; init; }
    [MaxLength(80)] public required string Reference { get; init; }
    [MaxLength(80)] public required string CustomerReference { get; init; }
    public string? ProductHandle { get; init; }
    public int? CustomerId { get; init; }
    public int? ProviderId { get; set; }
    public DateTime CheckedAt { get; set; } = DateTime.UtcNow;
    [ConcurrencyCheck] public Guid Attempt { get; init; } = Guid.NewGuid();
}
