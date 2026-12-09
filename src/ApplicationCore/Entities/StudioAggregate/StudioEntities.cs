using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// An insert-or-fail claim: the primary key refuses a second request for the same intent.
/// </summary>
public class StudioClaim
{
    public const string Pending = "Pending";
    public const string Succeeded = "Succeeded";

    public string Key { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    public string? Result { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>Link between an eShop identity and its studio (Mindbody) client; one per identity.</summary>
public class StudioClient
{
    public string UserKey { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public long? MindbodyUniqueId { get; set; }
}

/// <summary>Ledger of bookings made through this app, used to check that a booking belongs to its caller.</summary>
public class StudioBooking
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public string BookingId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public string ClaimKey { get; set; } = string.Empty;
    public DateTime StartLocal { get; set; }
}
