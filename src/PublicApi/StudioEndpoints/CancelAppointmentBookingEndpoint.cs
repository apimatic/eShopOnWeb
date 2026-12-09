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

public class CancelAppointmentBookingRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public long BookingId { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Cancels the signed-in shopper's own appointment booking. Cancelling a booking that is already cancelled succeeds.
/// </summary>
public class CancelAppointmentBookingEndpoint : IEndpoint<IResult, CancelAppointmentBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, long bookingId, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new CancelAppointmentBookingRequest { UserName = user.Identity?.Name ?? string.Empty, BookingId = bookingId, Cancellation = ct }, service);
            })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelAppointmentBookingRequest request, StudioService service) =>
        Results.Ok(await service.CancelAsync(request.UserName, Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate.StudioBooking.KindAppointment, request.BookingId, request.Cancellation));
}
