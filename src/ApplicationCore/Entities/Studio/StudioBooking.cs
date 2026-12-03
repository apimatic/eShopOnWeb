using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// A booking claim and its result. The composite primary key is the claim: the store refuses a
/// second claim for the same client and target while an earlier generation is not cancelled.
/// </summary>
public class StudioBooking
{
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    public const string Pending = "Pending";
    public const string Booked = "Booked";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";

    public string Kind { get; set; } = KindClass;
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>class: the class id; appointment: "{sessionTypeId}:{start wall-clock ticks}".</summary>
    public string Target { get; set; } = string.Empty;
    public int Generation { get; set; }

    public string State { get; set; } = Pending;
    public long? BookingId { get; set; }
    public string OwnerUserKey { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>ISO-8601 with the site's UTC offset.</summary>
    public string? StartTime { get; set; }
    public string? EndTime { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
}
