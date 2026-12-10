using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// A shopper books a place in a class. A retried request answers with the booking the first one made.
/// </summary>
public class StudioClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal principal, StudioService studio, ClassBookingRequest request) =>
                await StudioEndpointSupport.RunForUserAsync(http, principal, studio, async user =>
                {
                    var (booking, replay) = await studio.BookClassAsync(user, request, http.RequestAborted);
                    return replay ? Results.Ok(booking) : Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
                }))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// A shopper cancels their own class booking. Cancelling again answers success.
/// </summary>
public class StudioClassBookingDeleteEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal principal, StudioService studio, long bookingId) =>
                await StudioEndpointSupport.RunForUserAsync(http, principal, studio, async user =>
                    Results.Ok(await studio.CancelClassBookingAsync(user, bookingId, http.RequestAborted))))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}
