using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What the studio asks of every new client; required with a shopper's first booking.</summary>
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
    public string? MobilePhone { get; set; }
    /// <summary>How they heard of the studio (one of the studio's referral types).</summary>
    public string? ReferredBy { get; set; }
}

/// <summary>The client details may be given flat or inside <c>newClient</c>; the nested block wins per field.</summary>
public class StudioBookingBase : StudioClientDetails
{
    public StudioClientDetails? NewClient { get; set; }

    public StudioClientDetails Details() => new()
    {
        FirstName = NewClient?.FirstName ?? FirstName,
        LastName = NewClient?.LastName ?? LastName,
        HomeLocationId = NewClient?.HomeLocationId ?? HomeLocationId,
        StreetAddress = NewClient?.StreetAddress ?? StreetAddress,
        City = NewClient?.City ?? City,
        State = NewClient?.State ?? State,
        PostalCode = NewClient?.PostalCode ?? PostalCode,
        DateOfBirth = NewClient?.DateOfBirth ?? DateOfBirth,
        MobilePhone = NewClient?.MobilePhone ?? MobilePhone,
        ReferredBy = NewClient?.ReferredBy ?? ReferredBy,
    };
}

public class BookClassRequest : StudioBookingBase
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : StudioBookingBase
{
    public int? SessionTypeId { get; set; }
    /// <summary>A start time offered by <c>GET /api/studio/slots</c>, ISO-8601 with its offset.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public int? LocationId { get; set; }
    /// <summary>Optional trainer; when omitted a trainer who is free then is chosen.</summary>
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(int ClassId, string Name, string StartTime, string EndTime, int? LocationId, string? LocationName, string? Trainer, int? SpotsLeft, bool IsWaitlistAvailable);

public record StudioClassListDto(List<StudioClassDto> Classes, bool IsComplete, int? NextOffset);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListDto(int SessionTypeId, List<StudioSlotDto> Slots, bool IsComplete);

public record StudioBookingDto(string BookingId, string Kind, string StartTime, string EndTime, int? ClassId, int? SessionTypeId, int? LocationId, long? StaffId);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? Bio, string? ImageUrl,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country,
    bool? ClassTeacher, bool? AppointmentInstructor);

public record StudioTrainerListDto(List<StudioTrainerDto> Trainers, bool IsComplete, int? NextOffset);

public record StudioError(string Message, string Code);
