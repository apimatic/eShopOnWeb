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

public record StudioAppointmentBookingCancelRequest(string? UserName, Guid BookingId, CancellationToken Ct);

/// <summary>
/// Cancels the signed-in shopper's own appointment booking; cancelling twice answers success both times
/// </summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint<IResult, StudioAppointmentBookingCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (Guid bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioAppointmentBookingCancelRequest(user.Identity?.Name, bookingId, ct), studio);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAppointmentBookingCancelRequest request, StudioService studio)
    {
        return Results.Ok(await studio.CancelAsync(request.UserName, Microsoft.eShopWeb.Infrastructure.Identity.StudioBooking.APPOINTMENT, request.BookingId, request.Ct));
    }
}
