using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioCancelBookingRequest(ClaimsPrincipal User, string Kind, string BookingId, CancellationToken Ct);

/// <summary>Cancels the signed-in shopper's own class or one-to-one booking.</summary>
public class StudioCancelBookingEndpoint : IEndpoint<IResult, StudioCancelBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, string bookingId, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioCancelBookingRequest(user, StudioBooking.KindClass, bookingId, ct), service))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, string bookingId, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioCancelBookingRequest(user, StudioBooking.KindAppointment, bookingId, ct), service))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelBookingRequest request, StudioService service)
    {
        var caller = StudioCaller.From(request.User);
        if (!Guid.TryParse(request.BookingId, out var id))
            throw new StudioException(404, "unknown-booking", "There is no such booking.");
        return Results.Ok(await service.CancelAsync(caller, request.Kind, id, request.Ct));
    }
}
