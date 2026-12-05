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
/// Lists the times a session of a type can start on each day between two dates,
/// whether or not a trainer is free then.
/// </summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                var result = await studio.ListSlotsAsync(StudioRequestHelpers.ParseInt(sessionTypeId, "sessionTypeId"),
                    StudioRequestHelpers.ParseDate(from, "from"), StudioRequestHelpers.ParseDate(to, "to"), ct);
                return Results.Ok(result);
            })
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}
