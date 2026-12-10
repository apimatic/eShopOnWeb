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

public record StudioSlotListRequest(int? SessionTypeId, string? From, string? To, CancellationToken Ct);

/// <summary>
/// Lists the times a session of a type can start on each day between two dates, whether or not a trainer is free
/// </summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, StudioSlotListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioSlotListRequest(sessionTypeId, from, to, ct), studio);
            })
            .Produces<StudioSlotList>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioSlotListRequest request, StudioService studio)
    {
        return Results.Ok(await studio.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Ct));
    }
}
