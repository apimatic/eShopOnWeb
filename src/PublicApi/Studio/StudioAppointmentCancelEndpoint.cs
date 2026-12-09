using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Cancels the signed-in shopper own session booking.
/// </summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, HttpContext http, MindbodyGateway mb, StudioClientService clients, StudioBookingService bookings) =>
        {
            return await StudioEndpoint.RunAsync(http, mb, write: true, async ct =>
            {
                await bookings.CancelAppointmentAsync(await clients.GetCallerAsync(http.User), bookingId, ct);
                return Results.Ok(new { bookingId, status = "cancelled" });
            });
        })
            .WithTags("StudioEndpoints");
    }
}
