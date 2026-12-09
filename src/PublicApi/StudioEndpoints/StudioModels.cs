using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The details the studio asks of every new client, given with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>ISO date, e.g. 1990-04-23.</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public record StudioClassDto(int Id, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? Location, string? Trainer, int? SpotsLeft);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, DateTime From, DateTime To, bool IsComplete);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(long BookingId, string Kind, int? ClassId, int? SessionTypeId, string? Trainer,
    DateTimeOffset? StartTime, DateTimeOffset? EndTime, string Status);

public record StudioCancelResponse(long BookingId, string Status);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active, bool? ClassTeacher,
    bool? AppointmentInstructor);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete, int TotalResults);
