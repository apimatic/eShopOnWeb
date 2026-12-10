using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioClassDto(
    int Id,
    string? Name,
    string? Description,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Instructor,
    int? SpotsLeft,
    bool WaitlistAvailable);

public record StudioClassListResponse(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<StudioClassDto> Classes,
    bool IsTruncated,
    int? TotalResults);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotsResponse(
    int SessionTypeId,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<StudioSlotDto> Slots,
    bool IsTruncated);

public record StudioBookingResponse(
    long BookingId,
    string Kind,
    string Status,
    int? ClassId,
    int? SessionTypeId,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime);

public record StudioCancelResponse(long BookingId, string Kind, string Status);

public record StudioTrainerDto(
    long? Id,
    string? FirstName,
    string? LastName,
    string? DisplayName,
    bool Active,
    bool ClassTeacher,
    bool AppointmentInstructor,
    string? Email,
    string? HomePhone,
    string? MobilePhone,
    string? WorkPhone,
    string? Address,
    string? City,
    string? State,
    string? PostalCode,
    string? Country,
    string? Bio,
    string? ImageUrl);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool IsTruncated, int? TotalResults);

/// <summary>
/// What the studio asks of every new client; only needed on a shopper's first booking. Several spellings are accepted
/// for the fields a mobile client is likely to name differently.
/// </summary>
public class StudioRegistration
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }

    public string? AddressLine1 { get; set; }
    [JsonPropertyName("streetAddress")] public string? StreetAddress { set => AddressLine1 ??= value; }
    [JsonPropertyName("address")] public string? Address { set => AddressLine1 ??= value; }
    [JsonPropertyName("street")] public string? Street { set => AddressLine1 ??= value; }

    public string? City { get; set; }
    public string? State { get; set; }

    public string? PostalCode { get; set; }
    [JsonPropertyName("zip")] public string? Zip { set => PostalCode ??= value; }
    [JsonPropertyName("zipCode")] public string? ZipCode { set => PostalCode ??= value; }

    public DateOnly? BirthDate { get; set; }
    [JsonPropertyName("dateOfBirth")] public DateOnly? DateOfBirth { set => BirthDate ??= value; }

    public string? MobilePhone { get; set; }
    [JsonPropertyName("mobileNumber")] public string? MobileNumber { set => MobilePhone ??= value; }
    [JsonPropertyName("phone")] public string? Phone { set => MobilePhone ??= value; }

    public string? ReferredBy { get; set; }
    [JsonPropertyName("referralSource")] public string? ReferralSource { set => ReferredBy ??= value; }
    [JsonPropertyName("howHeardAboutUs")] public string? HowHeardAboutUs { set => ReferredBy ??= value; }
    [JsonPropertyName("howDidYouHear")] public string? HowDidYouHear { set => ReferredBy ??= value; }

    /// <summary>The studio location the shopper calls home; defaults to the location of what they book.</summary>
    public int? HomeLocationId { get; set; }
}

public class StudioClassBookingRequest : StudioRegistration
{
    public int ClassId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioRegistration
{
    public int SessionTypeId { get; set; }

    /// <summary>The wanted start: an ISO-8601 date-time with its UTC offset (as returned by the slots endpoint).</summary>
    public DateTimeOffset StartTime { get; set; }

    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class StudioAdminClassBookingRequest : StudioRegistration
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }

    public int ClassId { get; set; }
}
