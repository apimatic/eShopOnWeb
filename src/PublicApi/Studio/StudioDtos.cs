using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client; sent with a shopper's first booking.</summary>
public class StudioProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
    public int? HomeLocationId { get; set; }
}

public record StudioClassDto(
    int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? TrainerName, int? SpotsLeft);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, bool IsComplete);

public record StudioSlotDto(int SessionTypeId, DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingResponse(
    string BookingId, string Kind, int? ClassId, int? SessionTypeId, string? Name,
    DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete);
