using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ListStudioSlotsRequest : BaseRequest
{
    public ListStudioSlotsRequest(int? sessionTypeId, string? from, string? to) { SessionTypeId = sessionTypeId; From = from; To = to; }
    public int? SessionTypeId { get; }
    public string? From { get; }
    public string? To { get; }
}

/// <summary>
/// Lists the times a session of a type can start on each day between two dates
/// </summary>
public class ListStudioSlotsEndpoint : IEndpoint<IResult, ListStudioSlotsRequest, StudioCatalogService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioCatalogService catalog) =>
            {
                return await HandleAsync(new ListStudioSlotsRequest(sessionTypeId, from, to), catalog);
            })
            .Produces<StudioListResponse<StudioSlotDto>>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListStudioSlotsRequest request, StudioCatalogService catalog) =>
        StudioResults.RunAsync(async () =>
        {
            if (request.SessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
            var from = StudioResults.ParseDay(request.From, "from") ?? throw StudioException.BadRequest("'from' is required.");
            var to = StudioResults.ParseDay(request.To, "to") ?? throw StudioException.BadRequest("'to' is required.");
            return Results.Ok(await catalog.ListSlotsAsync(request.SessionTypeId.Value, from, to, request.CorrelationId()));
        });
}
