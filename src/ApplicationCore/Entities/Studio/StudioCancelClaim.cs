using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// Claim for one cancellation. The composite primary key (Kind, BookingId) refuses a second concurrent
/// cancel of the same booking.
/// </summary>
public class StudioCancelClaim
{
    public const string CANCELLING = "Cancelling";
    public const string CANCELLED = "Cancelled";

    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public string State { get; set; } = CANCELLING;
    public string OwnerShopperId { get; set; } = string.Empty;
    public DateTime ClaimedUtc { get; set; }
}
