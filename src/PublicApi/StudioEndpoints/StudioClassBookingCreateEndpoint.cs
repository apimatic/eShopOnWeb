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

public record StudioClassBookingCreateRequest(string? UserName, BookClassBody Body, CancellationToken Ct);

/// <summary>
/// Books the signed-in shopper into a class. The first booking also registers them as a studio client.
/// </summary>
public class StudioClassBookingCreateEndpoint : IEndpoint<IResult, StudioClassBookingCreateRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassBody body, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioClassBookingCreateRequest(user.Identity?.Name, body, ct), studio);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioClassBookingCreateRequest request, StudioService studio)
    {
        var booking = await studio.BookClassAsync(request.UserName, request.Body.ClassId, request.Body, false, request.Ct);
        // an already-made booking answers success too: the app's retry must not look like a failure
        return booking.AlreadyBooked
            ? Results.Ok(booking)
            : Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}
