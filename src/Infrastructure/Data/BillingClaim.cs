using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A committed row reserves a single provider write. A null ProviderId means the
// write may have reached Maxio, not that it is safe to repeat it.
[Index(nameof(NextCheckAt))]
public sealed class BillingClaim
{
    [Key, MaxLength(80)]
    public required string Reference { get; init; }
    public required string UserId { get; init; }
    public string? ProductHandle { get; init; }
    public int? CustomerId { get; init; }
    [ConcurrencyCheck]
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    [ConcurrencyCheck]
    public int? ProviderId { get; set; }
    public DateTimeOffset? NextCheckAt { get; set; }
}
