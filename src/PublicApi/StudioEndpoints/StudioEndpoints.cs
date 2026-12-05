using System.Collections.Generic;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Lists the studio's classes a shopper can attend, for a range of days (default: today and the next 7 days).</summary>
public class ListStudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService studio, HttpContext http) =>
            {
                using var cts = StudioEndpointSupport.Bounded(http.RequestAborted);
                return Results.Ok(await studio.ListClassesAsync(from, to, cts.Token));
            })
            .Produces<List<StudioClassDto>>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Lists the times a one-to-one session of a type can start on each day between two dates, whether or not
/// a trainer is free then (the studio's start-time increments); each with startTime and endTime.
/// </summary>
public class ListStudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int sessionTypeId, string? from, string? to, StudioService studio, HttpContext http) =>
            {
                using var cts = StudioEndpointSupport.Bounded(http.RequestAborted);
                return Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, cts.Token));
            })
            .Produces<List<StudioSlotDto>>()
            .WithTags("StudioEndpoints");
    }
}

public class BookStudioClassRequest
{
    public int ClassId { get; set; }
    /// <summary>Required with the shopper's first booking only.</summary>
    public StudioClientDetails? ClientDetails { get; set; }
}

/// <summary>Books the signed-in shopper into a class. Repeating the request answers success with the same booking.</summary>
public class BookStudioClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookStudioClassRequest request, StudioService studio, ClaimsPrincipal user, HttpContext http) =>
            {
                using var cts = StudioEndpointSupport.Bounded(http.RequestAborted);
                var (result, created) = await studio.BookClassAsync(StudioEndpointSupport.UserName(user), request.ClassId, request.ClientDetails, cts.Token);
                return created ? Results.Created($"api/studio/class-bookings/{result.BookingId}", result) : Results.Ok(result);
            })
            .Produces<StudioBookingResult>()
            .WithTags("StudioEndpoints");
    }
}

public class BookStudioAppointmentRequest
{
    public int SessionTypeId { get; set; }
    public long StaffId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with a UTC offset.</summary>
    public string? StartTime { get; set; }
    /// <summary>Required with the shopper's first booking only.</summary>
    public StudioClientDetails? ClientDetails { get; set; }
}

/// <summary>Books the signed-in shopper into a one-to-one session. Repeating the request answers success with the same booking.</summary>
public class BookStudioAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookStudioAppointmentRequest request, StudioService studio, ClaimsPrincipal user, HttpContext http) =>
            {
                using var cts = StudioEndpointSupport.Bounded(http.RequestAborted);
                var (result, created) = await studio.BookAppointmentAsync(StudioEndpointSupport.UserName(user), request.SessionTypeId,
                    request.StaffId, request.LocationId, request.StartTime, request.ClientDetails, cts.Token);
                return created ? Results.Created($"api/studio/appointment-bookings/{result.BookingId}", result) : Results.Ok(result);
            })
            .Produces<StudioBookingResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking. Cancelling twice answers success.</summary>
public class CancelStudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, StudioService studio, ClaimsPrincipal user, HttpContext http) =>
            {
                using var cts = StudioEndpointSupport.Bounded(http.RequestAborted);
                return Results.Ok(await studio.CancelAsync(StudioEndpointSupport.UserName(user), StudioBooking.KindClass, bookingId, cts.Token));
            })
            .Produces<StudioBookingResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking. Cancelling twice answers success.</summary>
public class CancelStudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, StudioService studio, ClaimsPrincipal user, HttpContext http) =>
            {
                using var cts = StudioEndpointSupport.Bounded(http.RequestAborted);
                return Results.Ok(await studio.CancelAsync(StudioEndpointSupport.UserName(user), StudioBooking.KindAppointment, bookingId, cts.Token));
            })
            .Produces<StudioBookingResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk view of every trainer with all their contact details.</summary>
public class ListStudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (bool? includeInactive, StudioService studio, HttpContext http) =>
            {
                using var cts = StudioEndpointSupport.Bounded(http.RequestAborted);
                return Results.Ok(await studio.ListTrainersAsync(includeInactive ?? false, cts.Token));
            })
            .Produces<StudioTrainersResult>()
            .WithTags("StudioEndpoints");
    }
}

public class AdminBookStudioClassRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class AdminBookStudioClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookStudioClassRequest request, StudioService studio, HttpContext http) =>
            {
                using var cts = StudioEndpointSupport.Bounded(http.RequestAborted);
                var (result, created) = await studio.BookClassForShopperAsync(request.Shopper ?? string.Empty, request.ClassId, cts.Token);
                return created ? Results.Created($"api/studio/class-bookings/{result.BookingId}", result) : Results.Ok(result);
            })
            .Produces<StudioBookingResult>()
            .WithTags("StudioEndpoints");
    }
}
