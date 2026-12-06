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

public class CancelStudioBookingRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public long BookingId { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Cancels the signed-in shopper's own class booking. Cancelling twice answers success both times.
/// </summary>
public class CancelStudioClassBookingEndpoint : IEndpoint<IResult, CancelStudioBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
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
        return Results.Ok(await service.CancelClass(request.CorrelationId(), request.UserName, request.BookingId, request.Cancellation));
    }
}
