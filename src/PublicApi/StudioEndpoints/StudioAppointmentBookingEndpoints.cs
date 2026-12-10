using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// A shopper books a one-to-one session. A retried request answers with the booking the first one made.
/// </summary>
public class StudioAppointmentBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal principal, StudioService studio, AppointmentBookingRequest request) =>
                await StudioEndpointSupport.RunForUserAsync(http, principal, studio, async user =>
                {
                    var (booking, replay) = await studio.BookAppointmentAsync(user, request, http.RequestAborted);
                    return replay ? Results.Ok(booking) : Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
                }))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// A shopper cancels their own one-to-one session. Cancelling again answers success.
/// </summary>
public class StudioAppointmentBookingDeleteEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal principal, StudioService studio, long bookingId) =>
                await StudioEndpointSupport.RunForUserAsync(http, principal, studio, async user =>
                    Results.Ok(await studio.CancelAppointmentBookingAsync(user, bookingId, http.RequestAborted))))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}
