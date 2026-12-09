using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Lists the times a one-to-one session of a type can start on each day of a range.
/// </summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, HttpContext http, MindbodyGateway mb, StudioScheduleService schedule) =>
        {
            return await StudioEndpoint.RunAsync(http, mb, write: false, async ct => Results.Ok(await schedule.ListSlotsAsync(sessionTypeId ?? throw new StudioException(400, "sessionTypeId is required."), from ?? throw new StudioException(400, "from is required."), to ?? throw new StudioException(400, "to is required."), ct)));
        })
            .WithTags("StudioEndpoints");
    }
}
