using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ClassBookingRequest : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }
    /// <summary>ISO-8601 date-time with UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper user name (email) in the eShop.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

internal static class BookingResults
{
    /// <summary>201 for a new booking, 200 for a repeat of one already made; both are successes.</summary>
    public static IResult Reply(BookingResult r) => Results.Json(r, statusCode: r.Replayed ? StatusCodes.Status200OK : StatusCodes.Status201Created);
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
            {
                var who = await bookings.GetIdentityAsync(StudioEndpointHelper.UserName(user));
                var result = await StudioEndpointHelper.RunAsync(ct, c => bookings.BookClassAsync(who, request.ClassId, request, c));
                return BookingResults.Reply(result);
            })
            .Produces<BookingResult>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
            {
                var who = await bookings.GetIdentityAsync(StudioEndpointHelper.UserName(user));
                var result = await StudioEndpointHelper.RunAsync(ct, c =>
                    bookings.BookAppointmentAsync(who, request.SessionTypeId, request.LocationId, request.StartTime, request.StaffId, request, c));
                return BookingResults.Reply(result);
            })
            .Produces<BookingResult>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
            {
                var who = await bookings.GetIdentityAsync(StudioEndpointHelper.UserName(user));
                var result = await StudioEndpointHelper.RunAsync(ct, c => bookings.CancelAsync(who, StudioBookingKinds.Class, bookingId, c));
                return Results.Ok(result);
            })
            .Produces<BookingResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
            {
                var who = await bookings.GetIdentityAsync(StudioEndpointHelper.UserName(user));
                var result = await StudioEndpointHelper.RunAsync(ct, c => bookings.CancelAsync(who, StudioBookingKinds.Appointment, bookingId, c));
                return Results.Ok(result);
            })
            .Produces<BookingResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest request, StudioBookingService bookings, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper)) throw StudioException.BadRequest("shopper is required.");
                var result = await StudioEndpointHelper.RunAsync(ct, c => bookings.BookClassForShopperAsync(request.Shopper, request.ClassId, c));
                return BookingResults.Reply(result);
            })
            .Produces<BookingResult>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
