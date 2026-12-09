using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

// ----------------------------------------------------------------------------- requests

/// <summary>
/// The details the studio asks of every new client. They are required with a shopper's first booking only;
/// once the shopper is a studio client they are ignored.
/// </summary>
public class NewClientDetails
{
    /// <summary>The studio location the shopper chooses as their home location.</summary>
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }

    // Alternative spellings of the same fields.
    public string? StreetAddress { get; set; }
    public string? Address { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobileNumber { get; set; }
    public string? Phone { get; set; }
    public string? HowHeard { get; set; }
    public string? PostCode { get; set; }
    public string? ZipCode { get; set; }
    public int? LocationId { get; set; }

    [JsonIgnore] public int? HomeLocation => HomeLocationId ?? LocationId;
    [JsonIgnore] public string? Street => Clean(AddressLine1) ?? Clean(StreetAddress) ?? Clean(Address);
    [JsonIgnore] public string? Postal => Clean(PostalCode) ?? Clean(PostCode) ?? Clean(ZipCode);
    [JsonIgnore] public DateOnly? Birth => BirthDate ?? DateOfBirth;
    [JsonIgnore] public string? Mobile => Clean(MobilePhone) ?? Clean(MobileNumber) ?? Clean(Phone);
    [JsonIgnore] public string? Referral => Clean(ReferredBy) ?? Clean(HowHeard);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public class BookClassRequest : NewClientDetails
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : NewClientDetails
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional: ask for one trainer. Without it any trainer who is free is booked.</summary>
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public string? UserName { get; set; }
    public string? Email { get; set; }
    public int? ClassId { get; set; }
}

// ----------------------------------------------------------------------------- responses

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public long? InstructorId { get; set; }
    public string? InstructorName { get; set; }
    public int? SpotsLeft { get; set; }
    public bool IsFull { get; set; }
    public bool IsWaitlistAvailable { get; set; }
}

public class ListClassesResponse : BaseResponse
{
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>False when the number of classes was cut short by the page cap.</summary>
    public bool IsComplete { get; set; } = true;
    public int? TotalResults { get; set; }
}

public class StudioSlotDto
{
    public int SessionTypeId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class ListSlotsResponse : BaseResponse
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
}

public class BookingResponse : BaseResponse
{
    public long BookingId { get; set; }
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioTrainerDto
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public bool Active { get; set; }
    public bool ClassTeacher { get; set; }
    public bool AppointmentInstructor { get; set; }
    public string? Email { get; set; }
    public string? HomePhone { get; set; }
    public string? MobilePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
}

public class ListTrainersResponse : BaseResponse
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    /// <summary>False when the number of trainers was cut short by the page cap.</summary>
    public bool IsComplete { get; set; } = true;
    public int? TotalResults { get; set; }
}
