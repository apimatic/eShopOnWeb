using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client; required with a shopper's first booking.</summary>
public class NewClientDetails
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
    int ClassId, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Instructor, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool IsComplete, DateOnly? NextFrom);

public record StudioSlotDto(int SessionTypeId, DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioBookingDto(string BookingId, string Kind, int? ClassId, int? SessionTypeId,
    DateTimeOffset? StartTime, DateTimeOffset? EndTime, int? LocationId);

public record StudioCancelDto(string BookingId, string Status);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Bio, string? ImageUrl,
    bool? TeachesClasses, bool? TakesAppointments, string? Email, string? MobilePhone, string? HomePhone,
    string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete, int TotalResults);
