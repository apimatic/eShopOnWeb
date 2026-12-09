using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The details the studio asks of every new client; required only with a shopper's first booking.
/// </summary>
public class StudioOnboarding
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Address { get; set; }
    /// <summary>Alias of Address.</summary>
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }
}

public class ClassBookingRequest : StudioOnboarding
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioOnboarding
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset.</summary>
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminClassBookingRequest : StudioOnboarding
{
    /// <summary>The eShop user name (e-mail) of the shopper.</summary>
    public string? Shopper { get; set; }
    public string? ShopperUserName { get; set; }
    public int? ClassId { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Trainer { get; set; }
    public int? SpotsLeft { get; set; }
}

public class ClassListResponse
{
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the studio has more classes than could be read; the list is then partial.</summary>
    public bool Truncated { get; set; }
}

public class SlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class SlotListResponse
{
    public int SessionTypeId { get; set; }
    public List<SlotDto> Slots { get; set; } = new();
}

public class BookingResponse
{
    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
}

public class TrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? HomePhone { get; set; }
    public string? MobilePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? EmployeeId { get; set; }
    public bool? Active { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public bool? ClassTeacher { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
}

public class TrainerListResponse
{
    public List<TrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}
