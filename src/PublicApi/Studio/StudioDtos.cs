using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

// Every date-time below is a DateTimeOffset, which the JSON serializer writes as ISO-8601 with its UTC offset.

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public string? Trainer { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? ProgramName { get; set; }
    public int? SpotsLeft { get; set; }
}

public class ClassListResponse
{
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    /// <summary>False when the studio's timetable could not be read to the end.</summary>
    public bool IsComplete { get; set; }
    public List<StudioClassDto> Classes { get; set; } = new();
}

public class StudioSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class SlotListResponse
{
    public int SessionTypeId { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? Name { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public bool? Active { get; set; }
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
    public string? EmployeeId { get; set; }
}

public class TrainerListResponse
{
    public bool IsComplete { get; set; }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
}

/// <summary>What the studio asks of every new client; sent with a shopper's first booking.</summary>
public class StudioProfile
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio (one of the studio's referral types).</summary>
    public string? ReferredBy { get; set; }
}

public class BookClassRequest
{
    public int ClassId { get; set; }
    /// <summary>Required with the shopper's first booking only.</summary>
    public StudioProfile? Profile { get; set; }
}

public class BookAppointmentRequest
{
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with a UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public StudioProfile? Profile { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name (or e-mail).</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
    /// <summary>Needed only when the shopper has no studio client yet.</summary>
    public StudioProfile? Profile { get; set; }
}

public class StudioBookingResponse
{
    public string BookingId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
}
