using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What the studio asks of every new client; required only with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? BirthDate { get; set; }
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
    public int LocationId { get; set; }
    public long? StaffId { get; set; }
    /// <summary>ISO-8601 date-time WITH its UTC offset.</summary>
    public string? StartTime { get; set; }
    public StudioClientDetails? Client { get; set; }
}

public class AdminBookClassRequest : BaseRequest
{
    /// <summary>The shopper's eShop user name (as in their JWT).</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class StudioClassDto
{
    public int ClassId { get; set; }
    public string? Name { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? Trainer { get; set; }
    public int SpotsLeft { get; set; }
}

public class ListClassesResponse : BaseResponse
{
    public ListClassesResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the list may be incomplete (the studio had more than could be read).</summary>
    public bool Truncated { get; set; }
}

public class StudioSlotDto
{
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
}

public class ListSlotsResponse : BaseResponse
{
    public ListSlotsResponse(Guid correlationId) : base(correlationId) { }
    public int SessionTypeId { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool Truncated { get; set; }
}

public class BookingResponse : BaseResponse
{
    public BookingResponse(Guid correlationId) : base(correlationId) { }
    public string BookingId { get; set; } = "";
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
}

public class CancelBookingResponse : BaseResponse
{
    public CancelBookingResponse(Guid correlationId) : base(correlationId) { }
    public string BookingId { get; set; } = "";
    public string Status { get; set; } = "cancelled";
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? MobilePhone { get; set; }
    public string? HomePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public string? ImageUrl { get; set; }
}

public class ListTrainersResponse : BaseResponse
{
    public ListTrainersResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}

/// <summary>Internal result of a booking, before it is shaped for the caller.</summary>
public sealed record BookingResult(string BookingId, int? ClassId, int? SessionTypeId, int? LocationId,
    long? StaffId, DateTimeOffset Start, DateTimeOffset End);

public sealed record ClientRef(string Id);
public sealed record CancelResult(string BookingId);
