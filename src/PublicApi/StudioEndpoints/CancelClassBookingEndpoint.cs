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

public class CancelClassBookingRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public long BookingId { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Cancels the signed-in shopper's own class booking. Cancelling a booking that is already cancelled succeeds.
/// </summary>
public class CancelClassBookingEndpoint : IEndpoint<IResult, CancelClassBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, long bookingId, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new CancelClassBookingRequest { UserName = user.Identity?.Name ?? string.Empty, BookingId = bookingId, Cancellation = ct }, service);
            })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelClassBookingRequest request, StudioService service) =>
        Results.Ok(await service.CancelAsync(request.UserName, Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate.StudioBooking.KindClass, request.BookingId, request.Cancellation));
}
