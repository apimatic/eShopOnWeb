using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Details the studio asks of every new client; required with a shopper's first booking.</summary>
public class StudioProfile
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequest : StudioProfile
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioProfile
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The eShop user name of the shopper.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(int ClassId, string? Name, string StartTime, string EndTime, int? LocationId,
    string? LocationName, string? TrainerName, int? Capacity, int? Booked, bool IsFull, bool IsWaitlistAvailable);

public record StudioClassesResponse(string From, string To, IReadOnlyList<StudioClassDto> Classes);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotsResponse(int SessionTypeId, string From, string To, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingResponse(long BookingId, string Kind, int? ClassId, string? StartTime, string? EndTime,
    string? Status);

public record StudioCancelResponse(long BookingId, string Status);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active);

public record StudioTrainersResponse(IReadOnlyList<StudioTrainerDto> Trainers);
