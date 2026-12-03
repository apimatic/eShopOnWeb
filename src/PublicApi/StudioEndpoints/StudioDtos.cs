using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    /// <summary>ISO-8601 with the studio's UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? TrainerName { get; set; }
    public int SpotsLeft { get; set; }
}

public class StudioClassListResponse
{
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the studio held more classes than could be read; narrow the range.</summary>
    public bool Truncated { get; set; }
}

public class StudioSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioSlotListResponse
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? MobilePhone { get; set; }
    public string? HomePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
}

public class StudioTrainerListResponse
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}

/// <summary>Details the studio asks of every new client; only needed with a shopper's first booking.</summary>
public class StudioClientRegistration
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }

    // Accepted spellings of the same details.
    public int? LocationId { get; set; }
    public int? HomeLocation { get; set; }
    public string? StreetAddress { get; set; }
    public string? Address { get; set; }
    public string? Street { get; set; }
    public string? Zip { get; set; }
    public string? ZipCode { get; set; }
    public string? PostCode { get; set; }
    public string? DateOfBirth { get; set; }
    public string? Birthday { get; set; }
    public string? Phone { get; set; }
    public string? PhoneNumber { get; set; }
    public string? Mobile { get; set; }
    public string? HowDidYouHear { get; set; }
    public string? HowHeard { get; set; }
    public string? ReferralSource { get; set; }
    public string? ReferralType { get; set; }
    public string? Referral { get; set; }

    [JsonIgnore]
    public int? ResolvedHomeLocationId => HomeLocationId ?? LocationId ?? HomeLocation;
    [JsonIgnore]
    public string? ResolvedAddress => First(AddressLine1, StreetAddress, Address, Street);
    [JsonIgnore]
    public string? ResolvedPostalCode => First(PostalCode, ZipCode, Zip, PostCode);
    [JsonIgnore]
    public string? ResolvedBirthDate => First(BirthDate, DateOfBirth, Birthday);
    [JsonIgnore]
    public string? ResolvedPhone => First(MobilePhone, Phone, PhoneNumber, Mobile);
    [JsonIgnore]
    public string? ResolvedReferral => First(ReferredBy, HowDidYouHear, HowHeard, ReferralSource, ReferralType, Referral);

    private static string? First(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return null;
    }
}

public class StudioClassBookingRequest : StudioClientRegistration
{
    public int ClassId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioClientRegistration
{
    public int SessionTypeId { get; set; }
    /// <summary>A start time from the session-time list (ISO-8601, offset recommended).</summary>
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class StudioAdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public string? ShopperUserName { get; set; }
    public string? UserName { get; set; }
    public string? Email { get; set; }
    public int ClassId { get; set; }

    [JsonIgnore]
    public string? ResolvedShopper =>
        new[] { Shopper, ShopperUserName, UserName, Email }.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim();
}

public class StudioBookingDto
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = "booked";
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
    public string? ClientId { get; set; }
    /// <summary>False when this answers a repeat of a request that was already carried out.</summary>
    public bool AlreadyBooked { get; set; }
}

public class StudioCancelDto
{
    public long BookingId { get; set; }
    public string Status { get; set; } = "cancelled";
}
