using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

// ---- responses -------------------------------------------------------------------------------------------
// Every time is a DateTimeOffset: the JSON carries ISO-8601 with the studio's UTC offset for that instant.

public record StudioClassDto(
    int Id,
    string? Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Instructor,
    bool Full,
    bool WaitlistAvailable);

public record ClassListResponse(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<StudioClassDto> Classes,
    bool Truncated);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(
    int SessionTypeId,
    string? SessionTypeName,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<SlotDto> Slots,
    bool Truncated,
    DateOnly? NextFrom);

public record BookingResponse(
    string BookingId,
    string Kind,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    bool Waitlisted);

public record TrainerDto(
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

public record TrainerListResponse(
    IReadOnlyList<TrainerDto> Trainers,
    bool Truncated,
    bool ContactDetailsMasked);

public record StudioError(string Error, string Reason);

// ---- request bodies --------------------------------------------------------------------------------------

/// <summary>What the studio asks of every new client; only read on a shopper's first booking.</summary>
public class ClientProfileBody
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

public class BookClassBody : ClientProfileBody
{
    public int? ClassId { get; set; }
}

public class BookAppointmentBody : ClientProfileBody
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminBookClassBody
{
    /// <summary>The shopper's eShop user name or e-mail.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}
