using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>An eShop user registered as a client of the studio (Mindbody). Created once; the primary key is the claim that stops a second creation.</summary>
public class StudioClient
{
    [Key]
    [MaxLength(256)]
    public string UserName { get; set; } = string.Empty;

    /// <summary>Creating or Ready.</summary>
    [MaxLength(16)]
    public string State { get; set; } = "Creating";

    [MaxLength(64)]
    public string? MindbodyClientId { get; set; }
}
