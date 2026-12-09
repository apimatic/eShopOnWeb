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

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioCancelAppointmentBookingEndpoint : IEndpoint<IResult, StudioCancelAppointmentBookingEndpoint.Request, StudioService>
{
    public record Request(string Identity, string BookingId, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                var identity = user.Identity?.Name;
                if (string.IsNullOrWhiteSpace(identity)) return Results.Unauthorized();
                return await HandleAsync(new Request(identity, bookingId, ct), service);
            })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Request request, StudioService service) =>
        Results.Ok(await service.CancelAppointmentBookingAsync(request.Identity, request.BookingId, request.Ct));
}
