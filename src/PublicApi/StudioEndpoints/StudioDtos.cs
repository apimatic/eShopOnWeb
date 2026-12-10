using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Error body of every studio endpoint.</summary>
public sealed record StudioError(int StatusCode, string Code, string Message);

/// <summary>A class shoppers can attend. Times are ISO-8601 date-times with the studio's UTC offset.</summary>
public sealed record StudioClassDto(
    int Id,
    string? Name,
    string? Description,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Trainer,
    int? SpotsLeft);

public sealed record StudioClassListResponse(DateOnly From, DateOnly To, IReadOnlyList<StudioClassDto> Classes);

public sealed record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public sealed record StudioSlotListResponse(
    int SessionTypeId, string? SessionTypeName, DateOnly From, DateOnly To, IReadOnlyList<StudioSlotDto> Slots);

/// <summary>
/// The details the studio asks of every new client. Only needed with a shopper's first booking.
/// </summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }

    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }

    /// <summary>How the shopper heard of the studio; one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
}

public sealed class ClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public sealed class AdminClassBookingRequest : StudioClientDetails
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public sealed class AppointmentBookingRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }

    /// <summary>ISO-8601 date-time with offset, as returned by the slots endpoint.</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public sealed record ClassBookingResponse(
    string BookingId, int ClassId, string? ClassName, DateTimeOffset StartTime, DateTimeOffset EndTime);

public sealed record AppointmentBookingResponse(
    string BookingId, int SessionTypeId, int LocationId, long? StaffId, DateTimeOffset StartTime, DateTimeOffset EndTime);

public sealed record TrainerDto(
    long? Id,
    string? FirstName,
    string? LastName,
    string? Name,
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

public sealed record TrainerListResponse(int Count, IReadOnlyList<TrainerDto> Trainers);
