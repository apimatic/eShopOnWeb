using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the times a session type can start on each day in a date range.
/// </summary>
public class StudioSlotsEndpoint : IEndpoint<IResult, StudioSlotsRequest, StudioGateway>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioGateway gateway) =>
            {
                return await HandleAsync(new StudioSlotsRequest
                {
                    SessionTypeId = sessionTypeId ?? 0,
                    From = from,
                    To = to
                }, gateway);
            })
            .Produces<StudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioSlotsRequest request, StudioGateway gateway)
    {
        if (request.SessionTypeId <= 0)
        {
            throw new StudioException(400, "sessionTypeId is required.");
        }

        if (request.From is null || request.To is null)
        {
            throw new StudioException(400, "'from' and 'to' dates are required.");
        }

        var from = request.From.Value;
        var to = request.To.Value;
        if (to < from)
        {
            throw new StudioException(400, "'to' must be on or after 'from'.");
        }

        if (to.DayNumber - from.DayNumber > 366)
        {
            throw new StudioException(400, "The date range cannot exceed 366 days.");
        }

        var (slots, sessionTypeName, truncated) =
            await gateway.GetSlotsAsync(request.SessionTypeId, from, to, default);

        var response = new StudioSlotsResponse(request.CorrelationId())
        {
            SessionTypeId = request.SessionTypeId,
            SessionTypeName = sessionTypeName,
            Truncated = truncated
        };
        response.Slots.AddRange(slots);
        return Results.Ok(response);
    }
}
