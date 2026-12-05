using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class BookClassRequest
{
    public int? ClassId { get; set; }
    public bool JoinWaitlist { get; set; }

    /// <summary>Required with the first booking only.</summary>
    public StudioProfile? Profile { get; set; }
}

public class BookAppointmentRequest
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }

    /// <summary>Required with the first booking only.</summary>
    public StudioProfile? Profile { get; set; }
}

public class AdminBookClassRequest
{
    /// <summary>The shopper's eShop username.</summary>
    public string? ShopperUsername { get; set; }

    /// <summary>Alternatively the shopper's Mindbody client id.</summary>
    public string? ClientId { get; set; }
    public int? ClassId { get; set; }
    public bool JoinWaitlist { get; set; }
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                StudioEndpointHelper.RunAsync(ct, async t =>
                {
                    var caller = StudioEndpointHelper.Caller(user);
                    if (caller is null) return Results.Unauthorized();
                    var booking = await studio.BookClassAsync(caller, request.ClassId, request.JoinWaitlist, request.Profile, t);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                StudioEndpointHelper.RunAsync(ct, async t =>
                {
                    var caller = StudioEndpointHelper.Caller(user);
                    if (caller is null) return Results.Unauthorized();
                    var booking = await studio.BookAppointmentAsync(caller, request.SessionTypeId, request.LocationId,
                        request.StartTime, request.StaffId, request.Profile, t);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
                StudioEndpointHelper.RunAsync(ct, async t =>
                {
                    var booking = await studio.AdminBookClassAsync(request.ShopperUsername, request.ClientId, request.ClassId, request.JoinWaitlist, t);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                StudioEndpointHelper.RunAsync(ct, async t =>
                {
                    var caller = StudioEndpointHelper.Caller(user);
                    if (caller is null) return Results.Unauthorized();
                    return Results.Ok(await studio.CancelAsync(caller, StudioBooking.ClassKind, bookingId, t));
                }))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                StudioEndpointHelper.RunAsync(ct, async t =>
                {
                    var caller = StudioEndpointHelper.Caller(user);
                    if (caller is null) return Results.Unauthorized();
                    return Results.Ok(await studio.CancelAsync(caller, StudioBooking.AppointmentKind, bookingId, t));
                }))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}
