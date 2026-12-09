using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client; required only with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio (one of the studio's referral sources).</summary>
    public string? ReferralSource { get; set; }
    /// <summary>Optional; derived from the shopper's login when omitted.</summary>
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with offset, as returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    public string? ShopperUsername { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, long? StaffId, string? StaffName, int? SpotsLeft);

public record ClassListResponse(DateOnly From, DateOnly To, IReadOnlyList<StudioClassDto> Classes, bool Truncated);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(int SessionTypeId, DateOnly From, DateOnly To, IReadOnlyList<SlotDto> Slots);

public record BookingDto(Guid BookingId, string Kind, string Status, DateTimeOffset? StartTime, DateTimeOffset? EndTime,
    int? ClassId, int? SessionTypeId, long? StaffId);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, bool? Active);

public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, bool Truncated);
