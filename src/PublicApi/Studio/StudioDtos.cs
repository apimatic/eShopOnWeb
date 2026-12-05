using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName,
    string? Trainer, int? MaxCapacity, int? TotalBooked);

public record StudioClassListDto(string From, string To, IReadOnlyList<StudioClassDto> Classes, bool Truncated);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListDto(int SessionTypeId, string From, string To, IReadOnlyList<StudioSlotDto> Slots, bool Truncated);

public record StudioTrainerDto(long Id, string? Name, string? FirstName, string? LastName, string? Email, string? HomePhone,
    string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country,
    bool? Active, bool? ClassTeacher, bool? AppointmentInstructor);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, int? TotalResults, bool Truncated);

/// <summary>What a new studio client must give with its first booking.</summary>
public class StudioRegistration
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio (one of the studio's referral types).</summary>
    public string? Referral { get; set; }
    /// <summary>Optional; defaults to the local part of the eShop user name.</summary>
    public string? FirstName { get; set; }
    /// <summary>Optional; defaults to the domain label of the eShop user name.</summary>
    public string? LastName { get; set; }
}

public record StudioBookingDto(string Kind, long BookingId, int? ClassId, int? SessionTypeId, int? LocationId, string StartTime, string EndTime, string Status);

public record StudioCancelDto(string Kind, long BookingId, string Status);
