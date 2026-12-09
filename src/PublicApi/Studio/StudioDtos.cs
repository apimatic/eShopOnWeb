using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// What the studio asks of every new client. Only needed with a shopper's first booking.
/// </summary>
public class FirstBookingDetails : BaseRequest
{
    /// <summary>Studio location (see the studio's locations) the shopper chooses as home.</summary>
    public int? HomeLocationId { get; set; }
    public string? StreetAddress { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio (one of the studio's referral types).</summary>
    public string? ReferredBy { get; set; }
    /// <summary>Optional: taken from the eShop identity when omitted.</summary>
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequest : FirstBookingDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : FirstBookingDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset, one of the times listed by the session times endpoint.</summary>
    public DateTimeOffset StartTime { get; set; }
    /// <summary>Optional trainer; otherwise any trainer free at that time.</summary>
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest : FirstBookingDetails
{
    /// <summary>The eShop user name of the shopper.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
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
    public string? Trainer { get; set; }
    public int? Capacity { get; set; }
    public int? SpacesLeft { get; set; }
    public bool IsFull { get; set; }
}

public class ListStudioClassesResponse : BaseResponse
{
    public ListStudioClassesResponse(Guid correlationId) : base(correlationId) { }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the studio had more classes than this app reads in one request.</summary>
    public bool Truncated { get; set; }
}

public class SessionSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class ListSessionSlotsResponse : BaseResponse
{
    public ListSessionSlotsResponse(Guid correlationId) : base(correlationId) { }
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<SessionSlotDto> Slots { get; set; } = new();
}

public class StudioBookingResponse : BaseResponse
{
    public StudioBookingResponse(Guid correlationId) : base(correlationId) { }
    public string BookingId { get; set; } = string.Empty;
    /// <summary>"booked" or "cancelled".</summary>
    public string Status { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class TrainerDto
{
    public long Id { get; set; }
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
    public bool Active { get; set; }
}

public class ListTrainersResponse : BaseResponse
{
    public ListTrainersResponse(Guid correlationId) : base(correlationId) { }
    public List<TrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}
