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

/// <summary>
/// Books the signed-in shopper into a one-to-one session (creating their studio client on the first booking)
/// </summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var correlationId = Guid.NewGuid();
                var userName = user.Identity?.Name;
                if (string.IsNullOrEmpty(userName)) return Results.Unauthorized();
                return Results.Ok(await studio.Budgeted(c => studio.BookAppointmentAsync(userName, request, correlationId, c), ct));
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
