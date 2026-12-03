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

/// <summary>
/// Cancels the signed-in shopper's own one-to-one session booking
/// </summary>
public class CancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                return await StudioEndpointHelper.RunAsync(ct, async token =>
                {
                    var response = await studio.CancelAppointmentBookingAsync(StudioEndpointHelper.BuyerId(user), bookingId, Guid.NewGuid(), token);
                    return Results.Ok(response);
                });
            })
            .Produces<StudioCancelResponse>(200)
            .WithTags("StudioEndpoints");
    }
}
