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
/// Lists the times a one-to-one session can start
/// </summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int sessionTypeId, DateOnly from, DateOnly to, StudioService studio, CancellationToken ct) =>
            {
                return Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct));
            })
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}
