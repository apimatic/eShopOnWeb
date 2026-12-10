using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// What the studio asks of every new client. Only read when the shopper has no studio client yet
/// (their first booking); ignored afterwards.
/// </summary>
public class NewClientDetails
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
    /// <summary>How the shopper heard of the studio; one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : NewClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : NewClientDetails
{
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public int LocationId { get; set; }
    /// <summary>The session's start; must be one of the offered start times.</summary>
    public DateTimeOffset StartTime { get; set; }
}

public class AdminClassBookingRequest : NewClientDetails
{
    /// <summary>The shopper's eShop user name or e-mail address.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(
    int Id,
    string? Name,
    string? Description,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    long? TrainerId,
    string? TrainerName,
    int? SpacesLeft,
    bool WaitlistAvailable);

public record StudioClassListResponse(DateOnly From, DateOnly To, IReadOnlyList<StudioClassDto> Classes, bool Truncated);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(int SessionTypeId, DateOnly From, DateOnly To, IReadOnlyList<StudioSlotDto> Slots, bool Truncated, DateOnly? NextFrom);

public record StudioBookingDto(
    long BookingId,
    string Kind,
    int TargetId,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime,
    bool Waitlisted);

public record StudioCancelDto(long BookingId, string Status);

public record StudioTrainerDto(
    long Id,
    string? FirstName,
    string? LastName,
    string? DisplayName,
    string? Email,
    string? HomePhone,
    string? MobilePhone,
    string? WorkPhone,
    string? Address,
    string? City,
    string? State,
    string? PostalCode,
    string? Country);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, int? TotalResults, bool Truncated);
