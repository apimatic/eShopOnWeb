using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What the studio asks of every new client; required with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }

    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }

    /// <summary>How the shopper heard of the studio (one of the studio's referral types).</summary>
    public string? HowHeard { get; set; }
}

public class BookClassRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class BookAppointmentRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }

    /// <summary>ISO-8601 date-time with its UTC offset; must be one of the times listed by the slots endpoint.</summary>
    public DateTimeOffset StartTime { get; set; }

    /// <summary>Optional: a trainer; when omitted any trainer who is free is used.</summary>
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Trainer, int? SpotsLeft);

public record ClassListResponse(IReadOnlyList<StudioClassDto> Classes, DateOnly From, DateOnly To, bool Truncated, int? TotalResults);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(int SessionTypeId, string? SessionTypeName, IReadOnlyList<SlotDto> Slots, bool Truncated);

/// <summary>Status is <c>booked</c>, <c>cancelled</c>, or <c>pending</c> (the studio has not confirmed yet; repeat the request to settle it).</summary>
public record BookingResponse(string BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId, int? LocationId,
    long? StaffId, DateTimeOffset? StartTime, DateTimeOffset? EndTime);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? HomePhone,
    string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country,
    string? Bio, string? ImageUrl);

public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, bool Truncated, int? TotalResults);

public record ErrorResponse(int Status, string Reason);
