using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client; sent with a shopper's first booking.</summary>
public class NewClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }

    public string? StreetAddress { get; set; }
    public string? AddressLine1 { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Zip { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? MobileNumber { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
    public string? HowDidYouHear { get; set; }

    public string? Street => First(StreetAddress, AddressLine1, Address);
    public string? Postal => First(PostalCode, Zip);
    public DateTime? Dob => DateOfBirth ?? BirthDate;
    public string? Mobile => First(MobileNumber, MobilePhone);
    public string? Referral => First(ReferredBy, HowDidYouHear);

    /// <summary>True when the caller sent any new-client detail at all.</summary>
    public bool AnyGiven => HomeLocationId is not null || Street is not null || City is not null || State is not null
        || Postal is not null || Dob is not null || Mobile is not null || Referral is not null;

    private static string? First(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return null;
    }
}

public class ClassBookingRequest : NewClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : NewClientDetails
{
    public int SessionTypeId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record TrainerSummary(long? Id, string? Name, string? Bio, string? ImageUrl);

public record StudioClassDto(int? Id, string? Name, string? Description, string StartTime, string EndTime,
    int? LocationId, string? LocationName, TrainerSummary? Trainer, int? MaxCapacity, int? TotalBooked);

public record StudioClassesResponse(IReadOnlyList<StudioClassDto> Classes, string From, string To, bool IsComplete, int TotalResults);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotsResponse(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioBookingResponse(long BookingId, string Kind, string StartTime, string? EndTime);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? Bio,
    string? ImageUrl, string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City,
    string? State, string? PostalCode, string? Country);

public record StudioTrainersResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete, int TotalResults);
