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

public record StudioClassBookingCancelRequest(string? UserName, Guid BookingId, CancellationToken Ct);

/// <summary>
/// Cancels the signed-in shopper's own class booking; cancelling twice answers success both times
/// </summary>
public class StudioClassBookingCancelEndpoint : IEndpoint<IResult, StudioClassBookingCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (Guid bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioClassBookingCancelRequest(user.Identity?.Name, bookingId, ct), studio);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioClassBookingCancelRequest request, StudioService studio)
    {
        return Results.Ok(await studio.CancelAsync(request.UserName, Microsoft.eShopWeb.Infrastructure.Identity.StudioBooking.CLASS, request.BookingId, request.Ct));
    }
}
