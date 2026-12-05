using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The details the studio asks of every new client. Only needed with a shopper's first booking.
/// </summary>
public class StudioRegistration
{
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class BookClassRequest : StudioRegistration
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : StudioRegistration
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public int? LocationId { get; set; }
}

public class AdminBookClassRequest : StudioRegistration
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Trainer, int? MaxCapacity, int? TotalBooked);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, bool Truncated, int TotalResults);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool Truncated);

public record StudioBookingResponse(long BookingId, string Kind, string Status, DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioTrainerDto(long? Id, string? DisplayName, string? FirstName, string? LastName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, bool? Active, bool? ClassTeacher, bool? AppointmentInstructor);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated, int TotalResults);
