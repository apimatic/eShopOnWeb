using System;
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
/// Lists the times a session of a type can start on each day between two dates, whether or not a trainer is free
/// </summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
            {
                if (sessionTypeId is null || from is null || to is null)
                    throw StudioException.BadRequest("sessionTypeId, from and to are required.");
                return await studio.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, ct);
            })
            .Produces<StudioSlotListResponse>()
            .WithTags(StudioEndpointSupport.TAG);
    }
}
