using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; only read on a shopper's first booking.</summary>
public class RegistrationInput
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? Referral { get; set; }
}

public class ClassBookingInput : RegistrationInput
{
    public int? ClassId { get; set; }
    public bool? Waitlist { get; set; }
}

public class AdminClassBookingInput : ClassBookingInput
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
}

public class AppointmentBookingInput : RegistrationInput
{
    public int? SessionTypeId { get; set; }

    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public string? StartTime { get; set; }

    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
}

public record ClassItem(
    int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName, string? Trainer,
    bool IsFull, bool WaitlistAvailable);

public record ClassListResult(string From, string To, IReadOnlyList<ClassItem> Items, bool Truncated, string? TruncatedReason);

public record SlotItem(string StartTime, string EndTime);

public record SlotListResult(int SessionTypeId, string? SessionTypeName, int DurationMinutes, string From, string To,
    IReadOnlyList<SlotItem> Items, bool Truncated, string? TruncatedReason);

public record BookingResult(
    Guid BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId, string? StartTime, string? EndTime,
    int? LocationId, long? StaffId);

public record TrainerItem(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? HomePhone, string? WorkPhone,
    string? MobilePhone, string? Address, string? City, string? State, string? PostalCode, string? Country, string? Bio,
    string? ImageUrl, bool? Active, bool? AppointmentInstructor, bool? ClassTeacher);

public record TrainerListResult(IReadOnlyList<TrainerItem> Items, bool Truncated, string? TruncatedReason);
