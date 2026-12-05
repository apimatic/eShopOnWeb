using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The details the studio asks of every new client. They are only needed with a shopper's first booking.
/// A few alternative property names are accepted for the same value.
/// </summary>
public class ClientDetailsInput
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }

    public string? AddressLine1 { get; set; }
    public string? StreetAddress { get; set; }
    public string? Street { get; set; }
    public string? Address { get; set; }

    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }

    public DateOnly? BirthDate { get; set; }
    public DateOnly? DateOfBirth { get; set; }

    public string? MobilePhone { get; set; }
    public string? MobileNumber { get; set; }
    public string? Phone { get; set; }

    public string? ReferredBy { get; set; }
    public string? ReferralSource { get; set; }
    public string? Referral { get; set; }
    public string? HowDidYouHear { get; set; }

    public string? StreetValue => First(AddressLine1, StreetAddress, Street, Address);
    public DateOnly? BirthDateValue => BirthDate ?? DateOfBirth;
    public string? MobileValue => First(MobilePhone, MobileNumber, Phone);
    public string? ReferralValue => First(ReferredBy, ReferralSource, Referral, HowDidYouHear);

    private static string? First(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return null;
    }

    public bool HasAny => HomeLocationId is not null || StreetValue is not null || !string.IsNullOrWhiteSpace(City)
        || !string.IsNullOrWhiteSpace(State) || !string.IsNullOrWhiteSpace(PostalCode)
        || BirthDateValue is not null || MobileValue is not null || ReferralValue is not null;
}

public class BookClassRequest : ClientDetailsInput
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : ClientDetailsInput
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminBookClassRequest : ClientDetailsInput
{
    /// <summary>The shopper's eShop user name or e-mail address.</summary>
    public string? Shopper { get; set; }
    public string? ShopperUserName { get; set; }
    public string? UserName { get; set; }
    public string? Email { get; set; }
    public int? ClassId { get; set; }

    public string? ShopperValue
    {
        get
        {
            foreach (var v in new[] { Shopper, ShopperUserName, UserName, Email })
                if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            return null;
        }
    }
}

public record StudioClassDto(
    int Id,
    string? Name,
    string? Description,
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int? LocationId,
    string? LocationName,
    string? TrainerName,
    int? SpotsLeft);

public record StudioClassListResult(IReadOnlyList<StudioClassDto> Classes, DateOnly From, DateOnly To, bool IsComplete);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListResult(int SessionTypeId, string? SessionTypeName, IReadOnlyList<StudioSlotDto> Slots, bool IsComplete);

public record StudioBookingDto(
    long BookingId,
    string Kind,
    string Status,
    int? ClassId,
    int? SessionTypeId,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime);

public record StudioBookingResult(StudioBookingDto Booking, bool Created);

public record StudioTrainerDto(
    long Id,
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
    string? Country,
    string? PostalCode,
    string? Bio,
    string? ImageUrl,
    bool Active,
    bool ClassTeacher,
    bool AppointmentInstructor);

public record StudioTrainerListResult(IReadOnlyList<StudioTrainerDto> Trainers, int TotalResults, bool IsComplete);
