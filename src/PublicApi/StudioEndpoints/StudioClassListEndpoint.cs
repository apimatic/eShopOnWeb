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
/// Lists the classes a shopper can attend for a range of days (today and the next 7 days by default)
/// </summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var classes = await studio.ListClassesAsync(from, to, user.Identity?.Name, ct);
                return Results.Ok(classes);
            })
            .Produces<System.Collections.Generic.IReadOnlyList<StudioClassItem>>()
            .WithTags("StudioEndpoints");
    }
}
