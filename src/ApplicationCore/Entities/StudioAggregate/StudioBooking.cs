using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioStates
{
    public const string Claimed = "Claimed";
    public const string Ready = "Ready";
    public const string Booked = "Booked";
    public const string Waitlisted = "Waitlisted";
    public const string Cancelled = "Cancelled";
}

/// <summary>
/// A booking made through this application. Key = (BookingKey, Generation); the public booking id is <see cref="Id"/>.
/// </summary>
public class StudioBooking
{
    public string BookingKey { get; set; } = string.Empty;
    public int Generation { get; set; }
    public Guid Id { get; set; }
    public string Kind { get; set; } = "class"; // class | appointment
    public string OwnerUserId { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string State { get; set; } = StudioStates.Claimed;
    public int? ClassId { get; set; }
    public long? VisitId { get; set; }
    public long? WaitlistEntryId { get; set; }
    public long? AppointmentId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>Site wall-clock start (ISO, no offset).</summary>
    public DateTime? StartWall { get; set; }
    public DateTime? EndWall { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }
    public int Version { get; set; }
}

/// <summary>Claim for a cancellation; PK = BookingId so a second cancel cannot reach Mindbody.</summary>
public class StudioBookingCancel
{
    public Guid BookingId { get; set; }
    public string State { get; set; } = StudioStates.Claimed;
    public DateTimeOffset ClaimedAt { get; set; }
    public int Version { get; set; }
}
