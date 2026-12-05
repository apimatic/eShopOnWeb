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
/// A shopper books a place in a class. The first booking also carries the details the studio asks of new clients.
/// </summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioClassBookingRequest? request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                request ??= new StudioClassBookingRequest();
                var result = await studio.BookClassAsync(StudioRequestHelpers.Username(user), request.ClassId, request, false, ct);
                return Results.Ok(result);
            })
            .Produces<StudioClassBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
