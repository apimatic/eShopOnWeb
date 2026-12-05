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
/// Lists the classes a shopper can attend (today and the next 7 days unless a range is given)
/// </summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var correlationId = Guid.NewGuid();
                var userName = user.Identity?.Name;
                if (string.IsNullOrEmpty(userName)) return Results.Unauthorized();
                return Results.Ok(await studio.Budgeted(c => studio.ListClassesAsync(from, to, userName, correlationId, c), ct));
            })
            .Produces<ListStudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}
