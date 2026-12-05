using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// What a shopper gives with their first booking: the home location they choose, their name and the details the
/// studio asks of every new client. Ignored once the shopper is already a studio client.
/// </summary>
public class FirstBookingDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio (one of the studio's referral types).</summary>
    public string? HowHeard { get; set; }
}

public class BookClassRequest : FirstBookingDetails
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : FirstBookingDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>ISO-8601 date-time (with offset) of a start time returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional trainer; otherwise the studio picks one who is free.</summary>
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(
    int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName, string? Trainer, int? SpotsLeft);

public record StudioClassListResponse(string From, string To, IReadOnlyList<StudioClassDto> Classes, bool Truncated, int TotalResults);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotsResponse(int SessionTypeId, string From, string To, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingResponse(
    string Kind, long BookingId, int? ClassId, int? SessionTypeId, int? LocationId, string StartTime, string EndTime);

public record StudioCancelResponse(string Kind, long BookingId, bool Cancelled);

public record StudioTrainerDto(
    long Id, string? FirstName, string? LastName, string? DisplayName, string? Bio, string? ImageUrl,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country,
    bool? ClassTeacher, bool? AppointmentInstructor);

public record StudioTrainersResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated, int TotalResults);
