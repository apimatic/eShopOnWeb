using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What the studio asks of every new client. Only read on a shopper's first booking.</summary>
public class ClientProfile
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public int? HomeLocationId { get; set; }

    public string? StreetAddress { get; set; }
    public string? AddressLine1 { get => StreetAddress; set => StreetAddress ??= value; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }

    public DateOnly? DateOfBirth { get; set; }
    public DateOnly? BirthDate { get => DateOfBirth; set => DateOfBirth ??= value; }

    public string? MobilePhone { get; set; }
    public string? MobileNumber { get => MobilePhone; set => MobilePhone ??= value; }

    public string? ReferralSource { get; set; }
    public string? ReferredBy { get => ReferralSource; set => ReferralSource ??= value; }
}

public class BookClassRequest : ClientProfile
{
    public int ClassId { get; set; }
}

public class BookAppointmentRequest : ClientProfile
{
    public int SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest : ClientProfile
{
    /// <summary>The shopper's eShop username.</summary>
    public string? Username { get; set; }
    public string? Shopper { get => Username; set => Username ??= value; }
    public int ClassId { get; set; }
}

public record ClassDto(int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName,
    string? Trainer, int? SpotsLeft);

public record ClassListDto(string From, string To, IReadOnlyList<ClassDto> Classes, bool IsComplete, int TotalResults);

public record SlotDto(string StartTime, string EndTime);

public record SlotListDto(int SessionTypeId, string? SessionTypeName, IReadOnlyList<SlotDto> Slots);

public record ClassBookingDto(string BookingId, int ClassId, string? Name, string StartTime, string EndTime, string ClientId);

public record AppointmentBookingDto(string BookingId, int SessionTypeId, string StartTime, string EndTime,
    int? LocationId, long? StaffId, string ClientId);

public record CancelDto(string BookingId, string Status);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active, bool? ClassTeacher,
    bool? AppointmentInstructor);

public record TrainerListDto(IReadOnlyList<TrainerDto> Trainers, bool IsComplete, int TotalResults);

public record ErrorDto(int StatusCode, string Message);
