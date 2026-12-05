using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>What a studio request carries besides its own fields: the caller and the request's cancellation.</summary>
public abstract class StudioRequest : BaseRequest
{
    public string? UserName { get; set; }
    public CancellationToken Cancellation { get; set; }
}

public class ListStudioClassesRequest : StudioRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public class ListStudioClassesResponse : BaseResponse
{
    public ListStudioClassesResponse(Guid correlationId) : base(correlationId) { }
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public List<StudioClassDto> Classes { get; set; } = new();
    /// <summary>True when the studio has more classes in the range than could be read.</summary>
    public bool Truncated { get; set; }
}

public class ListStudioSlotsRequest : StudioRequest
{
    public string? SessionTypeId { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
}

public class ListStudioSlotsResponse : BaseResponse
{
    public ListStudioSlotsResponse(Guid correlationId) : base(correlationId) { }
    public int SessionTypeId { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
}

public class BookStudioClassBody : NewClientDetails
{
    public int? ClassId { get; set; }
}

public class BookStudioClassRequest : StudioRequest
{
    public BookStudioClassBody? Body { get; set; }
}

public class BookStudioAppointmentBody : NewClientDetails
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset, as returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class BookStudioAppointmentRequest : StudioRequest
{
    public BookStudioAppointmentBody? Body { get; set; }
}

public class StudioBookingResponse : BaseResponse
{
    public StudioBookingResponse(Guid correlationId, StudioBookingDto booking) : base(correlationId)
    {
        Booking = booking;
        BookingId = booking.BookingId;
        Kind = booking.Kind;
        ClassId = booking.ClassId;
        SessionTypeId = booking.SessionTypeId;
        Name = booking.Name;
        StartTime = booking.StartTime;
        EndTime = booking.EndTime;
    }

    public long BookingId { get; set; }
    public string Kind { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public string? Name { get; set; }
    public string StartTime { get; set; }
    public string EndTime { get; set; }
    public StudioBookingDto Booking { get; set; }
}

public class CancelStudioBookingRequest : StudioRequest
{
    public string? BookingId { get; set; }
}

public class CancelStudioBookingResponse : BaseResponse
{
    public CancelStudioBookingResponse(Guid correlationId, long bookingId) : base(correlationId)
    {
        BookingId = bookingId;
    }
    public long BookingId { get; set; }
    public bool Cancelled { get; set; } = true;
}

public class ListStudioTrainersRequest : StudioRequest { }

public class ListStudioTrainersResponse : BaseResponse
{
    public ListStudioTrainersResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}

public class AdminBookStudioClassBody : NewClientDetails
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public class AdminBookStudioClassRequest : StudioRequest
{
    public AdminBookStudioClassBody? Body { get; set; }
}
