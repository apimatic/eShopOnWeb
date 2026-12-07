using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// A booking made through this application. The booking id is the handle
/// shoppers use to cancel, and is not a Mindbody identifier.
/// </summary>
public class StudioBooking : IAggregateRoot
{
    public string BookingId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public string Status { get; set; } = "Booked";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
