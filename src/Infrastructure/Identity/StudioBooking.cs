using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// A studio booking made through this application. Primary key (UserName, Kind, ReferenceKey) is the claim:
/// the second identical request is refused by the store before Mindbody is called.
/// </summary>
public class StudioBooking
{
    public const string ClassKind = "Class";
    public const string AppointmentKind = "Appointment";

    public const string Claimed = "Claimed";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    [MaxLength(256)]
    public string UserName { get; set; } = "";
    [MaxLength(16)]
    public string Kind { get; set; } = "";
    [MaxLength(128)]
    public string ReferenceKey { get; set; } = "";
    [MaxLength(16)]
    public string Status { get; set; } = Claimed;
    /// <summary>Mindbody visit id (class) or appointment id.</summary>
    [MaxLength(32)]
    public string? BookingId { get; set; }
    [MaxLength(64)]
    public string ClientId { get; set; } = "";
    public bool Paid { get; set; }
    public DateTime? StartsAtUtc { get; set; }
    public DateTime? EndsAtUtc { get; set; }
    /// <summary>Sent to Mindbody as PartnerExternalId (appointments) so an unknown outcome can be reconciled.</summary>
    public Guid ExternalId { get; set; } = Guid.NewGuid();
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    [ConcurrencyCheck]
    public Guid Version { get; set; } = Guid.NewGuid();
}
