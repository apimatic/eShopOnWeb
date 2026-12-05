using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Lists the classes a shopper can attend over a range of days.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                var response = await studio.ListClassesAsync(StudioHelpers.ParseDate(from, "from"), StudioHelpers.ParseDate(to, "to"), ct);
                return Results.Ok(response);
            })
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start on each day of a range.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                if (sessionTypeId is null) throw new StudioException(400, "sessionTypeId is required.");
                var start = StudioHelpers.ParseDate(from, "from") ?? throw new StudioException(400, "'from' is required.");
                var end = StudioHelpers.ParseDate(to, "to") ?? throw new StudioException(400, "'to' is required.");
                return Results.Ok(await studio.ListSlotsAsync(sessionTypeId.Value, start, end, ct));
            })
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}
