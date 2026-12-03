using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ListClassesRequest : BaseRequest
{
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
}

public class ListClassesResponse : BaseResponse
{
    public ListClassesResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioClassDto> Classes { get; set; } = new();
    public int TotalResults { get; set; }
    /// <summary>True when the studio has more classes in the range than were returned.</summary>
    public bool Truncated { get; set; }
}

public class ListSlotsRequest : BaseRequest
{
    public int? SessionTypeId { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
}

public class ListSlotsResponse : BaseResponse
{
    public ListSlotsResponse(Guid correlationId) : base(correlationId) { }
    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
}

/// <summary>Body of POST /api/studio/class-bookings. The client details are needed on a shopper's first booking only.</summary>
public class BookClassRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

/// <summary>Body of POST /api/studio/appointment-bookings.</summary>
public class BookAppointmentRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>One of the times from /api/studio/slots (ISO-8601 with its UTC offset).</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional: a particular trainer.</summary>
    public long? StaffId { get; set; }
}

public class BookingResponse : BaseResponse
{
    public BookingResponse(Guid correlationId) : base(correlationId) { }
    public StudioBookingDto? Booking { get; set; }
    /// <summary>True when the first copy of this request is still being carried out; repeat the request shortly.</summary>
    public bool Pending { get; set; }
}

public class CancelBookingResponse : BaseResponse
{
    public CancelBookingResponse(Guid correlationId) : base(correlationId) { }
    public StudioCancelDto? Cancellation { get; set; }
    public bool Pending { get; set; }
}

public class ListTrainersResponse : BaseResponse
{
    public ListTrainersResponse(Guid correlationId) : base(correlationId) { }
    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public int TotalResults { get; set; }
    public bool Truncated { get; set; }
}

/// <summary>Body of POST /api/studio/admin/class-bookings.</summary>
public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

/// <summary>A shopper's booking request with the identity taken from the JWT.</summary>
public class ShopperRequest<TBody> : BaseRequest
{
    public ShopperRequest(string username, TBody body)
    {
        Username = username;
        Body = body;
    }

    public string Username { get; }
    public TBody Body { get; }
}

public class CancelBookingRequest : BaseRequest
{
    public CancelBookingRequest(string username, long bookingId)
    {
        Username = username;
        BookingId = bookingId;
    }

    public string Username { get; }
    public long BookingId { get; }
}
