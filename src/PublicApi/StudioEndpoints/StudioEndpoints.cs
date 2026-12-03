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

internal static class StudioEndpointSupport
{
    public const string Tag = "StudioEndpoints";
    public const string Bearer = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's user name, from the JWT.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;

    /// <summary>201 for a booking made now, 200 for the earlier outcome of a repeated request, 202 while the studio has not yet confirmed.</summary>
    public static IResult BookingResult(StudioBookingDto booking, bool created) =>
        Results.Json(booking, statusCode: booking.State != "Confirmed" ? StatusCodes.Status202Accepted
            : created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
}


/// <summary>Lists the studio's classes a shopper can attend.</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Bearer)] async
            (string? from, string? to, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                Results.Ok(await service.ListClassesAsync(StudioEndpointSupport.UserName(user), from, to, ct)))
            .Produces<StudioClassesResponse>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Lists the times a one-to-one session can start, with or without a free trainer.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Bearer)] async
            (int? sessionTypeId, string? from, string? to, StudioService service, CancellationToken ct) =>
                Results.Ok(await service.ListSlotsAsync(sessionTypeId, from, to, ct)))
            .Produces<StudioSlotsResponse>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Bearer)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                var (booking, created) = await service.BookClassAsync(StudioEndpointSupport.UserName(user), request, ct);
                return StudioEndpointSupport.BookingResult(booking, created);
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Bearer)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                var (booking, created) = await service.BookAppointmentAsync(StudioEndpointSupport.UserName(user), request, ct);
                return StudioEndpointSupport.BookingResult(booking, created);
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Bearer)] async
            (string bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                await service.CancelClassBookingAsync(StudioEndpointSupport.UserName(user), bookingId, ct);
                return Results.NoContent();
            })
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Bearer)] async
            (string bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                await service.CancelAppointmentBookingAsync(StudioEndpointSupport.UserName(user), bookingId, ct);
                return Results.NoContent();
            })
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioEndpointSupport.Admins, AuthenticationSchemes = StudioEndpointSupport.Bearer)] async
            (StudioService service, CancellationToken ct) => Results.Ok(await service.ListTrainersAsync(ct)))
            .Produces<StudioTrainersResponse>()
            .WithTags(StudioEndpointSupport.Tag);
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioEndpointSupport.Admins, AuthenticationSchemes = StudioEndpointSupport.Bearer)] async
            (AdminClassBookingRequest request, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                var (booking, created) = await service.BookClassForShopperAsync(StudioEndpointSupport.UserName(user), request, ct);
                return StudioEndpointSupport.BookingResult(booking, created);
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags(StudioEndpointSupport.Tag);
    }
}
