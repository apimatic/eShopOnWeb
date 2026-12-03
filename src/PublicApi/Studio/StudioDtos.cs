using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A class a shopper can attend. Times are ISO-8601 date-times with the studio's UTC offset.</summary>
public sealed class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    /// <summary>The instructor's display name only; contact details are never shown to shoppers.</summary>
    public string? Instructor { get; set; }
    public int? SpotsLeft { get; set; }
}

public sealed class StudioClassList
{
    public List<StudioClassDto> Classes { get; set; } = new();
    public int TotalResults { get; set; }
    /// <summary>True when the studio has more classes in the range than were returned.</summary>
    public bool Truncated { get; set; }
}

public sealed class StudioSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public sealed class StudioSlotList
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool Truncated { get; set; }
}

public sealed class StudioBookingDto
{
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = string.Empty;
    /// <summary>The id to cancel the booking with.</summary>
    public long BookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public sealed class StudioTrainerDto
{
    public long Id { get; set; }
    public bool Active { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? HomePhone { get; set; }
    public string? MobilePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
    public bool TeachesClasses { get; set; }
    public bool TeachesAppointments { get; set; }
}

public sealed class StudioTrainerList
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public int TotalResults { get; set; }
    public bool Truncated { get; set; }
}

/// <summary>
/// What the studio asks of every new client. Only the first booking of a shopper needs it; later bookings
/// ignore it.
/// </summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio; one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
}

/// <summary>Outcome of a write that is claimed once: the result, or "still being done by the first request".</summary>
public sealed record Once<T>(T? Value, bool Pending) where T : class;
