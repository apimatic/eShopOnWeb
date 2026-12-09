using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Books the signed-in shopper into a class. The first booking also creates the shopper as a studio client.
/// </summary>
public class ClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio) =>
                StudioEndpointHelpers.Json(await studio.BookClassAsync(StudioEndpointHelpers.UserName(user), request)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Books the signed-in shopper into a one-to-one session. The first booking also creates the shopper as a studio client.
/// </summary>
public class AppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio) =>
                StudioEndpointHelpers.Json(await studio.BookAppointmentAsync(StudioEndpointHelpers.UserName(user), request)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Cancels the signed-in shopper's own class booking
/// </summary>
public class CancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio) =>
                StudioEndpointHelpers.Json(await studio.CancelClassBookingAsync(StudioEndpointHelpers.UserName(user), bookingId)))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Cancels the signed-in shopper's own one-to-one session booking
/// </summary>
public class CancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio) =>
                StudioEndpointHelpers.Json(await studio.CancelAppointmentBookingAsync(StudioEndpointHelpers.UserName(user), bookingId)))
            .WithTags("StudioEndpoints");
    }
}
