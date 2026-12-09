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

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's eShop identity, taken from the JWT.</summary>
    public static string Caller(HttpContext context) =>
        context.User.FindFirstValue(ClaimTypes.Name) ?? throw new StudioException(StatusCodes.Status401Unauthorized, "The token carries no user name.");
}

/// <summary>Lists the studio's classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (HttpContext http, StudioService studio, string? from, string? to, CancellationToken ct) =>
                Results.Ok(await studio.BoundedAsync(t => studio.ListClassesAsync(StudioAuth.Caller(http), from, to, t), ct)))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a one-to-one session can start.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioService studio, int? sessionTypeId, string? from, string? to, CancellationToken ct) =>
                Results.Ok(await studio.BoundedAsync(t => studio.ListSlotsAsync(sessionTypeId, from, to, t), ct)))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (HttpContext http, StudioService studio, BookClassRequest request, CancellationToken ct) =>
                Results.Ok(await studio.BoundedAsync(t => studio.BookClassAsync(StudioAuth.Caller(http), request, t), ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (HttpContext http, StudioService studio, BookAppointmentRequest request, CancellationToken ct) =>
                Results.Ok(await studio.BoundedAsync(t => studio.BookAppointmentAsync(StudioAuth.Caller(http), request, t), ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the caller's own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (HttpContext http, StudioService studio, long bookingId, CancellationToken ct) =>
                Results.Ok(await studio.BoundedAsync(t => studio.CancelClassBookingAsync(StudioAuth.Caller(http), bookingId, t), ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the caller's own one-to-one session booking.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (HttpContext http, StudioService studio, long bookingId, CancellationToken ct) =>
                Results.Ok(await studio.BoundedAsync(t => studio.CancelAppointmentBookingAsync(StudioAuth.Caller(http), bookingId, t), ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioService studio, int? limit, int? offset, CancellationToken ct) =>
                Results.Ok(await studio.BoundedAsync(t => studio.ListTrainersAsync(limit, offset, t), ct)))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioAuth.Scheme)] async
            (HttpContext http, StudioService studio, AdminBookClassRequest request, CancellationToken ct) =>
                Results.Ok(await studio.BoundedAsync(t => studio.AdminBookClassAsync(StudioAuth.Caller(http), request, t), ct)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
