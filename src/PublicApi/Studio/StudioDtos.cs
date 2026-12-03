using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; given once, with the first booking.</summary>
public record StudioProfile
{
    public int? HomeLocationId { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? AddressLine1 { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? PostalCode { get; init; }
    /// <summary>yyyy-MM-dd</summary>
    public string? BirthDate { get; init; }
    public string? MobilePhone { get; init; }
    /// <summary>How the shopper heard of the studio; one of the studio's referral types.</summary>
    public string? ReferredBy { get; init; }
}

/// <summary>The first-booking details may sit directly on the request or under <c>profile</c>.</summary>
public record ClassBookingRequest : StudioProfile
{
    public int? ClassId { get; init; }
    public StudioProfile? Profile { get; init; }
}

public record AppointmentBookingRequest : StudioProfile
{
    public int? SessionTypeId { get; init; }
    /// <summary>Where the session takes place.</summary>
    public int? LocationId { get; init; }
    /// <summary>ISO-8601 date-time. With an offset it is an instant; without, the studio's local time.</summary>
    public string? StartTime { get; init; }
    /// <summary>Optional: a particular trainer. Otherwise the first free trainer is used.</summary>
    public long? StaffId { get; init; }
    public StudioProfile? Profile { get; init; }
}

public record AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name (or email, or user id).</summary>
    public string? Shopper { get; init; }
    public int? ClassId { get; init; }
}

public record StudioClassDto
{
    public int Id { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset StartTime { get; init; }
    public DateTimeOffset EndTime { get; init; }
    public int? LocationId { get; init; }
    public string? LocationName { get; init; }
    public string? Trainer { get; init; }
    public int? SpotsLeft { get; init; }
}

public record StudioClassesResponse
{
    public IReadOnlyList<StudioClassDto> Classes { get; init; } = [];
    /// <summary>True when the studio has more classes in the range than could be read.</summary>
    public bool Truncated { get; init; }
    public DateOnly From { get; init; }
    public DateOnly To { get; init; }
}

public record StudioSlotDto
{
    public DateTimeOffset StartTime { get; init; }
    public DateTimeOffset EndTime { get; init; }
}

public record StudioSlotsResponse
{
    public int SessionTypeId { get; init; }
    public string? SessionTypeName { get; init; }
    public IReadOnlyList<StudioSlotDto> Slots { get; init; } = [];
    public DateOnly From { get; init; }
    public DateOnly To { get; init; }
}

public record StudioBookingDto
{
    public string BookingId { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    /// <summary>Confirmed, or Pending when the studio has not yet confirmed (retrying the same request settles it).</summary>
    public string State { get; init; } = string.Empty;
    public int? ClassId { get; init; }
    public int? SessionTypeId { get; init; }
    public int? LocationId { get; init; }
    public long? StaffId { get; init; }
    public DateTimeOffset? StartTime { get; init; }
    public DateTimeOffset? EndTime { get; init; }
}

public record StudioTrainerDto
{
    public long? Id { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? Name { get; init; }
    public string? DisplayName { get; init; }
    public bool Active { get; init; }
    public bool AppointmentInstructor { get; init; }
    public bool ClassTeacher { get; init; }
    public string? Bio { get; init; }
    public string? ImageUrl { get; init; }
    public string? Email { get; init; }
    public string? HomePhone { get; init; }
    public string? MobilePhone { get; init; }
    public string? WorkPhone { get; init; }
    public string? Address { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? PostalCode { get; init; }
    public string? Country { get; init; }
}

public record StudioTrainersResponse
{
    public IReadOnlyList<StudioTrainerDto> Trainers { get; init; } = [];
    public int Total { get; init; }
}
