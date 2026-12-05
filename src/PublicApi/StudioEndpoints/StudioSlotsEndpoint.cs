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

public record StudioSlotsRequest(int? SessionTypeId, string? From, string? To, CancellationToken Aborted);

/// <summary>Lists, for a session type, the times a session can start on each day between two dates.</summary>
public class StudioSlotsEndpoint : IEndpoint<IResult, StudioSlotsRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioSlotsRequest(sessionTypeId, from, to, ct), studio))
            .Produces<SlotListDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioSlotsRequest request, StudioService studio) =>
        StudioResults.Run(() => studio.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Aborted));
}
