using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Cancels the signed-in shopper's own one-to-one session booking
/// </summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, ILogger<StudioCancelAppointmentBookingEndpoint> logger) =>
            {
                return await StudioRun.WriteAsync(logger, token => service.CancelAppointmentBookingAsync(user.Identity?.Name!, bookingId, token));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}
