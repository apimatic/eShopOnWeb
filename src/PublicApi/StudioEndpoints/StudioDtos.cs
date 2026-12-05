using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioClassDto(
    int Id,
    string? Name,
    int? LocationId,
    string? LocationName,
    string? Trainer,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? SpotsLeft);

public record StudioClassListDto(List<StudioClassDto> Classes, bool IsPartial);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, List<StudioSlotDto> Slots);

/// <summary>What the studio asks of every new client; only needed with a shopper's first booking.</summary>
public class StudioProfileRequest
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
}

public class ClassBookingRequest : StudioProfileRequest
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioProfileRequest
{
    public int SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop identity (the login name carried in their token).</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioBookingDto(
    long BookingId,
    string Type,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? ClassId,
    int? SessionTypeId,
    long? StaffId,
    int? LocationId,
    string? Name);

public record StudioTrainerDto(
    long Id,
    string? FirstName,
    string? LastName,
    string? DisplayName,
    bool Active,
    bool IsAppointmentInstructor,
    bool IsClassTeacher,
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
    string? ImageUrl);

public record StudioTrainerListDto(List<StudioTrainerDto> Trainers, bool IsPartial);
