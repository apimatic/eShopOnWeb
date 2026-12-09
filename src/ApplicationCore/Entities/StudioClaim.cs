using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one studio (Mindbody) write. The (Kind, Key) primary key is what rejects a second caller:
/// the row is inserted before the Mindbody call is made and completed after it.
/// The same row records the link between an eShop user and their studio client, and the bookings
/// a shopper made, so a cancel can be restricted to the caller's own bookings.
/// </summary>
public class StudioClaim
{
    public const string KindClient = "client";
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";
    public const string KindCancelClass = "cancel-class";
    public const string KindCancelAppointment = "cancel-appointment";

    public const string StatePending = "Pending";
    public const string StateConfirmed = "Confirmed";

    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    /// <summary>Normalised eShop user name that owns the claim.</summary>
    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = StatePending;
    /// <summary>Mindbody client id (client), visit id (class), appointment id (appointment), booking id (cancel-*).</summary>
    public string? Reference { get; set; }
    /// <summary>Mindbody class id for class bookings (needed to cancel).</summary>
    public int? ClassId { get; set; }
    /// <summary>Serialized result, replayed when the same request arrives again.</summary>
    public string? ResultJson { get; set; }
    /// <summary>True when the outcome of the Mindbody write could not be settled.</summary>
    public bool Unknown { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public int Version { get; set; }
}
