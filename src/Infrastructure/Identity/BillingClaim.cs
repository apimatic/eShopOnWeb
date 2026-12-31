using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>Reserves a single provider write. A null result includes writes with an unknown outcome.</summary>
public sealed class BillingClaim
{
    public required string Id { get; init; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;
    public int? ProviderId { get; set; }
}
