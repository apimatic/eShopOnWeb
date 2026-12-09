using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the times a one-to-one session of a session type can start on each day between two dates,
/// whether or not a trainer is free then
/// </summary>
public class SlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio) =>
            {
                if (sessionTypeId is null) throw new StudioException(400, "sessionTypeId is required.");
                var f = StudioEndpointHelpers.ParseDate(from, "from") ?? throw new StudioException(400, "'from' is required.");
                var t = StudioEndpointHelpers.ParseDate(to, "to") ?? throw new StudioException(400, "'to' is required.");
                return Results.Ok(await studio.ListSlotsAsync(sessionTypeId.Value, f, t));
            })
            .WithTags("StudioEndpoints");
    }
}
