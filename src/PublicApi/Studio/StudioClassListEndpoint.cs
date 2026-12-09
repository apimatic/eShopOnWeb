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
/// Lists the studio classes shoppers can attend (default: today and the next 7 days).
/// </summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, HttpContext http, MindbodyGateway mb, StudioScheduleService schedule) =>
        {
            return await StudioEndpoint.RunAsync(http, mb, write: false, async ct => Results.Ok(await schedule.ListClassesAsync(from, to, ct)));
        })
            .WithTags("StudioEndpoints");
    }
}
