using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A class a shopper can attend. Times are ISO-8601 with the studio's UTC offset.</summary>
public record StudioClassDto(
    int Id,
    string? Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Teacher,
    int? MaxCapacity,
    int? SpotsLeft,
    bool IsFull,
    bool IsWaitlistAvailable);

public record StudioClassListResponse(
    string TimeZone,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<StudioClassDto> Classes,
    bool Truncated,
    int TotalResults);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(
    int SessionTypeId,
    string? SessionTypeName,
    string TimeZone,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<StudioSlotDto> Slots);

/// <summary>What the studio holds for a booking; identical for the first call and for a repeat.</summary>
public record StudioBookingDto(
    string BookingId,
    string Kind,
    string? Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? ClassId,
    int? SessionTypeId,
    long? StaffId,
    int? LocationId,
    string Status);

public record StudioCancellationDto(string BookingId, string Kind, string Status);

/// <summary>A trainer with every contact detail the studio holds.</summary>
public record StudioTrainerDto(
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
    bool? AppointmentInstructor,
    bool? ClassTeacher);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated, int TotalResults);

/// <summary>
/// The details the studio asks of every new client. Only read on a shopper's first booking.
/// Names are optional: the studio needs them, so they default from the eShop identity.
/// </summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? HowHeard { get; set; }
}

public class StudioClassBookingBody : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class StudioAppointmentBookingBody : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with a UTC offset.</summary>
    public string? StartTime { get; set; }
    public int LocationId { get; set; }
    public long? StaffId { get; set; }
}

public class StudioAdminClassBookingBody
{
    /// <summary>The shopper's eShop user name (their studio e-mail).</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}
