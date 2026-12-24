using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// A durable write intent, not a cache of prices or account state. The key includes
// the site and a kind-prefixed reference. A null provider ID means unconfirmed.
internal sealed class BillingClaim
{
    [Key, MaxLength(150)] public required string Key { get; init; }
    [MaxLength(80)] public required string CustomerReference { get; init; }
    [MaxLength(80)] public required string Reference { get; init; }
    public int? CustomerId { get; init; }
    public string? ProductHandle { get; init; }
    [ConcurrencyCheck] public Guid Owner { get; init; } = Guid.NewGuid();
    [ConcurrencyCheck] public int? ProviderId { get; set; }
    public DateTime CheckAfterUtc { get; set; }
    public int Checks { get; set; }
}
