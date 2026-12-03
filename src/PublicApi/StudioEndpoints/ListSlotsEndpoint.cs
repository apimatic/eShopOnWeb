using System;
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
/// Lists the times a one-to-one session can start, day by day
/// </summary>
public class ListSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                return await StudioEndpointHelper.RunAsync(ct, async token =>
                {
                    var response = await studio.ListSlotsAsync(sessionTypeId ?? 0, from, to, Guid.NewGuid(), token);
                    return Results.Ok(response);
                });
            })
            .Produces<StudioSlotListResponse>(200)
            .WithTags("StudioEndpoints");
    }
}
