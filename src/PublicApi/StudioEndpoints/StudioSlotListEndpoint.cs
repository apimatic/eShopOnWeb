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

/// <summary>Lists the times a session of a type can start on each day between two dates.</summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, StudioSlotListEndpoint.Request, StudioService>
{
    public record Request(int SessionTypeId, DateOnly From, DateOnly To, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
            {
                if (sessionTypeId is null or <= 0) throw new StudioException(400, "sessionTypeId is required.");
                if (from is null || to is null) throw new StudioException(400, "Both 'from' and 'to' dates are required.");
                return await HandleAsync(new Request(sessionTypeId.Value, from.Value, to.Value, ct), service);
            })
            .Produces<StudioSlotDto[]>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Request request, StudioService service) =>
        Results.Ok(await service.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Ct));
}
