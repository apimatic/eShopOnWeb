using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// A shopper books a one-to-one session. The first booking also carries the details the studio asks of new clients.
/// </summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAppointmentBookingRequest? request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var result = await studio.BookAppointmentAsync(StudioRequestHelpers.Username(user),
                    request ?? new StudioAppointmentBookingRequest(), ct);
                return Results.Ok(result);
            })
            .Produces<StudioAppointmentBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
