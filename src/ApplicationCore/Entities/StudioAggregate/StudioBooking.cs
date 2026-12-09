using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>A class or appointment booking. The primary key is the claim made before the Mindbody write.</summary>
public class StudioBooking
{
    public const string Pending = "Pending";
    public const string Confirmed = "Confirmed";
    public const string KindClass = "class";
    public const string KindAppointment = "appointment";

    /// <summary>Deterministic claim key, e.g. class:{clientId}:{classId}.</summary>
    public string ClaimKey { get; set; } = string.Empty;
    /// <summary>The booking id the app exposes.</summary>
    public Guid Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = KindClass;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>Mindbody visit id (class) or appointment id.</summary>
    public long? MindbodyBookingId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public string Status { get; set; } = Pending;
    public DateTime CreatedUtc { get; set; }
}
