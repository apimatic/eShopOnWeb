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

public class CancelStudioAppointmentBookingRequest : StudioRequest
{
    public long BookingId { get; init; }
}

/// <summary>
/// Cancels the signed-in shopper's own one-to-one session booking.
/// </summary>
public class CancelStudioAppointmentBookingEndpoint : IEndpoint<IResult, CancelStudioAppointmentBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, StudioService studio, ClaimsPrincipal user, CancellationToken aborted) =>
            {
                using var budget = StudioRequest.Budget(aborted);
                var request = new CancelStudioAppointmentBookingRequest { UserName = user.Identity?.Name ?? string.Empty, Ct = budget.Token, BookingId = bookingId };
                return await HandleAsync(request, studio);
            })
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelStudioAppointmentBookingRequest request, StudioService studio)
    {
        return Results.Ok(await studio.CancelAppointmentBookingAsync(request.UserName, request.BookingId, request.Ct));
    }
}
