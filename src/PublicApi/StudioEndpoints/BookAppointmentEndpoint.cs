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
/// Books the signed-in shopper into a one-to-one session
/// </summary>
public class BookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                return await StudioEndpointHelper.RunAsync(ct, async token =>
                {
                    var (booking, created) = await studio.BookAppointmentAsync(StudioEndpointHelper.BuyerId(user), request, Guid.NewGuid(), token);
                    return created ? Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking) : Results.Ok(booking);
                });
            })
            .Produces<StudioBookingDto>(201)
            .WithTags("StudioEndpoints");
    }
}
