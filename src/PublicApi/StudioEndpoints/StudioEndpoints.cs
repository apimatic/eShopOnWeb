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

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity comes from the JWT (the eShop user name); there is no other identity input.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new StudioException(401, "The token carries no user name.");
}

/// <summary>GET /api/studio/classes: the classes shoppers can attend, for a range of days.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (string? from, string? to, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListClassesAsync(from, to, StudioAuth.UserName(user), ct)))
            .Produces<System.Collections.Generic.List<StudioClassDto>>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/slots: the times a session of a type can start on each day of a range.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct)))
            .Produces<System.Collections.Generic.List<StudioSlotDto>>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/class-bookings: book a place in a class (201 the first time, 200 when the same request is repeated).</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var (booking, created) = await studio.BookClassAsync(StudioAuth.UserName(user), request, ct);
                return created
                    ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking)
                    : Results.Ok(booking);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/appointment-bookings: book a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var (booking, created) = await studio.BookAppointmentAsync(StudioAuth.UserName(user), request, ct);
                return created
                    ? Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking)
                    : Results.Ok(booking);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE /api/studio/class-bookings/{bookingId}: cancel the caller's own class booking (204, also when repeated).</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                await studio.CancelClassAsync(StudioAuth.UserName(user), bookingId, ct);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>DELETE /api/studio/appointment-bookings/{bookingId}: cancel the caller's own session booking.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                await studio.CancelAppointmentAsync(StudioAuth.UserName(user), bookingId, ct);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/admin/trainers: every trainer with all contact details (front desk only).</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioService studio, CancellationToken ct) => Results.Ok(await studio.ListTrainersAsync(ct)))
            .Produces<System.Collections.Generic.List<StudioTrainerDto>>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>POST /api/studio/admin/class-bookings: a front-desk operator places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioAuth.Scheme)] async
            (AdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
            {
                var (booking, created) = await studio.AdminBookClassAsync(request, ct);
                return created
                    ? Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking)
                    : Results.Ok(booking);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
