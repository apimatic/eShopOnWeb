using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What the studio asks of every new client. Given with the first booking.</summary>
public class StudioClientDetails
{
    /// <summary>The studio location that becomes the shopper's home location.</summary>
    public int HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio; one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
}

public class BookClassRequest : BaseRequest
{
    public int ClassId { get; set; }
    /// <summary>Join the waitlist when the class is full and has one.</summary>
    public bool Waitlist { get; set; }
    /// <summary>Required with the shopper's first booking only.</summary>
    public StudioClientDetails? Client { get; set; }
}

public class BookAppointmentRequest : BaseRequest
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    /// <summary>Optional: a particular trainer. Otherwise a free trainer is chosen.</summary>
    public long? StaffId { get; set; }
    /// <summary>Optional: a particular location. Otherwise the location of the free trainer.</summary>
    public int? LocationId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class AdminBookClassRequest : BaseRequest
{
    /// <summary>The eShop user name of the shopper.</summary>
    public string? UserName { get; set; }
    public int ClassId { get; set; }
    public bool Waitlist { get; set; }
    /// <summary>Required only when the shopper is not yet a client of the studio.</summary>
    public StudioClientDetails? Client { get; set; }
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
    public int? MaxCapacity { get; set; }
    public int? TotalBooked { get; set; }
    public bool IsWaitlistAvailable { get; set; }
}

public class ListStudioClassesResponse : BaseResponse
{
    public ListStudioClassesResponse() { }
    public ListStudioClassesResponse(Guid correlationId) : base(correlationId) { }

    public List<StudioClassDto> Classes { get; set; } = new();
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    /// <summary>True when the list was cut short (page cap) and more classes exist.</summary>
    public bool IsTruncated { get; set; }
}

public class StudioSlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class ListStudioSlotsResponse : BaseResponse
{
    public ListStudioSlotsResponse() { }
    public ListStudioSlotsResponse(Guid correlationId) : base(correlationId) { }

    public int SessionTypeId { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
}

public class StudioBookingResponse : BaseResponse
{
    public StudioBookingResponse() { }
    public StudioBookingResponse(Guid correlationId) : base(correlationId) { }

    public long BookingId { get; set; }
    /// <summary>"class" or "appointment".</summary>
    public string Kind { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public bool Waitlisted { get; set; }
    public string Status { get; set; } = "Booked";
}

public class CancelStudioBookingResponse : BaseResponse
{
    public CancelStudioBookingResponse() { }
    public CancelStudioBookingResponse(Guid correlationId) : base(correlationId) { }

    public long BookingId { get; set; }
    public string Status { get; set; } = "Cancelled";
}

/// <summary>Every contact detail of a trainer; for the front desk only.</summary>
public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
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
    public bool? Active { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public bool? ClassTeacher { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
}

public class ListStudioTrainersResponse : BaseResponse
{
    public ListStudioTrainersResponse() { }
    public ListStudioTrainersResponse(Guid correlationId) : base(correlationId) { }

    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool IsTruncated { get; set; }
}
