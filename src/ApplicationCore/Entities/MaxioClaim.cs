namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The primary key (ClaimKey) is what refuses a second caller.
/// </summary>
public class MaxioClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public string? MaxioId { get; set; }
    public string State { get; set; } = "Pending";
    public System.DateTimeOffset CreatedAt { get; set; } = System.DateTimeOffset.UtcNow;
}
