using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record ClassDto(
    int Id, string? Name, string? Description, string StartTime, string EndTime,
    int? LocationId, string? LocationName, string? Trainer, int? Capacity, int? Booked);

public record ClassListResponse(IReadOnlyList<ClassDto> Classes, int TotalResults, bool IsPartial);

public record SlotDto(int SessionTypeId, string StartTime, string EndTime);

public record SlotListResponse(int SessionTypeId, IReadOnlyList<SlotDto> Slots, bool IsPartial);

public record BookingDto(
    long BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId, long? StaffId,
    string StartTime, string EndTime);

public record CancelledBookingDto(long BookingId, string Kind, string Status);

public record TrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, bool? Active, string? Email,
    string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? AppointmentInstructor, bool? ClassTeacher);

public record TrainerListResponse(IReadOnlyList<TrainerDto> Trainers, int TotalResults, bool IsPartial);

/// <summary>What a shopper gives with the first booking so the studio can create the client.</summary>
public class FirstBookingDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }

    // Accepted spellings of the same details.
    public int? LocationId { get; set; }
    public string? Address { get; set; }
    public string? AddressLine1 { get; set; }
    public string? Zip { get; set; }
    public string? ZipCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobileNumber { get; set; }
    public string? Phone { get; set; }
    public string? ReferredBy { get; set; }
    public string? HowDidYouHear { get; set; }
    public string? HeardAboutUs { get; set; }

    [JsonIgnore] public int? Location => HomeLocationId ?? LocationId;
    [JsonIgnore] public string? Street => First(StreetAddress, Address, AddressLine1);
    [JsonIgnore] public string? Postal => First(PostalCode, Zip, ZipCode);
    [JsonIgnore] public string? Birth => First(DateOfBirth, BirthDate);
    [JsonIgnore] public string? Mobile => First(MobilePhone, MobileNumber, Phone);
    [JsonIgnore] public string? Referral => First(ReferralSource, ReferredBy, HowDidYouHear, HeardAboutUs);

    public bool AnyProvided => Location is not null || Street is not null || City is not null || State is not null
        || Postal is not null || Birth is not null || Mobile is not null || Referral is not null;

    public DateTime? ParseBirthDate()
        => DateTimeOffset.TryParse(Birth, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.Date : null;

    /// <summary>Names of the details that are missing or unusable.</summary>
    public List<string> Missing()
    {
        var missing = new List<string>();
        if (Location is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(Street)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(Postal)) missing.Add("postalCode");
        if (ParseBirthDate() is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(Mobile)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(Referral)) missing.Add("referralSource");
        return missing;
    }

    private static string? First(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v!.Trim();
        return null;
    }
}
