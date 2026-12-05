using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

internal static class StudioEndpointHelpers
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity: the name claim of the JWT.</summary>
    public static string? UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    public static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        throw StudioException.BadRequest($"'{name}' must be a date such as 2026-12-31.");
    }
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Scheme)] async
            (string? from, string? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListClassesAsync(
                    StudioEndpointHelpers.ParseDate(from, "from"), StudioEndpointHelpers.ParseDate(to, "to"), ct)))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of one type can start on each day, whether or not a trainer is free.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Scheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                var f = StudioEndpointHelpers.ParseDate(from, "from");
                var t = StudioEndpointHelpers.ParseDate(to, "to");
                if (sessionTypeId == null) throw StudioException.BadRequest("'sessionTypeId' is required.");
                if (f == null || t == null) throw StudioException.BadRequest("'from' and 'to' are required.");
                return Results.Ok(await studio.ListSlotsAsync(sessionTypeId.Value, f.Value, t.Value, ct));
            })
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Scheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var (booking, created) = await studio.BookClassAsync(StudioEndpointHelpers.UserName(user), request, ct);
                // A repeated request answers success with the same booking.
                return created
                    ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking)
                    : Results.Ok(booking);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Scheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var (booking, created) = await studio.BookAppointmentAsync(StudioEndpointHelpers.UserName(user), request, ct);
                return created
                    ? Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking)
                    : Results.Ok(booking);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the caller's own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.CancelClassBookingAsync(StudioEndpointHelpers.UserName(user), bookingId, ct)))
            .Produces<CancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the caller's own one-to-one session booking.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointHelpers.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.CancelAppointmentBookingAsync(StudioEndpointHelpers.UserName(user), bookingId, ct)))
            .Produces<CancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioEndpointHelpers.Admins, AuthenticationSchemes = StudioEndpointHelpers.Scheme)] async
            (StudioService studio, CancellationToken ct) => Results.Ok(await studio.ListTrainersAsync(ct)))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioEndpointHelpers.Admins, AuthenticationSchemes = StudioEndpointHelpers.Scheme)] async
            (AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
            {
                var (booking, created) = await studio.BookClassForShopperAsync(request.Shopper, request.ClassId, ct);
                return created
                    ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking)
                    : Results.Ok(booking);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
