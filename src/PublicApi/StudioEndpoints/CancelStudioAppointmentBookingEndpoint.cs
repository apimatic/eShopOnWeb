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
/// Cancels the signed-in shopper's own one-to-one booking. Cancelling twice answers success both times.
/// </summary>
public class CancelStudioAppointmentBookingEndpoint : IEndpoint<IResult, CancelStudioBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookingService service, CancellationToken ct) =>
            {
                return await HandleAsync(new CancelStudioBookingRequest { UserName = user.Identity?.Name ?? string.Empty, BookingId = bookingId, Cancellation = ct }, service);
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelStudioBookingRequest request, StudioBookingService service)
    {
        if (string.IsNullOrEmpty(request.UserName))
            return Results.Unauthorized();
        return Results.Ok(await service.CancelAppointment(request.CorrelationId(), request.UserName, request.BookingId, request.Cancellation));
    }
}
