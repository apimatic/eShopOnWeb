using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; given with the first booking only.</summary>
public class StudioProfileFields
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    /// <summary>Defaults to the eShop user name when that is an email address.</summary>
    public string? Email { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : StudioProfileFields
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioProfileFields
{
    public int SessionTypeId { get; set; }
    /// <summary>Any ISO-8601 date-time with an offset, as returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(
    int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Trainer, int? SpacesLeft);

public record ClassListResponse(IReadOnlyList<StudioClassDto> Classes, int? TotalResults, bool Truncated);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(int SessionTypeId, string? SessionType, IReadOnlyList<SlotDto> Slots);

public record BookingDto(
    long BookingId, string Kind, int? ClassId, int? SessionTypeId,
    DateTimeOffset? StartTime, DateTimeOffset? EndTime, string Status);

public record TrainerDto(
    long Id, string? FirstName, string? LastName, string? DisplayName, bool? Active,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country,
    bool? ClassTeacher, bool? AppointmentInstructor);

public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, int? TotalResults, bool Truncated);
