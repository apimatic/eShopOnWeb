using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A reservation before dispatch. A null ProviderId means the outcome is not yet known.
[PrimaryKey(nameof(SiteId), nameof(Reference))]
[Index(nameof(SiteId), nameof(ProviderId), nameof(CheckAfter))]
public sealed class BillingWriteClaim
{
    public int SiteId { get; init; }
    [MaxLength(96)] public required string Reference { get; init; }
    [ConcurrencyCheck] public Guid AttemptId { get; init; } = Guid.NewGuid();
    public int? CustomerId { get; init; }
    [MaxLength(200)] public string? ProductHandle { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset CheckAfter { get; set; }
    [ConcurrencyCheck] public int? ProviderId { get; set; }
}
