using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>Claim taken before a studio write; the primary key refuses a second claim for the same operation.</summary>
public class StudioBookingClaim
{
    [Key]
    [MaxLength(300)]
    public string ClaimKey { get; set; } = string.Empty;

    /// <summary>Pending, Done.</summary>
    [MaxLength(16)]
    public string State { get; set; } = "Pending";

    [MaxLength(64)]
    public string? BookingId { get; set; }

    public System.DateTimeOffset CreatedAt { get; set; } = System.DateTimeOffset.UtcNow;
}
