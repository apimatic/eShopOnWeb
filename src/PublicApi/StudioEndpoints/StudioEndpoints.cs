using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioIdentity
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's eShop user name, from the JWT.</summary>
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new StudioException(401, "The token does not say who you are.");
        return name;
    }
}

/// <summary>Lists the studio's classes a shopper can attend, for a range of days.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioIdentity.Scheme)] async
            (DateOnly? from, DateOnly? to, StudioService studio, HttpContext http) =>
            {
                var result = await studio.RunAsync(ct => studio.ListClassesAsync(from, to, ct), http.RequestAborted);
                return Results.Ok(result);
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a one-to-one session of a type can start on each day of a range.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioIdentity.Scheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, HttpContext http) =>
            {
                var result = await studio.RunAsync(ct => studio.ListSlotsAsync(sessionTypeId, from, to, ct), http.RequestAborted);
                return Results.Ok(result);
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioIdentity.Scheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio, HttpContext http) =>
            {
                var name = StudioIdentity.UserName(user);
                var result = await studio.RunAsync(ct => studio.BookClassAsync(name, request, ct), http.RequestAborted);
                return result.Created
                    ? Results.Created($"api/studio/class-bookings/{result.Booking.BookingId}", result.Booking)
                    : Results.Ok(result.Booking);
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioIdentity.Scheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, HttpContext http) =>
            {
                var name = StudioIdentity.UserName(user);
                var result = await studio.RunAsync(ct => studio.BookAppointmentAsync(name, request, ct), http.RequestAborted);
                return result.Created
                    ? Results.Created($"api/studio/appointment-bookings/{result.Booking.BookingId}", result.Booking)
                    : Results.Ok(result.Booking);
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the caller's own class booking. Repeating it is still a success.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId:long}",
            [Authorize(AuthenticationSchemes = StudioIdentity.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, HttpContext http) =>
            {
                var name = StudioIdentity.UserName(user);
                await studio.RunAsync(async ct => { await studio.CancelClassBookingAsync(name, bookingId, ct); return true; }, http.RequestAborted);
                return Results.Ok(new { bookingId, status = "Cancelled" });
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the caller's own session booking. Repeating it is still a success.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId:long}",
            [Authorize(AuthenticationSchemes = StudioIdentity.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, HttpContext http) =>
            {
                var name = StudioIdentity.UserName(user);
                await studio.RunAsync(async ct => { await studio.CancelAppointmentBookingAsync(name, bookingId, ct); return true; }, http.RequestAborted);
                return Results.Ok(new { bookingId, status = "Cancelled" });
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioIdentity.Admins, AuthenticationSchemes = StudioIdentity.Scheme)] async
            (StudioService studio, HttpContext http) =>
            {
                var result = await studio.RunAsync(ct => studio.ListTrainersAsync(ct), http.RequestAborted);
                return Results.Ok(result);
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioIdentity.Admins, AuthenticationSchemes = StudioIdentity.Scheme)] async
            (AdminBookClassRequest request, ClaimsPrincipal user, StudioService studio, HttpContext http) =>
            {
                var admin = StudioIdentity.UserName(user);
                var result = await studio.RunAsync(ct => studio.AdminBookClassAsync(admin, request, ct), http.RequestAborted);
                return result.Created
                    ? Results.Created($"api/studio/class-bookings/{result.Booking.BookingId}", result.Booking)
                    : Results.Ok(result.Booking);
            })
            .WithTags("StudioEndpoints");
    }
}
