using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// References carry the operation kind. A missing ProviderId means the write may have landed.
[PrimaryKey(nameof(SiteId), nameof(Reference))]
[Index(nameof(ProviderId), nameof(CheckAfter))]
public sealed class BillingClaim
{
    public int SiteId { get; init; }
    [MaxLength(80)] public required string Reference { get; init; }
    [MaxLength(80)] public required string CustomerReference { get; init; }
    public required string ProductHandle { get; init; }
    public required string FamilyHandle { get; init; }
    public int? CustomerId { get; init; }
    public int? ProviderId { get; set; }
    public DateTimeOffset CheckAfter { get; set; } = DateTimeOffset.UtcNow.AddMinutes(1);
    public int Checks { get; set; }
    [ConcurrencyCheck] public Guid Version { get; set; } = Guid.NewGuid();
}
