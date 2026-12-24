using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// The reference prefix separates customer and enrollment keys. A null result means
// the write may have reached billing; only a verified read can settle it.
[PrimaryKey(nameof(Site), nameof(Reference))]
[Index(nameof(Site), nameof(ProviderId), nameof(CheckedAt))]
public sealed class BillingClaim
{
    [MaxLength(64)] public required string Site { get; init; }
    [MaxLength(80)] public required string Reference { get; init; }
    [MaxLength(80)] public required string CustomerReference { get; init; }
    public int? CustomerId { get; init; }
    public string? ProductHandle { get; init; }
    [ConcurrencyCheck] public int? ProviderId { get; set; }
    public DateTimeOffset CheckedAt { get; set; } = DateTimeOffset.UtcNow;
}
