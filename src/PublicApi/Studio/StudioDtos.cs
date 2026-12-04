using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client, given with the first booking.</summary>
public class StudioClientDetails
{
    /// <summary>The studio location the shopper joins as home location (required on the first booking).</summary>
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    /// <summary>Only needed when the eShop user name is not an e-mail address.</summary>
    public string? Email { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio: one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>One of the start times returned by the slots endpoint (ISO-8601 with UTC offset).</summary>
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Staff, int? SpotsLeft);

public record StudioSlotDto(int SessionTypeId, DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioBookingDto(string Kind, long BookingId, int? ClassId, int? SessionTypeId, int? LocationId,
    long? StaffId, DateTimeOffset StartTime, DateTimeOffset EndTime, string Status);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName,
    string? Email, string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City,
    string? State, string? PostalCode, string? Country, bool? Active, bool? ClassTeacher, bool? AppointmentInstructor,
    string? Bio, string? ImageUrl);
