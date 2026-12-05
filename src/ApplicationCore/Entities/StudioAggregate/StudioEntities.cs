using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>The studio (Mindbody) client created once for an eShop identity. Primary key = eShop user name.</summary>
public class StudioClient
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";
    public const string Unknown = "Unknown";

    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = Creating;
    public int HomeLocationId { get; set; }
    public string? MindbodyClientId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
}

/// <summary>A booking made through this app. Primary key = the deterministic dedupe key (the claim).</summary>
public class StudioBooking
{
    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Unknown = "Unknown";
    public const string Cancelled = "Cancelled";

    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    public string Key { get; set; } = string.Empty;
    public Guid BookingId { get; set; }
    public string Kind { get; set; } = ClassKind;
    public string OwnerUserName { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? MindbodyClientId { get; set; }
    public int? ClassId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset? EndUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
}

/// <summary>Claim on cancelling a booking. Primary key = booking id; kept as a tombstone once done.</summary>
public class StudioBookingCancellation
{
    public const string Pending = "Pending";
    public const string Done = "Done";

    public Guid BookingId { get; set; }
    public string State { get; set; } = Pending;
    public DateTimeOffset CreatedUtc { get; set; }
}
