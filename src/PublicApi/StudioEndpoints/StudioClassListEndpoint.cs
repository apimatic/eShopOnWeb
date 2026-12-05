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
/// Lists the studio classes a shopper can attend for a range of days (default: today and the next 7 days).
/// </summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, string? offset, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var result = await studio.ListClassesAsync(StudioRequestHelpers.Username(user),
                    StudioRequestHelpers.ParseDate(from, "from"), StudioRequestHelpers.ParseDate(to, "to"),
                    StudioRequestHelpers.ParseInt(offset, "offset"), ct);
                return Results.Ok(result);
            })
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}
