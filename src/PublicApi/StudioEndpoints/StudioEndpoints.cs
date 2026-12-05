using System;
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

/// <summary>Lists the studio's classes shoppers can attend (default: today and the following 7 days).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (string? from, string? to, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.RunAsync(ct, c => studio.ListClassesAsync(from, to, c))))
            .Produces<ClassListResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start on each day of a range, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.RunAsync(ct, c => studio.ListSlotsAsync(sessionTypeId, from, to, c))))
            .Produces<SlotListResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (ClassBookingInput request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                {
                    var (booking, created) = await studio.RunAsync(ct, c => studio.BookClassAsync(user.Identity?.Name, request, false, c));
                    return created ? Results.Json(booking, statusCode: StatusCodes.Status201Created) : Results.Ok(booking);
                })
            .Produces<BookingResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (AppointmentBookingInput request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                {
                    var (booking, created) = await studio.RunAsync(ct, c => studio.BookAppointmentAsync(user.Identity?.Name, request, c));
                    return created ? Results.Json(booking, statusCode: StatusCodes.Status201Created) : Results.Ok(booking);
                })
            .Produces<BookingResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                {
                    if (!Guid.TryParse(bookingId, out var id)) return Results.NotFound();
                    await studio.RunAsync(ct, async c => { await studio.CancelAsync(user.Identity?.Name, id, "class", c); return 0; });
                    return Results.NoContent();
                })
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                {
                    if (!Guid.TryParse(bookingId, out var id)) return Results.NotFound();
                    await studio.RunAsync(ct, async c => { await studio.CancelAsync(user.Identity?.Name, id, "appointment", c); return 0; });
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
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (StudioService studio, CancellationToken ct) =>
                    Results.Ok(await studio.RunAsync(ct, c => studio.ListTrainersAsync(c))))
            .Produces<TrainerListResult>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (AdminClassBookingInput request, StudioService studio, CancellationToken ct) =>
                {
                    var (booking, created) = await studio.RunAsync(ct, c => studio.BookClassAsync(request.Shopper, request, true, c));
                    return created ? Results.Json(booking, statusCode: StatusCodes.Status201Created) : Results.Ok(booking);
                })
            .Produces<BookingResult>()
            .WithTags("StudioEndpoints");
    }
}
