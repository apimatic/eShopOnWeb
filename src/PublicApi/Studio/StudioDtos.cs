using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Every time is a <see cref="DateTimeOffset"/> carrying the studio's UTC offset, serialised as ISO-8601 with that offset.</summary>
public record StudioClassDto(
    int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? TrainerName, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Items, bool Truncated);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? MobilePhone,
    string? HomePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode,
    string? Country, bool TeachesClasses, bool TakesAppointments);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Items, bool Truncated);

/// <summary>Details the studio asks of every new client; required with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobileNumber { get; set; }
    /// <summary>How the shopper heard of the studio: one of the studio's referral types.</summary>
    public string? HowHeard { get; set; }
}

public class StudioClassBookingRequest
{
    public int? ClassId { get; set; }
    /// <summary>Required with the shopper's first booking only.</summary>
    public StudioClientDetails? Client { get; set; }
}

public class StudioAppointmentBookingRequest
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional: a particular trainer. Without it the first trainer free at that time is used.</summary>
    public long? StaffId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class StudioAdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
    /// <summary>Only when the shopper is not yet a studio client.</summary>
    public StudioClientDetails? Client { get; set; }
}

public record StudioBookingDto(
    long BookingId, string Kind, int? ClassId, int? SessionTypeId, int? LocationId, long? TrainerId,
    DateTimeOffset StartTime, DateTimeOffset EndTime);
