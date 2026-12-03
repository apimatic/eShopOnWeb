using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public static class StudioState
{
    public const string Pending = "Pending";
    public const string Active = "Active";
    public const string Booked = "Booked";
    public const string Unknown = "Unknown";
    public const string Cancelled = "Cancelled";
}

/// <summary>Links an eShop identity to its Mindbody client. The primary key is the claim.</summary>
public class StudioClient
{
    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = StudioState.Pending;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A class booking. Key (UserId, ClassId, Generation): a new generation is claimed after a cancellation.</summary>
public class StudioClassBooking
{
    public string UserId { get; set; } = string.Empty;
    public int ClassId { get; set; }
    public int Generation { get; set; }
    public string State { get; set; } = StudioState.Pending;
    public string MindbodyClientId { get; set; } = string.Empty;
    public long? VisitId { get; set; }
    public DateTime? StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>An appointment booking. Key (UserId, SessionTypeId, StartUtc, LocationId, Generation).</summary>
public class StudioAppointmentBooking
{
    public string UserId { get; set; } = string.Empty;
    public int SessionTypeId { get; set; }
    public DateTime StartUtc { get; set; }
    public int LocationId { get; set; }
    public int Generation { get; set; }
    public string State { get; set; } = StudioState.Pending;
    public string MindbodyClientId { get; set; } = string.Empty;
    public string ClaimReference { get; set; } = string.Empty;
    public long? AppointmentId { get; set; }
    public long? StaffId { get; set; }
    public DateTime? EndUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
