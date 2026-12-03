using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client. Given with a shopper's first booking.</summary>
public class StudioProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest
{
    public int ClassId { get; set; }
    public StudioProfile? Profile { get; set; }
}

public class AppointmentBookingRequest
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset, one of the times the slots endpoint returned.</summary>
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public StudioProfile? Profile { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
    /// <summary>Only needed when the shopper has never been made a studio client.</summary>
    public StudioProfile? Profile { get; set; }
}

public record ClassDto(int Id, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Instructor);

public record ClassListResponse(DateOnly From, DateOnly To, IReadOnlyList<ClassDto> Classes, bool Truncated, int? NextOffset);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(int SessionTypeId, DateOnly From, DateOnly To, IReadOnlyList<SlotDto> Slots);

public record BookingDto(long BookingId, string Kind, int? ClassId, int? SessionTypeId, DateTimeOffset? StartTime, DateTimeOffset? EndTime,
    int? LocationId, long? StaffId);

public record CancelDto(long BookingId, string Status);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode,
    string? Country, string? Bio, string? ImageUrl, bool? Active, bool? AppointmentInstructor, bool? ClassTeacher);

public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, bool Truncated, int? NextOffset);

public record ClientLink(string ClientId, long? UniqueId);

public record StudioError(int Status, string Reason);
