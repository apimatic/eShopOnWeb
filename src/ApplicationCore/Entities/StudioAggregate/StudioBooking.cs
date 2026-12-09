using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>A booking this application made at the studio, on behalf of one eShop user.</summary>
public class StudioBooking
{
    public const string ClassKind = "class";
    public const string AppointmentKind = "appointment";

    /// <summary>Primary key: "{Kind}:{MindbodyId}".</summary>
    public string BookingKey { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public long MindbodyId { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    /// <summary>Class bookings only.</summary>
    public int? ClassId { get; set; }
    /// <summary>Appointment bookings only.</summary>
    public int? SessionTypeId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime? CancelledUtc { get; set; }

    public static string MakeKey(string kind, long mindbodyId) => $"{kind}:{mindbodyId}";
}
