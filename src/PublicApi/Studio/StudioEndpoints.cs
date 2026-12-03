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

namespace Microsoft.eShopWeb.PublicApi.Studio;

// Shopper endpoints take any signed-in user (identity comes from the JWT); the staff endpoints need the
// Administrators role, exactly like the catalog endpoints. StudioException is turned into a 4xx/5xx with a
// reason by ExceptionMiddleware.

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

/// <summary>Lists the studio's classes for a range of days (default: today and the next 7 days).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.ListClassesAsync(from, to, ct)))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a one-to-one session can start on each day in a range.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct)))
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (ClassBookingRequestBody body, ClaimsPrincipal principal, StudioService studio, CancellationToken ct) =>
                {
                    var user = await studio.GetCallerAsync(principal.Identity?.Name);
                    var booking = await studio.BookClassAsync(user, body, ct);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                })
            .Produces<ClassBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (AppointmentBookingRequestBody body, ClaimsPrincipal principal, StudioService studio, CancellationToken ct) =>
                {
                    var user = await studio.GetCallerAsync(principal.Identity?.Name);
                    var booking = await studio.BookAppointmentAsync(user, body, ct);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                })
            .Produces<AppointmentBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassBookingDeleteEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (long bookingId, ClaimsPrincipal principal, StudioService studio, CancellationToken ct) =>
                {
                    var user = await studio.GetCallerAsync(principal.Identity?.Name);
                    await studio.CancelClassBookingAsync(user, bookingId, ct);
                    return Results.NoContent();
                })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class StudioAppointmentBookingDeleteEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (long bookingId, ClaimsPrincipal principal, StudioService studio, CancellationToken ct) =>
                {
                    var user = await studio.GetCallerAsync(principal.Identity?.Name);
                    await studio.CancelAppointmentBookingAsync(user, bookingId, ct);
                    return Results.NoContent();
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
                [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] async
                (StudioService studio, CancellationToken ct) => Results.Ok(await studio.ListTrainersAsync(ct)))
            .Produces<TrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] async
                (AdminClassBookingRequestBody body, StudioService studio, CancellationToken ct) =>
                {
                    if (string.IsNullOrWhiteSpace(body.Shopper))
                        throw new StudioException(400, "'shopper' is required.");
                    var shopper = await studio.FindShopperAsync(body.Shopper);
                    var booking = await studio.BookClassForShopperAsync(shopper, body, ct);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                })
            .Produces<ClassBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
