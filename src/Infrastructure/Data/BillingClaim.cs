using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A write receipt, not a cache of prices, entitlements, or subscription state.
[PrimaryKey(nameof(SiteKey), nameof(Reference))]
[Index(nameof(SiteKey), nameof(ProviderId), nameof(StartedAt))]
public sealed class BillingClaim
{
    [MaxLength(64)] public required string SiteKey { get; init; }
    [MaxLength(80)] public required string Reference { get; init; }
    [MaxLength(80)] public required string CustomerReference { get; init; }
    public int? CustomerId { get; init; }
    public string? PlanHandle { get; init; }

    // Prevent an old reconciler from removing a newer attempt or a completed receipt.
    [ConcurrencyCheck] public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    [ConcurrencyCheck] public int? ProviderId { get; set; }
}
