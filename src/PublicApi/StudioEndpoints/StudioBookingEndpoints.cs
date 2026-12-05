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

internal static class StudioCaller
{
    /// <summary>The caller's eShop username, from the JWT (the only identity claim the project's tokens carry).</summary>
    public static string Username(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new StudioException(401, "The token carries no user name.");
        return name;
    }

    /// <summary>201 for a booking made now, 200 with the same body when a repeated request finds it already made.</summary>
    public static IResult Booking((StudioBookingResponse Body, bool Created) result)
        => result.Created ? Results.Json(result.Body, statusCode: StatusCodes.Status201Created) : Results.Ok(result.Body);
}

/// <summary>
/// A shopper books a place in a class
/// </summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioBookingService studio, CancellationToken ct) =>
            {
                var result = await studio.BookClassAsync(StudioCaller.Username(user), request, request.CorrelationId(), ct);
                return StudioCaller.Booking(result);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// A shopper books a one-to-one session
/// </summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioBookingService studio, CancellationToken ct) =>
            {
                var result = await studio.BookAppointmentAsync(StudioCaller.Username(user), request, request.CorrelationId(), ct);
                return StudioCaller.Booking(result);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// A shopper cancels their own class booking
/// </summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookingService studio, CancellationToken ct) =>
            {
                var response = await studio.CancelClassBookingAsync(StudioCaller.Username(user), bookingId, Guid.NewGuid(), ct);
                return Results.Ok(response);
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// A shopper cancels their own one-to-one session
/// </summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookingService studio, CancellationToken ct) =>
            {
                var response = await studio.CancelAppointmentBookingAsync(StudioCaller.Username(user), bookingId, Guid.NewGuid(), ct);
                return Results.Ok(response);
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// A front-desk operator places a shopper in any class in the timetable
/// </summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest request, StudioBookingService studio, CancellationToken ct) =>
            {
                var result = await studio.AdminBookClassAsync(request, request.CorrelationId(), ct);
                return StudioCaller.Booking(result);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
