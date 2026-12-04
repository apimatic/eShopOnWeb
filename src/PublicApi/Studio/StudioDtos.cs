using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

// ---- requests ---------------------------------------------------------------------------------

/// <summary>The details the studio asks of every new client, given with a shopper's first booking.</summary>
public class NewClientDetails
{
    /// <summary>The home location the shopper chooses (a studio location id).</summary>
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How they heard of the studio: one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }

    // Alternative spellings of the same details.
    [JsonPropertyName("addressLine1")] public string? AddressLine1 { set => StreetAddress ??= value; }
    [JsonPropertyName("address")] public string? Address { set => StreetAddress ??= value; }
    [JsonPropertyName("birthDate")] public string? BirthDate { set => DateOfBirth ??= value; }
    [JsonPropertyName("mobileNumber")] public string? MobileNumber { set => MobilePhone ??= value; }
    [JsonPropertyName("referralSource")] public string? ReferralSource { set => ReferredBy ??= value; }
}

public class ClassBookingRequest : NewClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : NewClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>The location of the appointment.</summary>
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time; with an offset it is an instant, without one it is studio-local time.</summary>
    public string? StartTime { get; set; }
}

public class AdminClassBookingRequest : NewClientDetails
{
    /// <summary>The shopper's eShop user name (or e-mail address).</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

// ---- responses --------------------------------------------------------------------------------

public record ClassDto(int Id, string? Name, int? LocationId, string? LocationName, string? Trainer,
    DateTimeOffset StartTime, DateTimeOffset EndTime, int? SpotsLeft);

public record ClassListResponse(string From, string To, bool Complete, int TotalResults, List<ClassDto> Classes);

public record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record SlotListResponse(int SessionTypeId, string? SessionTypeName, string From, string To, bool Complete,
    int TotalResults, List<SlotDto> Slots);

public record ClassBookingResult(long BookingId, int ClassId, string? ClassName, DateTimeOffset StartTime,
    DateTimeOffset EndTime, string ClientId);

public record AppointmentBookingResult(long BookingId, int SessionTypeId, string? SessionTypeName, int LocationId,
    long StaffId, DateTimeOffset StartTime, DateTimeOffset EndTime, string ClientId);

public record CancelResult(long BookingId, bool Cancelled);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, bool? Active, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, bool? AppointmentInstructor, bool? ClassTeacher);

public record TrainerListResponse(bool Complete, int TotalResults, List<TrainerDto> Trainers);

/// <summary>What the claim on a shopper's studio client records.</summary>
public record ClientRecord(string ClientId);
