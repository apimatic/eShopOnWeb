using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A shopper books a place in a class. The first booking also carries the new-client details.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (StudioClassBookingRequest request, ClaimsPrincipal user, HttpContext http, StudioService studio) =>
                StudioEndpointSupport.Run(http, async budget =>
                {
                    var name = StudioEndpointSupport.UserName(user);
                    if (name is null) return StudioEndpointSupport.NoName();
                    if (request.ClassId is null) return StudioEndpointSupport.Problem(400, "invalid_request", "classId is required.");
                    var booking = await studio.BookClass(name, request.ClassId.Value, request.Client, admin: false, budget);
                    return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
                }))
            .Produces<StudioBookingDto>(201)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (StudioAppointmentBookingRequest request, ClaimsPrincipal user, HttpContext http, StudioService studio) =>
                StudioEndpointSupport.Run(http, async budget =>
                {
                    var name = StudioEndpointSupport.UserName(user);
                    if (name is null) return StudioEndpointSupport.NoName();
                    var booking = await studio.BookAppointment(name, request, budget);
                    return Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
                }))
            .Produces<StudioBookingDto>(201)
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (long bookingId, ClaimsPrincipal user, HttpContext http, StudioService studio) =>
                StudioEndpointSupport.Run(http, async budget =>
                {
                    var name = StudioEndpointSupport.UserName(user);
                    if (name is null) return StudioEndpointSupport.NoName();
                    await studio.CancelBooking("class", name, bookingId, budget);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (long bookingId, ClaimsPrincipal user, HttpContext http, StudioService studio) =>
                StudioEndpointSupport.Run(http, async budget =>
                {
                    var name = StudioEndpointSupport.UserName(user);
                    if (name is null) return StudioEndpointSupport.NoName();
                    await studio.CancelBooking("appointment", name, bookingId, budget);
                    return Results.NoContent();
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk: place a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (StudioAdminClassBookingRequest request, HttpContext http, StudioService studio) =>
                StudioEndpointSupport.Run(http, async budget =>
                {
                    if (string.IsNullOrWhiteSpace(request.Shopper)) return StudioEndpointSupport.Problem(400, "invalid_request", "shopper is required.");
                    if (request.ClassId is null) return StudioEndpointSupport.Problem(400, "invalid_request", "classId is required.");
                    var booking = await studio.BookClass(request.Shopper.Trim(), request.ClassId.Value, request.Client, admin: true, budget);
                    return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
                }))
            .Produces<StudioBookingDto>(201)
            .WithTags("StudioEndpoints");
    }
}
