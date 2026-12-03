using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client. Only needed with a shopper's first booking.</summary>
public class StudioProfileInput
{
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>A date (yyyy-MM-dd).</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio (one of the studio's referral types).</summary>
    public string? ReferralType { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class BookClassRequest : StudioProfileInput
{
    public int? ClassId { get; set; }
}

public class BookAppointmentRequest : StudioProfileInput
{
    public int? SessionTypeId { get; set; }
    /// <summary>Any ISO-8601 date-time with an offset; it is the time the session starts.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? TrainerName { get; set; }
    public int? SpotsLeft { get; set; }
}

public class StudioClassListResponse
{
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the studio has more classes in the range than could be read.</summary>
    public bool Truncated { get; set; }
}

public class StudioSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class StudioSlotListResponse
{
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
}

public class StudioBookingResponse
{
    public long BookingId { get; set; }
    /// <summary>"class" or "appointment".</summary>
    public string Type { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
}

public class StudioTrainerDto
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
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
    public bool? IsMale { get; set; }
    public bool? Active { get; set; }
}

public class StudioTrainerListResponse
{
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
    /// <summary>False when the studio system withheld contact details from the app's staff login.</summary>
    public bool ContactDetailsComplete { get; set; } = true;
}
