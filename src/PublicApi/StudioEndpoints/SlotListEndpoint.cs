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

public class SlotListResponse
{
    public System.Collections.Generic.IReadOnlyList<SlotDto> Slots { get; set; } = [];
    public bool IsComplete { get; set; } = true;
}

public record SlotListRequest(int SessionTypeId, string? From, string? To, CancellationToken Ct);

/// <summary>Lists the times a session of a type can start on each day of a range, free trainer or not.</summary>
public class SlotListEndpoint : IEndpoint<IResult, SlotListRequest, StudioQueryService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int? sessionTypeId, string? from, string? to, StudioQueryService queries, CancellationToken ct) =>
            {
                if (sessionTypeId == null)
                    throw new StudioException(400, "sessionTypeId is required.");
                return await HandleAsync(new SlotListRequest(sessionTypeId.Value, from, to, ct), queries);
            })
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(SlotListRequest request, StudioQueryService queries)
    {
        using var budget = StudioEndpointSupport.Budget(request.Ct);
        var slots = await queries.SlotsAsync(request.SessionTypeId, request.From, request.To, budget.Token);
        return Results.Ok(new SlotListResponse { Slots = slots });
    }
}
