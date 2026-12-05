using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Claim/record that an eShop user is a Mindbody client. The primary key (UserId) makes the create happen once.
/// </summary>
public class StudioClient
{
    public const string Pending = "Pending";
    public const string Created = "Created";
    public const string Unknown = "Unknown";

    [Key, MaxLength(450)]
    public string UserId { get; set; } = string.Empty;
    [MaxLength(32)]
    public string Status { get; set; } = Pending;
    [MaxLength(64)]
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    [ConcurrencyCheck, MaxLength(36)]
    public string Token { get; set; } = Guid.NewGuid().ToString("N");
}
