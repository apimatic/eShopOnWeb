using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; given with the first booking.</summary>
public class StudioProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? HowDidYouHear { get; set; }
}

public class ClassBookingRequest : StudioProfile
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioProfile
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }

    /// <summary>ISO-8601 date-time; without an offset it is read in the studio's time zone.</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest : StudioProfile
{
    /// <summary>The shopper's eShop user name or email.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record ClassDto(
    int Id,
    string Name,
    int? LocationId,
    string? LocationName,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? SpotsLeft,
    string? TrainerName);

public record ClassListResult(IReadOnlyList<ClassDto> Classes, bool Complete);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResult(int SessionTypeId, IReadOnlyList<SlotDto> Slots);

public record BookingResult(
    string BookingId,
    string Status,
    int? ClassId,
    int? SessionTypeId,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime);

public record CancelResult(string BookingId, string Status);

public record TrainerDto(
    long? Id,
    string? FirstName,
    string? LastName,
    string? DisplayName,
    string? Email,
    string? HomePhone,
    string? MobilePhone,
    string? WorkPhone,
    string? Address,
    string? City,
    string? State,
    string? PostalCode,
    string? Country,
    string? Bio,
    string? ImageUrl,
    bool? Active,
    bool? ClassTeacher,
    bool? AppointmentInstructor);

public record TrainerListResult(IReadOnlyList<TrainerDto> Trainers, bool Complete);
