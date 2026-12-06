using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ListStudioSlotsRequest : BaseRequest
{
    public int? SessionTypeId { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Lists the times a session of a type can start on each day between two dates, whether or not a trainer is free
/// </summary>
public class ListStudioSlotsEndpoint : IEndpoint<IResult, ListStudioSlotsRequest, StudioCatalog>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioCatalog catalog, CancellationToken ct) =>
            {
                return await HandleAsync(new ListStudioSlotsRequest { SessionTypeId = sessionTypeId, From = from, To = to, Cancellation = ct }, catalog);
            })
            .Produces<ListStudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListStudioSlotsRequest request, StudioCatalog catalog)
    {
        var from = StudioCatalog.ParseDate(request.From, "from");
        var to = StudioCatalog.ParseDate(request.To, "to");
        return Results.Ok(await catalog.ListSlots(request.CorrelationId(), request.SessionTypeId, from, to, request.Cancellation));
    }
}
