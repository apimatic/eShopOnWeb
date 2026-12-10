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

public record StudioAppointmentBookingCreateRequest(string? UserName, BookAppointmentBody Body, CancellationToken Ct);

/// <summary>
/// Books the signed-in shopper into a one-to-one session. The first booking also registers them as a studio client.
/// </summary>
public class StudioAppointmentBookingCreateEndpoint : IEndpoint<IResult, StudioAppointmentBookingCreateRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentBody body, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioAppointmentBookingCreateRequest(user.Identity?.Name, body, ct), studio);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAppointmentBookingCreateRequest request, StudioService studio)
    {
        var booking = await studio.BookAppointmentAsync(request.UserName, request.Body, request.Ct);
        return booking.AlreadyBooked
            ? Results.Ok(booking)
            : Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
    }
}
