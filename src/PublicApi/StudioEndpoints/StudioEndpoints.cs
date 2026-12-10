using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioCaller
{
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's eShop identity, taken from the JWT (never from the request).</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } name
            ? name
            : throw new StudioException(401, "The token carries no user name.");

    public static bool TryId(string bookingId, out long id) =>
        long.TryParse(bookingId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out id) && id > 0;
}

/// <summary>List the studio's classes shoppers can attend for a range of days.</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioCaller.SCHEME)] async
            (DateOnly? from, DateOnly? to, ClaimsPrincipal user, StudioService studio, MindbodyGateway mb, HttpContext http) =>
            {
                var name = StudioCaller.UserName(user);
                var result = await mb.Bounded(false, http.RequestAborted, ct => studio.ListClassesAsync(name, from, to, ct));
                return Results.Ok(result);
            })
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>List the times a session of a type can start on each day of a range.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioCaller.SCHEME)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, MindbodyGateway mb, HttpContext http) =>
            {
                if (sessionTypeId is not > 0) throw StudioException.BadRequest("sessionTypeId is required.");
                if (from is null || to is null) throw StudioException.BadRequest("from and to dates are required.");
                var result = await mb.Bounded(false, http.RequestAborted, ct => studio.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, ct));
                return Results.Ok(result);
            })
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Book a place in a class.</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioCaller.SCHEME)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio, MindbodyGateway mb, HttpContext http) =>
            {
                var name = StudioCaller.UserName(user);
                if (request.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
                var result = await mb.Bounded(true, http.RequestAborted, ct => studio.BookClassAsync(name, request, ct));
                return Results.Ok(result);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Book a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioCaller.SCHEME)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, MindbodyGateway mb, HttpContext http) =>
            {
                var name = StudioCaller.UserName(user);
                var result = await mb.Bounded(true, http.RequestAborted, ct => studio.BookAppointmentAsync(name, request, ct));
                return Results.Ok(result);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancel the caller's own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioCaller.SCHEME)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, MindbodyGateway mb, HttpContext http) =>
            {
                var name = StudioCaller.UserName(user);
                if (!StudioCaller.TryId(bookingId, out var id)) throw StudioException.NotFound("Booking not found.");
                await mb.Bounded(true, http.RequestAborted, async ct => { await studio.CancelClassBookingAsync(name, id, ct); return true; });
                return Results.Ok(new { bookingId, cancelled = true });
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancel the caller's own one-to-one session booking.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioCaller.SCHEME)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, MindbodyGateway mb, HttpContext http) =>
            {
                var name = StudioCaller.UserName(user);
                if (!StudioCaller.TryId(bookingId, out var id)) throw StudioException.NotFound("Booking not found.");
                await mb.Bounded(true, http.RequestAborted, async ct => { await studio.CancelAppointmentBookingAsync(name, id, ct); return true; });
                return Results.Ok(new { bookingId, cancelled = true });
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioCaller.SCHEME)] async
            (StudioService studio, MindbodyGateway mb, HttpContext http) =>
            {
                var result = await mb.Bounded(false, http.RequestAborted, ct => studio.ListTrainersAsync(ct));
                return Results.Ok(result);
            })
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioCaller.SCHEME)] async
            (AdminBookClassRequest request, StudioService studio, MindbodyGateway mb, HttpContext http) =>
            {
                if (request.ClassId <= 0) throw StudioException.BadRequest("classId is required.");
                var result = await mb.Bounded(true, http.RequestAborted, ct => studio.BookClassForShopperAsync(request.Shopper ?? string.Empty, request.ClassId, ct));
                return Results.Ok(result);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
