using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Cancels the signed-in shopper's own one-to-one session booking
/// </summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var correlationId = Guid.NewGuid();
                var userName = user.Identity?.Name;
                if (string.IsNullOrEmpty(userName)) return Results.Unauthorized();
                return Results.Ok(await studio.Budgeted(c => studio.CancelAppointmentAsync(userName, bookingId, correlationId, c), ct));
            })
            .Produces<CancelStudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
