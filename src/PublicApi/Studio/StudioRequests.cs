using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// What the studio asks of every new client. Only needed on a shopper's first booking. A few alternative
/// property names are accepted for the same value.
/// </summary>
public class StudioClientDetails
{
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    public int? HomeLocationId { get; set; }

    /// <summary>Optional; the eShop identity carries no name, so a name is derived when these are absent.</summary>
    public string? FirstName { get; set; }
    public string? LastName { get; set; }

    [JsonPropertyName("addressLine1")] public string? AddressLine1Alias { set => StreetAddress ??= value; }
    [JsonPropertyName("address")] public string? AddressAlias { set => StreetAddress ??= value; }
    [JsonPropertyName("zipCode")] public string? ZipAlias { set => PostalCode ??= value; }
    [JsonPropertyName("zip")] public string? Zip2Alias { set => PostalCode ??= value; }
    [JsonPropertyName("birthDate")] public DateOnly? BirthDateAlias { set => DateOfBirth ??= value; }
    [JsonPropertyName("dob")] public DateOnly? DobAlias { set => DateOfBirth ??= value; }
    [JsonPropertyName("mobileNumber")] public string? MobileNumberAlias { set => MobilePhone ??= value; }
    [JsonPropertyName("mobile")] public string? MobileAlias { set => MobilePhone ??= value; }
    [JsonPropertyName("phone")] public string? PhoneAlias { set => MobilePhone ??= value; }
    [JsonPropertyName("referralSource")] public string? ReferralSourceAlias { set => ReferredBy ??= value; }
    [JsonPropertyName("howDidYouHear")] public string? HowDidYouHearAlias { set => ReferredBy ??= value; }
    [JsonPropertyName("howHeard")] public string? HowHeardAlias { set => ReferredBy ??= value; }
    [JsonPropertyName("referral")] public string? ReferralAlias { set => ReferredBy ??= value; }
    [JsonPropertyName("homeLocation")] public int? HomeLocationAlias { set => HomeLocationId ??= value; }

    public bool IsEmpty =>
        StreetAddress is null && City is null && State is null && PostalCode is null && DateOfBirth is null
        && MobilePhone is null && ReferredBy is null && HomeLocationId is null;

    public List<string> Missing()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(StreetAddress)) missing.Add("streetAddress");
        if (string.IsNullOrWhiteSpace(City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(PostalCode)) missing.Add("postalCode");
        if (DateOfBirth is null) missing.Add("dateOfBirth");
        if (string.IsNullOrWhiteSpace(MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(ReferredBy)) missing.Add("referredBy");
        if (HomeLocationId is null) missing.Add("homeLocationId");
        return missing;
    }
}

public class StudioClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }

    [JsonPropertyName("locationId")] public int? LocationAlias { set => HomeLocationId ??= value; }
}

public class StudioAppointmentBookingRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
}

public class StudioAdminClassBookingRequest : StudioClientDetails
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }

    [JsonPropertyName("shopperUserName")] public string? ShopperUserNameAlias { set => Shopper ??= value; }
    [JsonPropertyName("userName")] public string? UserNameAlias { set => Shopper ??= value; }
    [JsonPropertyName("email")] public string? EmailAlias { set => Shopper ??= value; }
    [JsonPropertyName("shopperEmail")] public string? ShopperEmailAlias { set => Shopper ??= value; }
    [JsonPropertyName("locationId")] public int? LocationAlias { set => HomeLocationId ??= value; }
}

public record StudioBookingDto(long BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId,
    long? StaffId, int? LocationId, DateTimeOffset? StartTime, DateTimeOffset? EndTime);
