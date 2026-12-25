using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A workflow fence, not a copy of Maxio billing state. Null PlanHandle denotes a customer claim.
[Index(nameof(ProviderId), nameof(CheckAfter))]
public sealed class BillingClaim
{
    [Key, MaxLength(70)] public string Reference { get; set; } = null!;
    [MaxLength(63)] public string Site { get; set; } = null!;
    [MaxLength(450)] public string UserId { get; set; } = null!;
    [MaxLength(255)] public string? PlanHandle { get; set; }
    [ConcurrencyCheck] public Guid ClaimVersion { get; set; } = Guid.NewGuid();
    [ConcurrencyCheck] public bool Dispatched { get; set; }
    [ConcurrencyCheck] public int? ProviderId { get; set; }
    public DateTimeOffset CheckAfter { get; set; }
}
