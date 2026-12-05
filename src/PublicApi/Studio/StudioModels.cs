using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; required with the first booking only.</summary>
public class StudioProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public record StudioClassDto(
    int Id,
    string? Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Trainer,
    int? SpotsLeft,
    bool WaitlistAvailable);

public record StudioClassList(
    DateOnly From,
    DateOnly To,
    int Total,
    bool Truncated,
    IReadOnlyList<StudioClassDto> Classes);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotList(
    int SessionTypeId,
    string? SessionTypeName,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(
    long BookingId,
    string Kind,
    string Status,
    int? ClassId,
    int? SessionTypeId,
    string? Name,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime,
    int? LocationId);

public record StudioCancelDto(long BookingId, string Kind, string Status);

public record StudioTrainerDto(
    long? Id,
    string? FirstName,
    string? LastName,
    string? DisplayName,
    bool Active,
    bool? IsClassTeacher,
    bool? IsAppointmentInstructor,
    string? Email,
    string? MobilePhone,
    string? HomePhone,
    string? WorkPhone,
    string? Address,
    string? City,
    string? State,
    string? PostalCode,
    string? Country);

public record StudioTrainerList(int Total, bool Truncated, IReadOnlyList<StudioTrainerDto> Trainers);
