using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioSlotListRequest(int SessionTypeId, DateOnly From, DateOnly To, CancellationToken Ct);

/// <summary>Lists every time a session of a type can start on each day, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, StudioSlotListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int sessionTypeId, DateOnly from, DateOnly to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioSlotListRequest(sessionTypeId, from, to, ct), service))
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioSlotListRequest request, StudioService service) =>
        Results.Ok(await service.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Ct));
}
