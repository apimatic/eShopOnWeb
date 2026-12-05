using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A claim on one studio write (a booking or a cancellation), taken before the provider is called.
/// The primary key is derived from what the request is for, so the same request twice collides.
/// </summary>
public class StudioBookingClaim
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public const string PendingStatus = "Pending";
    public const string DoneStatus = "Done";
    public const string CancelledStatus = "Cancelled";

    public string ClaimKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string OwnerKey { get; set; } = string.Empty;
    public string ProviderClientId { get; set; } = string.Empty;
    public string Status { get; set; } = PendingStatus;
    public string? ProviderBookingId { get; set; }
    public int? ClassId { get; set; }
    public DateTime? StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    public DateTime ClaimedUtc { get; set; }
}
