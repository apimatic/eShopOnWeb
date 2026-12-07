using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public sealed class StudioClassesResponse : BaseResponse
{
    public StudioClassesResponse(Guid correlationId) : base(correlationId) { }
    public StudioClassesResponse() { }

    public List<StudioClassDto> Classes { get; set; } = new();
    public bool Truncated { get; set; }
}

public sealed class StudioSlotsResponse : BaseResponse
{
    public StudioSlotsResponse(Guid correlationId) : base(correlationId) { }
    public StudioSlotsResponse() { }

    public int SessionTypeId { get; set; }
    public string? SessionTypeName { get; set; }
    public List<StudioSlotDto> Slots { get; set; } = new();
    public bool Truncated { get; set; }
}

public sealed class StudioTrainersResponse : BaseResponse
{
    public StudioTrainersResponse(Guid correlationId) : base(correlationId) { }
    public StudioTrainersResponse() { }

    public List<StudioTrainerDto> Trainers { get; set; } = new();
    public bool Truncated { get; set; }
}

public sealed class StudioBookingResponse : BaseResponse
{
    public StudioBookingResponse(Guid correlationId) : base(correlationId) { }
    public StudioBookingResponse() { }

    public string BookingId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public string Status { get; set; } = string.Empty;

    public static StudioBookingResponse From(Guid correlationId, StudioBooking booking)
        => new(correlationId)
        {
            BookingId = booking.BookingId,
            Kind = booking.Kind,
            ClientId = booking.ClientId,
            ClassId = booking.ClassId,
            SessionTypeId = booking.SessionTypeId,
            StaffId = booking.StaffId,
            LocationId = booking.LocationId,
            VisitId = booking.VisitId,
            AppointmentId = booking.AppointmentId,
            StartTime = booking.StartTime,
            EndTime = booking.EndTime,
            Status = booking.Status
        };
}
