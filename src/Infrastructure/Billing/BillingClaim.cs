using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The reference encodes the site and operation. A null ProviderId means the write
// may already have reached Maxio. It is never permission to send another POST.
internal sealed class BillingClaim
{
    [Key, MaxLength(64)] public required string Reference { get; init; }
    [MaxLength(64)] public required string Site { get; init; }
    [MaxLength(64)] public required string CustomerReference { get; init; }
    public int? CustomerId { get; init; }
    public string? ProductHandle { get; init; }
    public string? Family { get; init; }
    public int? ProviderId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset CheckAfter { get; set; }
    public int Checks { get; set; }
    [ConcurrencyCheck] public Guid Version { get; set; } = Guid.NewGuid();
}
