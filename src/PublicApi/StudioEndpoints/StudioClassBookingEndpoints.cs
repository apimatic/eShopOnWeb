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

public record StudioClassBookingRequest(string Username, ClassBookingBody Body, CancellationToken Aborted);

/// <summary>Books the signed-in shopper into a class (creating their studio client on the first booking).</summary>
public class StudioBookClassEndpoint : IEndpoint<IResult, StudioClassBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingBody body, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                user.Identity?.Name is { Length: > 0 } name
                    ? await HandleAsync(new StudioClassBookingRequest(name, body, ct), studio)
                    : StudioResults.Fail(401, "The signed-in identity has no name."))
            .Produces<BookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioClassBookingRequest request, StudioService studio) =>
        StudioResults.Run(() => studio.BookClassAsync(request.Username, request.Body, request.Aborted));
}

public record StudioCancelRequest(string Username, long BookingId, CancellationToken Aborted);

/// <summary>Cancels one of the signed-in shopper's own class bookings.</summary>
public class StudioCancelClassBookingEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                user.Identity?.Name is { Length: > 0 } name
                    ? await HandleAsync(new StudioCancelRequest(name, bookingId, ct), studio)
                    : StudioResults.Fail(401, "The signed-in identity has no name."))
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioCancelRequest request, StudioService studio) =>
        StudioResults.Run(async () => { await studio.CancelClassBookingAsync(request.Username, request.BookingId, request.Aborted); return true; },
            _ => Results.NoContent());
}
