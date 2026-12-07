using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The details the studio asks of every new client, given with a shopper's first booking. A few members accept
/// alternative spellings so the mobile app can use its own wording.
/// </summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public int? LocationId { get; set; }

    public string? AddressLine1 { get; set; }
    public string? StreetAddress { get; set; }
    public string? Street { get; set; }
    public string? Address { get; set; }

    public string? City { get; set; }
    public string? State { get; set; }

    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }

    public string? BirthDate { get; set; }
    public string? DateOfBirth { get; set; }

    public string? MobilePhone { get; set; }
    public string? MobileNumber { get; set; }
    public string? Mobile { get; set; }
    public string? Phone { get; set; }

    public string? ReferredBy { get; set; }
    public string? ReferralSource { get; set; }
    public string? HowDidYouHear { get; set; }

    [JsonIgnore] public int? ResolvedHomeLocation => HomeLocationId ?? LocationId;
    [JsonIgnore] public string? ResolvedStreet => First(AddressLine1, StreetAddress, Street, Address);
    [JsonIgnore] public string? ResolvedPostalCode => First(PostalCode, ZipCode, Zip);
    [JsonIgnore] public string? ResolvedBirthDate => First(BirthDate, DateOfBirth);
    [JsonIgnore] public string? ResolvedMobile => First(MobilePhone, MobileNumber, Mobile, Phone);
    [JsonIgnore] public string? ResolvedReferral => First(ReferredBy, ReferralSource, HowDidYouHear);

    private static string? First(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return null;
    }

    /// <summary>Parses the date of birth (a date, or a date-time whose own date is meant).</summary>
    public bool TryGetBirthDate(out DateOnly date)
    {
        date = default;
        var s = ResolvedBirthDate;
        if (s == null) return false;
        if (DateOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return true;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            date = DateOnly.FromDateTime(dto.DateTime);
            return true;
        }
        return false;
    }
}

public class ClassBookingRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>The session's start, an ISO-8601 date-time with its UTC offset.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper: their eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(
    int Id,
    string? Name,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? Trainer,
    int? Capacity,
    int? SpotsLeft);

public record StudioListResponse<T>(IReadOnlyList<T> Items, bool IsComplete);

public record StudioSlotDto(int SessionTypeId, DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioBookingDto(
    string Type,
    long BookingId,
    int? ClassId,
    int? SessionTypeId,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime);

public record StudioCancelDto(string Type, long BookingId, string Status);

public record StudioTrainerDto(
    long? Id,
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
    string? Country,
    bool? Active,
    bool? ClassTeacher,
    bool? AppointmentInstructor,
    string? Bio,
    string? ImageUrl);
