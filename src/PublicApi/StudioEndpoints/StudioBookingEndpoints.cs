using System;
using System.Net;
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
    /// <summary>The eShop user name from the JWT.</summary>
    public static string UserName(ClaimsPrincipal user)
        => user.Identity?.Name is { Length: > 0 } n
            ? n
            : throw new StudioException(HttpStatusCode.Unauthorized, "The token carries no user name.");
}

public class StudioClassBookingRequest : StudioNewClientDetails
{
    public int ClassId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioNewClientDetails
{
    public int SessionTypeId { get; set; }
    public int LocationId { get; set; }

    /// <summary>ISO-8601 date-time with a UTC offset.</summary>
    public DateTimeOffset StartTime { get; set; }

    public long? StaffId { get; set; }
}

public class StudioAdminClassBookingRequest : BaseRequest
{
    public string? ShopperUserName { get; set; }
    public int ClassId { get; set; }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioClassBookingEndpoint  : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioClassBookingRequest request, ClaimsPrincipal user, CancellationToken ct, StudioBookingService svc, StudioGateway gw) =>
                await HandleAsync(request, user, ct, svc, gw))
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioClassBookingRequest request, ClaimsPrincipal user, CancellationToken ct,
        StudioBookingService svc, StudioGateway gw)
    {
        var name = StudioCaller.UserName(user);
        var booking = await gw.BoundedAsync(c => svc.BookClassAsync(name, request, request.ClassId, false, c), ct);
        return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint  : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAppointmentBookingRequest request, ClaimsPrincipal user, CancellationToken ct, StudioBookingService svc, StudioGateway gw) =>
                await HandleAsync(request, user, ct, svc, gw))
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAppointmentBookingRequest request, ClaimsPrincipal user, CancellationToken ct,
        StudioBookingService svc, StudioGateway gw)
    {
        var name = StudioCaller.UserName(user);
        if (request.SessionTypeId <= 0 || request.LocationId <= 0 || request.StartTime == default)
            throw new StudioException(HttpStatusCode.BadRequest, "sessionTypeId, locationId and startTime (with a UTC offset) are required.");
        var booking = await gw.BoundedAsync(c => svc.BookAppointmentAsync(name, request, request.SessionTypeId,
            request.LocationId, request.StartTime, request.StaffId, c), ct);
        return Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
    }
}

/// <summary>Front desk places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint  : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAdminClassBookingRequest request, CancellationToken ct, StudioBookingService svc, StudioGateway gw) =>
                await HandleAsync(request, ct, svc, gw))
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAdminClassBookingRequest request, CancellationToken ct,
        StudioBookingService svc, StudioGateway gw)
    {
        if (string.IsNullOrWhiteSpace(request.ShopperUserName))
            throw new StudioException(HttpStatusCode.BadRequest, "shopperUserName is required.");
        var booking = await gw.BoundedAsync(c => svc.BookClassAsync(request.ShopperUserName, null, request.ClassId, true, c), ct);
        return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint  : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, CancellationToken ct, StudioCancellationService svc, StudioGateway gw) =>
                await HandleAsync(bookingId, user, ct, svc, gw))
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(long bookingId, ClaimsPrincipal user, CancellationToken ct,
        StudioCancellationService svc, StudioGateway gw)
    {
        var name = StudioCaller.UserName(user);
        await gw.BoundedAsync(async c => { await svc.CancelClassAsync(name, bookingId, c); return true; }, ct);
        return Results.NoContent();
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint  : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, CancellationToken ct, StudioCancellationService svc, StudioGateway gw) =>
                await HandleAsync(bookingId, user, ct, svc, gw))
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(long bookingId, ClaimsPrincipal user, CancellationToken ct,
        StudioCancellationService svc, StudioGateway gw)
    {
        var name = StudioCaller.UserName(user);
        await gw.BoundedAsync(async c => { await svc.CancelAppointmentAsync(name, bookingId, c); return true; }, ct);
        return Results.NoContent();
    }
}
