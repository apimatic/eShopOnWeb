using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop identity (user name) to its Mindbody client. The primary key is the claim:
/// the first insert for a user wins, a concurrent second insert is refused by the store.
/// </summary>
public class StudioClient
{
    [Key, MaxLength(256)]
    public string UserName { get; set; } = string.Empty;

    /// <summary>Creating | Ready</summary>
    [MaxLength(16)]
    public string Status { get; set; } = "Creating";

    [MaxLength(64)]
    public string? MindbodyClientId { get; set; }

    public int HomeLocationId { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    [ConcurrencyCheck]
    public int Version { get; set; }
}
