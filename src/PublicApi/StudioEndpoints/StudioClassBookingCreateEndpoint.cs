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

/// <summary>
/// Books the signed-in shopper into a class
/// </summary>
public class StudioClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var result = await studio.BookClassAsync(Caller.Name(user), request.ClassId, request.Client, ct);
                return Results.Ok(result);
            })
            .Produces<StudioBookingResult>()
            .WithTags("StudioEndpoints");
    }
}

internal static class Caller
{
    /// <summary>The caller's eShop identity comes from the JWT, never from the request body.</summary>
    public static string Name(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new StudioException(401, "Sign in to use studio bookings.");
}
