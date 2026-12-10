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
/// Lists the times a session of a type can start on each day between two dates, whether or not a trainer is free.
/// </summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, ClaimsPrincipal principal, StudioService studio, int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                await StudioEndpointSupport.RunForUserAsync(http, principal, studio, async _ =>
                    Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, http.RequestAborted))))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}
