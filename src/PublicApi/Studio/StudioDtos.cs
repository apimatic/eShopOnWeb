using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// What the studio asks of every new client. Only read on a shopper's first booking.
/// </summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How they heard of the studio (one of the studio's referral types).</summary>
    public string? HowHeard { get; set; }
}

public class BookClassRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time, with offset, of one of the times returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public int? LocationId { get; set; }
    public long? TrainerId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(
    int Id, string? Name, string? Description, int? LocationId, string? LocationName, string? Trainer,
    DateTimeOffset StartTime, DateTimeOffset EndTime, int? SpotsLeft);

public record StudioClassListResponse(DateOnly From, DateOnly To, IReadOnlyList<StudioClassDto> Classes, bool Truncated);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, string? SessionTypeName, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingDto(
    string BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId, int? LocationId,
    DateTimeOffset? StartTime, DateTimeOffset? EndTime);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? MobilePhone,
    string? HomePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode,
    string? Country, bool? Active, bool? TeachesClasses, bool? TakesAppointments);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated);

public record StudioError(string Message);
