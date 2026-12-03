using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A class a shopper can attend. Times carry the studio's UTC offset.</summary>
public record StudioClassDto(
    int Id,
    string? Name,
    int? LocationId,
    string? LocationName,
    string? Trainer,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? SpotsLeft);

/// <summary>A time a one-to-one session can start.</summary>
public record StudioSlotDto(int SessionTypeId, DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioBookingDto(
    string Kind,
    long BookingId,
    int? ClassId,
    int? SessionTypeId,
    int? LocationId,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime);

public record StudioTrainerDto(
    long? Id,
    string? Name,
    string? FirstName,
    string? LastName,
    string? DisplayName,
    string? Email,
    string? MobilePhone,
    string? HomePhone,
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

/// <summary>What the studio asks of every new client; given with the first booking.</summary>
public class StudioProfile
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class BookClassBody : StudioProfile
{
    public int? ClassId { get; set; }
}

public class BookAppointmentBody : StudioProfile
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional: a location to prefer; the trainer is always chosen by the studio.</summary>
    public int? LocationId { get; set; }
}

public class AdminBookClassBody : StudioProfile
{
    /// <summary>The shopper's eShop user name (or e-mail).</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioErrorDto(int StatusCode, string Reason, string Message);
