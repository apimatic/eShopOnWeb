using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A class a shopper can attend. Trainer contact details and other clients never appear here.</summary>
public record StudioClassDto(
    int Id,
    string? Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Trainer);

public record ListStudioClassesResponse(IReadOnlyList<StudioClassDto> Classes, bool Truncated);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record ListStudioSlotsResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool Truncated);

/// <summary>
/// What the studio asks of every new client. Only read on a shopper's first booking.
/// </summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio.</summary>
    public string? ReferredBy { get; set; }
}

public class BookStudioClassRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class BookStudioAppointmentRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset, as listed by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
}

public class AdminBookStudioClassRequest : StudioClientDetails
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record ClassBookingResponse(
    int BookingId,
    int ClassId,
    long? VisitId,
    string? Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime);

public record AppointmentBookingResponse(
    long BookingId,
    int SessionTypeId,
    long? StaffId,
    int LocationId,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime);

public record TrainerDto(
    long? Id,
    string? DisplayName,
    string? FirstName,
    string? LastName,
    bool? Active,
    bool? ClassTeacher,
    bool? AppointmentInstructor,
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

public record ListTrainersResponse(IReadOnlyList<TrainerDto> Trainers, bool Truncated);
