using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity. The primary key is the claim:
/// a second concurrent creation for the same user is refused by the store.
/// </summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = StudioStates.Pending;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public DateTimeOffset CreatedUtc { get; set; }
    public int Version { get; set; }
}

public class StudioBooking
{
    /// <summary>Claim key: c:{user}:{classId} or a:{user}:{sessionTypeId}:{startUtc}.</summary>
    public string Key { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string State { get; set; } = StudioStates.Pending;
    public long? ProviderId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
    public int Version { get; set; }
}

public static class StudioStates
{
    public const string Pending = "Pending";
    public const string Active = "Active";
    public const string Booked = "Booked";
    public const string Cancelled = "Cancelled";
}

public static class StudioKinds
{
    public const string Class = "class";
    public const string Appointment = "appointment";
}
