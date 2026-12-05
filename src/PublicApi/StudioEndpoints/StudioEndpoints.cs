using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity comes from the JWT: its name claim is the eShop user name.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name) ?? throw new StudioException(401, "The token carries no user name.");
}

/// <summary>Lists the studio's classes shoppers can attend.</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (string? from, string? to, StudioService studio, CancellationToken ct) =>
                {
                    var response = await studio.ListClassesAsync(from, to, ct);
                    return Results.Ok(response);
                })
            .Produces<StudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start on each day of a range.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                {
                    if (sessionTypeId == null)
                        throw StudioException.BadRequest("'sessionTypeId' is required.");
                    var response = await studio.ListSlotsAsync(sessionTypeId.Value, from, to, ct);
                    return Results.Ok(response);
                })
            .Produces<StudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (StudioClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                {
                    var response = await studio.BookClassAsync(StudioAuth.UserName(user), request, ct);
                    return Results.Created($"api/studio/class-bookings/{response.Booking.BookingId}", response);
                })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (StudioAppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                {
                    var response = await studio.BookAppointmentAsync(StudioAuth.UserName(user), request, ct);
                    return Results.Created($"api/studio/appointment-bookings/{response.Booking.BookingId}", response);
                })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                {
                    var response = await studio.CancelClassBookingAsync(StudioAuth.UserName(user), bookingId, ct);
                    return Results.Ok(response);
                })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
                [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
                (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                {
                    var response = await studio.CancelAppointmentBookingAsync(StudioAuth.UserName(user), bookingId, ct);
                    return Results.Ok(response);
                })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = StudioAuth.Admins, AuthenticationSchemes = StudioAuth.Scheme)] async
                (StudioService studio, CancellationToken ct) =>
                {
                    var response = await studio.ListTrainersAsync(ct);
                    return Results.Ok(response);
                })
            .Produces<StudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
                [Authorize(Roles = StudioAuth.Admins, AuthenticationSchemes = StudioAuth.Scheme)] async
                (StudioAdminClassBookingRequest request, UserManager<ApplicationUser> users, StudioService studio, CancellationToken ct) =>
                {
                    if (string.IsNullOrWhiteSpace(request.Shopper))
                        throw StudioException.BadRequest("'shopper' is required.");
                    var shopper = await users.FindByNameAsync(request.Shopper.Trim())
                                  ?? await users.FindByEmailAsync(request.Shopper.Trim());
                    if (shopper?.UserName == null)
                        throw StudioException.NotFound("There is no such shopper.");
                    var response = await studio.BookClassForShopperAsync(shopper.UserName, request, ct);
                    return Results.Created($"api/studio/class-bookings/{response.Booking.BookingId}", response);
                })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}
