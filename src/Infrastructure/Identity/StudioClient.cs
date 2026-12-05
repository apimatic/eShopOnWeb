using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Maps an eShop identity (user name) to its Mindbody client. The row is inserted (claimed) before the
/// Mindbody client is created, so two concurrent first bookings cannot both create one.
/// </summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Created = "Created";

    [Key, MaxLength(256)]
    public string UserName { get; set; } = "";
    [MaxLength(16)]
    public string Status { get; set; } = Creating;
    [MaxLength(64)]
    public string? ClientId { get; set; }
    public long? UniqueId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    [ConcurrencyCheck]
    public Guid Version { get; set; } = Guid.NewGuid();
}
