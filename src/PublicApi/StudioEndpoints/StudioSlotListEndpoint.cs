using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the times a one-to-one session of a type can start on each day between two dates
/// </summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int sessionTypeId, DateOnly? from, DateOnly? to, StudioService service, ILogger<StudioSlotListEndpoint> logger, CancellationToken ct) =>
            {
                return await StudioRun.ReadAsync(logger, ct, token => service.ListSlotsAsync(sessionTypeId, from, to, token));
            })
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}
