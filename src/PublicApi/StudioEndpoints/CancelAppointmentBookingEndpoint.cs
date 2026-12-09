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

/// <summary>Cancels the signed-in shopper's own one-to-one session booking</summary>
public class CancelAppointmentBookingEndpoint : IEndpoint<IResult, StudioIdRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, long bookingId, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioIdRequest { UserName = user.Identity?.Name ?? string.Empty, BookingId = bookingId, Cancel = ct }, studio);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioIdRequest request, StudioService studio)
    {
        await studio.CancelAppointmentBookingAsync(request.UserName, request.BookingId, request.Cancel);
        return Results.NoContent();
    }
}
