using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The details the studio asks of every new client, given with a shopper's first booking.</summary>
public class StudioProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? Referral { get; set; }
    public string? ReferredBy { get; set; }

    [JsonIgnore] public string? Street => Pick(StreetAddress, AddressLine1);
    [JsonIgnore] public DateOnly? Birth => DateOfBirth ?? BirthDate;
    [JsonIgnore] public string? ReferralSource => Pick(Referral, ReferredBy);

    private static string? Pick(string? a, string? b) => string.IsNullOrWhiteSpace(a) ? b : a;

    /// <summary>True when the caller sent any of the new-client details.</summary>
    [JsonIgnore]
    public bool Any => HomeLocationId is not null || !string.IsNullOrWhiteSpace(FirstName) ||
        !string.IsNullOrWhiteSpace(LastName) || !string.IsNullOrWhiteSpace(Street) ||
        !string.IsNullOrWhiteSpace(City) || !string.IsNullOrWhiteSpace(State) ||
        !string.IsNullOrWhiteSpace(PostalCode) || Birth is not null ||
        !string.IsNullOrWhiteSpace(MobilePhone) || !string.IsNullOrWhiteSpace(ReferralSource);

    public List<string> Missing()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(FirstName)) missing.Add("firstName");
        if (string.IsNullOrWhiteSpace(LastName)) missing.Add("lastName");
        if (HomeLocationId is null) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(Street)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(PostalCode)) missing.Add("postalCode");
        if (Birth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(ReferralSource)) missing.Add("referral");
        return missing;
    }
}

public class ClassBookingRequest : StudioProfile
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioProfile
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminClassBookingRequest : StudioProfile
{
    public string? ShopperUserName { get; set; }
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioClassDto(
    int Id, string? Name, string? Description, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Trainer);

public record StudioClassListResponse(string CorrelationId, IReadOnlyList<StudioClassDto> Classes, int Count, bool IsTruncated);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResponse(string CorrelationId, int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, int Count);

public record StudioBookingDto(
    string Kind, long BookingId, int? ClassId, int? SessionTypeId, DateTimeOffset StartTime, DateTimeOffset EndTime,
    bool AlreadyBooked);

public record StudioCancelDto(string Kind, long BookingId, bool Cancelled, bool LateCancelled);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, bool? Active, bool? ClassTeacher,
    bool? AppointmentInstructor, string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country);

public record StudioTrainerListResponse(string CorrelationId, IReadOnlyList<StudioTrainerDto> Trainers, int Count, bool IsTruncated);
