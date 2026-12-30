using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A null provider ID reserves the write until its outcome can be verified.
[PrimaryKey(nameof(Site), nameof(Reference))]
public sealed class BillingClaim
{
    [MaxLength(64)]
    public required string Site { get; init; }

    [MaxLength(100)]
    public required string Reference { get; init; }

    [MaxLength(100)]
    public required string CustomerReference { get; init; }

    [ConcurrencyCheck]
    public DateTimeOffset ClaimedAt { get; set; }

    [ConcurrencyCheck]
    public int? ProviderId { get; set; }
}
