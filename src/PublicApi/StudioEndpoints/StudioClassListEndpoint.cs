using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the studio's classes a shopper can attend for a range of days (default: today and the following 7 days).
/// </summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal principal, StudioService studio, DateOnly? from, DateOnly? to) =>
                await StudioEndpointSupport.RunForUserAsync(http, principal, studio, async user =>
                    Results.Ok(await studio.ListClassesAsync(user, from, to, http.RequestAborted))))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}
