using System;

namespace Microsoft.eShopWeb.Infrastructure.Data.Studio;

/// <summary>Insert-or-fail claim: the primary key is the claim key, so two identical requests cannot both win.</summary>
public class StudioClaim
{
    public string Key { get; set; } = string.Empty;
    /// <summary>Pending | Done | Unknown</summary>
    public string State { get; set; } = "Pending";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The Mindbody client created once from an eShop identity.</summary>
public class StudioClient
{
    public string UserId { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
}

public class StudioBooking
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = string.Empty;
    /// <summary>Class | Appointment</summary>
    public string Kind { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? MindbodyClassId { get; set; }
    public long? MindbodyVisitId { get; set; }
    public long? MindbodyAppointmentId { get; set; }
    public string ClaimKey { get; set; } = string.Empty;
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset EndUtc { get; set; }
    /// <summary>Booked | Cancelled</summary>
    public string Status { get; set; } = "Booked";
}
