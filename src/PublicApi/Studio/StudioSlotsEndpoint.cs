using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Lists the times a session of one type can start on each day of a range
/// </summary>
public class StudioSlotsEndpoint : IEndpoint<IResult, StudioListSlotsRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            async (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
            {
                if (sessionTypeId is null || from is null || to is null)
                    throw StudioException.BadRequest("sessionTypeId, from and to are required.");
                return await HandleAsync(new StudioListSlotsRequest
                {
                    SessionTypeId = sessionTypeId.Value,
                    From = from.Value,
                    To = to.Value,
                    Cancellation = ct
                }, service);
            })
            .Produces<StudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioListSlotsRequest request, StudioService service)
    {
        var response = await service.ListSlots(request.SessionTypeId, request.From, request.To, request.Cancellation);
        return Results.Ok(response);
    }
}
