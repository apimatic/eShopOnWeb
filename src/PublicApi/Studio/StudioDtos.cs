using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioClassDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    /// <summary>ISO-8601 with the studio's UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public int? LocationId { get; set; }
    public string? LocationName { get; set; }
    public string? TrainerName { get; set; }
}

public class ListStudioClassesResponse : BaseResponse
{
    public ListStudioClassesResponse(Guid correlationId) : base(correlationId) { }
    public ListStudioClassesResponse() { }

    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the walk over the studio's pages was cut short; the list is then not complete.</summary>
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
    public ListSessionSlotsResponse() { }

    public int SessionTypeId { get; set; }
    public List<SessionSlotDto> Slots { get; set; } = new();
}

/// <summary>What the studio asks of every new client; only needed with a shopper's first booking.</summary>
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
    public string? HowHeard { get; set; }
}

public class BookClassRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class BookAppointmentRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class StudioBookingResponse : BaseResponse
{
    public StudioBookingResponse(Guid correlationId) : base(correlationId) { }
    public StudioBookingResponse() { }

    public long BookingId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public DateTimeOffset? EndTime { get; set; }
}

public class CancelStudioBookingResponse : BaseResponse
{
    public CancelStudioBookingResponse(Guid correlationId) : base(correlationId) { }
    public CancelStudioBookingResponse() { }

    public long BookingId { get; set; }
    public string Status { get; set; } = string.Empty;
}

public class StudioTrainerDto
{
    public long? Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? DisplayName { get; set; }
    public string? Bio { get; set; }
    public string? ImageUrl { get; set; }
    public bool? Active { get; set; }
    public bool? ClassTeacher { get; set; }
    public bool? AppointmentInstructor { get; set; }
    public string? Email { get; set; }
    public string? HomePhone { get; set; }
    public string? MobilePhone { get; set; }
    public string? WorkPhone { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
}

public class ListStudioTrainersResponse : BaseResponse
{
    public ListStudioTrainersResponse(Guid correlationId) : base(correlationId) { }
    public ListStudioTrainersResponse() { }

    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}
