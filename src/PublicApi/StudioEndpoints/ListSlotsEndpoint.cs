using System;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the times a one-to-one session of a type can start on each day of a range
/// </summary>
public class ListSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, HttpContext http, [FromQuery(Name = "sessionTypeId")] int sessionTypeId,
             [FromQuery(Name = "from")] DateOnly fromDate, [FromQuery(Name = "to")] DateOnly toDate) =>
            {
                return Results.Ok(await studio.ListSlots(sessionTypeId, fromDate, toDate, http.RequestAborted));
            })
            .Produces<ListSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}
