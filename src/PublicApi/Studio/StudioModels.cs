using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// What the studio asks of every new client. Given with a shopper's first booking only.
/// </summary>
public class StudioClientDetails
{
    /// <summary>The studio location that becomes the client's home location.</summary>
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio; one of the studio's referral sources.</summary>
    public string? ReferredBy { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequest : BaseRequest
{
    public int ClassId { get; set; }
    /// <summary>Required with a shopper's first booking.</summary>
    public StudioClientDetails? Client { get; set; }
}

public class AppointmentBookingRequest : BaseRequest
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset, one of the times the slots list returns.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional: a specific trainer.</summary>
    public long? TrainerId { get; set; }
    /// <summary>Optional: a specific location.</summary>
    public int? LocationId { get; set; }
    /// <summary>Required with a shopper's first booking.</summary>
    public StudioClientDetails? Client { get; set; }
}

public class AdminClassBookingRequest : BaseRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
    /// <summary>Only needed when the shopper has no studio client yet.</summary>
    public StudioClientDetails? Client { get; set; }
}

public record StudioClassItem(
    int ClassId,
    string? Name,
    string? Description,
    string StartTime,
    string EndTime,
    int? LocationId,
    string? LocationName,
    string? Trainer,
    int? SpotsLeft);

public record StudioSlotItem(string StartTime, string EndTime);

public record StudioBookingResult(
    string Kind,
    long BookingId,
    int TargetId,
    string? StartTime,
    string? EndTime,
    string Status);

public record StudioCancelResult(long BookingId, string Status);

public record StudioTrainer(
    long? Id,
    string? FirstName,
    string? LastName,
    string? Name,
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
    string? Bio,
    bool? Active,
    bool? AppointmentInstructor,
    bool? ClassTeacher);
