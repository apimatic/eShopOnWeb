using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>A pending billing write has no provider ID until confirmed by Maxio.</summary>
public class BillingClaim
{
    [MaxLength(64)]
    public required string Id { get; init; }

    public required string CustomerReference { get; init; }
    public string? ProductHandle { get; init; }
    [ConcurrencyCheck]
    public DateTime CreatedUtc { get; init; }
    public int? ProviderId { get; set; }
}
