using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

// ------------------------------------------------------------------ requests / responses

public class ClassBookingRequest : FirstBookingDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : FirstBookingDetails
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    public long StaffId { get; set; }

    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name (their e-mail address) or user id.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public class ListClassesResponse : BaseResponse
{
    public List<StudioClassDto> Classes { get; set; } = [];

    /// <summary>True when the list was cut short; never silently truncated.</summary>
    public bool IsPartial { get; set; }
}

public class ListSlotsResponse : BaseResponse
{
    public List<StudioSlotDto> Slots { get; set; } = [];
}

public class ListTrainersResponse : BaseResponse
{
    public List<StudioTrainerDto> Trainers { get; set; } = [];
    public bool IsPartial { get; set; }
}

public class StudioBookingResponse : BaseResponse
{
    public StudioBookingResponse(StudioBookingDto b)
    {
        Kind = b.Kind;
        BookingId = b.BookingId;
        ClassId = b.ClassId;
        SessionTypeId = b.SessionTypeId;
        LocationId = b.LocationId;
        StaffId = b.StaffId;
        Name = b.Name;
        StartTime = b.StartTime;
        EndTime = b.EndTime;
    }

    public string Kind { get; set; }
    public long BookingId { get; set; }
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
}

public class CancelBookingResponse : BaseResponse
{
    public long BookingId { get; set; }
    public bool Cancelled { get; set; } = true;
}

// ------------------------------------------------------------------ endpoints

/// <summary>Lists the classes shoppers can attend (default: today and the next 7 days).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioReadService studio, CancellationToken ct) =>
            {
                var (classes, partial) = await StudioServiceCollectionExtensions.WithBudgetAsync(ct, t => studio.ListClassesAsync(from, to, t));
                return Results.Ok(new ListClassesResponse { Classes = classes, IsPartial = partial });
            })
            .Produces<ListClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of one type can start on each day of a range.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioReadService studio, CancellationToken ct) =>
            {
                if (sessionTypeId is null || from is null || to is null)
                {
                    throw new StudioException(400, "sessionTypeId, from and to are all required.");
                }

                var slots = await StudioServiceCollectionExtensions.WithBudgetAsync(ct, t => studio.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, t));
                return Results.Ok(new ListSlotsResponse { Slots = slots });
            })
            .Produces<ListSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, ClaimsPrincipal principal, StudioBookingService studio, CancellationToken ct) =>
            {
                var booking = await StudioServiceCollectionExtensions.WithBudgetAsync(ct, async t =>
                {
                    var user = await studio.GetUserAsync(principal.Identity?.Name);
                    return await studio.BookClassAsync(user, request.ClassId, request, t);
                });
                return Results.Ok(new StudioBookingResponse(booking));
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal principal, StudioBookingService studio, CancellationToken ct) =>
            {
                if (request.StartTime is null)
                {
                    throw new StudioException(400, "startTime is required, as an ISO-8601 date-time with its UTC offset.");
                }

                var booking = await StudioServiceCollectionExtensions.WithBudgetAsync(ct, async t =>
                {
                    var user = await studio.GetUserAsync(principal.Identity?.Name);
                    return await studio.BookAppointmentAsync(user, request.SessionTypeId, request.LocationId, request.StaffId, request.StartTime.Value, request, t);
                });
                return Results.Ok(new StudioBookingResponse(booking));
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal principal, StudioBookingService studio, CancellationToken ct) =>
            {
                await StudioServiceCollectionExtensions.WithBudgetAsync(ct, async t =>
                {
                    var user = await studio.GetUserAsync(principal.Identity?.Name);
                    await studio.CancelClassAsync(user, bookingId, t);
                    return true;
                });
                return Results.Ok(new CancelBookingResponse { BookingId = bookingId });
            })
            .Produces<CancelBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal principal, StudioBookingService studio, CancellationToken ct) =>
            {
                await StudioServiceCollectionExtensions.WithBudgetAsync(ct, async t =>
                {
                    var user = await studio.GetUserAsync(principal.Identity?.Name);
                    await studio.CancelAppointmentAsync(user, bookingId, t);
                    return true;
                });
                return Results.Ok(new CancelBookingResponse { BookingId = bookingId });
            })
            .Produces<CancelBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (bool? includeInactive, StudioReadService studio, CancellationToken ct) =>
            {
                var (trainers, partial) = await StudioServiceCollectionExtensions.WithBudgetAsync(ct, t => studio.ListTrainersAsync(includeInactive ?? false, t));
                return Results.Ok(new ListTrainersResponse { Trainers = trainers, IsPartial = partial });
            })
            .Produces<ListTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest request, StudioBookingService studio, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                {
                    throw new StudioException(400, "shopper is required.");
                }

                var booking = await StudioServiceCollectionExtensions.WithBudgetAsync(ct, t => studio.BookClassForShopperAsync(request.Shopper, request.ClassId, t));
                return Results.Ok(new StudioBookingResponse(booking));
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
