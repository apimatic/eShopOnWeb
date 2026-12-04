using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class ClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? InstructorName { get; set; }
    public int? MaxCapacity { get; set; }
    public int? SpotsLeft { get; set; }
}

public class ListClassesResponse : BaseResponse
{
    public ListClassesResponse(Guid correlationId) : base(correlationId) { }
    public List<ClassDto> Classes { get; set; } = new();

    /// <summary>False when the list was cut short by the page cap.</summary>
    public bool IsComplete { get; set; } = true;
    public int? TotalAvailable { get; set; }
}

public class SlotDto
{
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class ListSlotsResponse : BaseResponse
{
    public ListSlotsResponse(Guid correlationId) : base(correlationId) { }
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<SlotDto> Slots { get; set; } = new();
}

/// <summary>Details the studio asks of every new client. Needed only with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class BookClassRequest : BaseRequest
{
    public int ClassId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class BookAppointmentRequest : BaseRequest
{
    public int SessionTypeId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public int LocationId { get; set; }
    public long? StaffId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class AdminBookClassRequest : BaseRequest
{
    /// <summary>The shopper's eShop user name (their e-mail address).</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class BookingDto
{
    public string BookingId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
}

public class BookingResponse : BaseResponse
{
    public BookingResponse(Guid correlationId) : base(correlationId) { }
    public BookingDto Booking { get; set; } = new();
}

public class CancelBookingResponse : BaseResponse
{
    public CancelBookingResponse(Guid correlationId) : base(correlationId) { }
    public string BookingId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

public class TrainerDto
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public bool? Active { get; set; }
    public bool? IsAppointmentInstructor { get; set; }
    public bool? IsClassInstructor { get; set; }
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
    public ListTrainersResponse(Guid correlationId) : base(correlationId) { }
    public List<TrainerDto> Trainers { get; set; } = new();
    public bool IsComplete { get; set; } = true;
}
