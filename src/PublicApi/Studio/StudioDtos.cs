using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(
    int Id,
    string? Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    string? Trainer,
    string? Location,
    int? SpotsLeft);

public record StudioClassListResponse(
    IReadOnlyList<StudioClassDto> Classes,
    bool Truncated,
    int? NextOffset);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(
    int SessionTypeId,
    IReadOnlyList<StudioSlotDto> Slots,
    bool Truncated,
    DateOnly? NextFrom);

/// <summary>
/// What the studio asks of every new client. Only needed with a shopper's first booking.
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
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How they heard of the studio (one of the studio's referral types).</summary>
    public string? ReferredBy { get; set; }
}

public class StudioClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>A start time from the session times list, ISO-8601 with its offset.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional: a particular trainer. Without it the first trainer free at that time is booked.</summary>
    public long? TrainerId { get; set; }
}

public class StudioAdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassBookingDto(
    long BookingId,
    int ClassId,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime);

public record StudioAppointmentBookingDto(
    long BookingId,
    int SessionTypeId,
    long TrainerId,
    int LocationId,
    DateTimeOffset StartTime,
    DateTimeOffset? EndTime);

public record StudioCancelDto(long BookingId, string Status);

public record StudioTrainerDto(
    long Id,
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
    bool? Active,
    bool? ClassTeacher,
    bool? AppointmentInstructor);

public record StudioTrainerListResponse(
    IReadOnlyList<StudioTrainerDto> Trainers,
    int? Total,
    bool Truncated,
    int? NextOffset);
