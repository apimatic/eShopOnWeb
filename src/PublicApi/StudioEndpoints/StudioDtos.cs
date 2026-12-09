using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioClassDto(
    int Id,
    string? Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Trainer,
    int? MaxCapacity,
    int? TotalBooked);

public record StudioClassListResponse(DateOnly From, DateOnly To, List<StudioClassDto> Classes);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, DateOnly From, DateOnly To, List<StudioSlotDto> Slots);

/// <summary>What the studio asks of every new client, given with the first booking.</summary>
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
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioBookingDto(
    string Kind,
    long BookingId,
    int? ClassId,
    int? SessionTypeId,
    int? LocationId,
    long? StaffId,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime);

public record StudioCancelDto(string Kind, long BookingId, bool Cancelled);

public record StudioTrainerDto(
    long Id,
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
    bool ClassTeacher,
    bool AppointmentInstructor);
