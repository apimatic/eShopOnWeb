using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// This ledger gates writes only. Billing terms and status always come from Maxio.
public sealed class BillingClaim
{
    [MaxLength(80)] public string Id { get; init; } = null!;
    public int SiteId { get; init; }
    [MaxLength(450)] public string ShopperId { get; init; } = null!;
    [MaxLength(200)] public string? ProductHandle { get; init; }
    public int? CustomerId { get; init; }
    public int? ProviderId { get; set; }
    public DateTime NextCheckUtc { get; set; }
    [ConcurrencyCheck] public Guid Version { get; set; } = Guid.NewGuid();
}
