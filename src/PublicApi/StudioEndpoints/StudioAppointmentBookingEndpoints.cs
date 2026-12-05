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

public record StudioAppointmentBookingRequest(string Username, AppointmentBookingBody Body, CancellationToken Aborted);

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint<IResult, StudioAppointmentBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AppointmentBookingBody body, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                user.Identity?.Name is { Length: > 0 } name
                    ? await HandleAsync(new StudioAppointmentBookingRequest(name, body, ct), studio)
                    : StudioResults.Fail(401, "The signed-in identity has no name."))
            .Produces<BookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioAppointmentBookingRequest request, StudioService studio) =>
        StudioResults.Run(() => studio.BookAppointmentAsync(request.Username, request.Body, request.Aborted));
}

/// <summary>Cancels one of the signed-in shopper's own one-to-one sessions.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                user.Identity?.Name is { Length: > 0 } name
                    ? await HandleAsync(new StudioCancelRequest(name, bookingId, ct), studio)
                    : StudioResults.Fail(401, "The signed-in identity has no name."))
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioCancelRequest request, StudioService studio) =>
        StudioResults.Run(async () => { await studio.CancelAppointmentBookingAsync(request.Username, request.BookingId, request.Aborted); return true; },
            _ => Results.NoContent());
}
