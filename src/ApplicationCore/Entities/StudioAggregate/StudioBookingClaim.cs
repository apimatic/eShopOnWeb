using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one booking (or cancellation) request. The primary key (ClaimKey) rejects the second claim,
/// so a retried request never reaches Mindbody twice; the result is recorded on the claim.
/// </summary>
public class StudioBookingClaim
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Unknown = "Unknown";

    public string ClaimKey { get; set; } = string.Empty;
    public string BuyerId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public long? MindbodyBookingId { get; set; }
    public string? ResultJson { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
