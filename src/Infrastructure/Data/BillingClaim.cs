using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>Serializes customer and subscription creation. Billing state stays in Maxio.</summary>
public sealed class BillingClaim
{
    [MaxLength(64)]
    public required string Id { get; init; }

    [ConcurrencyCheck]
    public Guid Attempt { get; set; } = Guid.NewGuid();

    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;

    public int? ProviderId { get; set; }
}
