using System;
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// A null ProviderId means a write might have reached Maxio. Only reads may resolve it.
public sealed class BillingClaim
{
    [Key, MaxLength(80)]
    public required string Reference { get; init; }
    [MaxLength(80)]
    public required string CustomerReference { get; init; }
    [MaxLength(64)]
    public required string Site { get; init; }
    public string? ProductHandle { get; init; }
    public string? Family { get; init; }
    public int? CustomerId { get; init; }
    [ConcurrencyCheck]
    public int? ProviderId { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime CheckAfterUtc { get; set; } = DateTime.UtcNow.AddMinutes(1);

    internal static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
