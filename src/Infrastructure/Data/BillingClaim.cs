using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// The key covers the site and the deterministic write reference. No financial state is cached here.
[Index(nameof(Site), nameof(ProviderId), nameof(CheckAfter))]
public sealed class BillingClaim
{
    [MaxLength(140)] public required string Id { get; init; }
    [MaxLength(64)] public required string Site { get; init; }
    [MaxLength(70)] public required string Reference { get; init; }
    public int? CustomerId { get; init; } // null for a customer claim
    public string? ProductHandle { get; init; }
    [ConcurrencyCheck] public Guid Attempt { get; init; } = Guid.NewGuid();
    [ConcurrencyCheck] public int? ProviderId { get; set; }
    public DateTimeOffset CheckAfter { get; set; }
    public int Checks { get; set; }
}
