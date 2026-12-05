using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Cancels the signed-in shopper's own class booking
/// </summary>
public class StudioCancelClassEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioCancelRequest
                {
                    BookingId = bookingId,
                    User = StudioRequest.UserName(user),
                    Cancellation = ct
                }, service);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelRequest request, StudioService service)
    {
        if (string.IsNullOrWhiteSpace(request.User)) return Results.Unauthorized();
        await service.CancelClassBooking(request.User, request.BookingId, request.Cancellation);
        return Results.NoContent();
    }
}
