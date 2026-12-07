using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the studio classes a shopper can attend.
/// </summary>
public class StudioClassesEndpoint : IEndpoint<IResult, StudioClassesRequest, StudioGateway>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioGateway gateway, CatalogContext db, HttpContext http) =>
            {
                var username = http.User.FindFirst(ClaimTypes.Name)?.Value;
                if (string.IsNullOrWhiteSpace(username))
                {
                    return Results.Unauthorized();
                }

                var clientId = await db.StudioClientLinks
                    .AsNoTracking()
                    .Where(link => link.Username == username)
                    .Select(link => link.ClientId)
                    .FirstOrDefaultAsync();

                return await HandleAsync(new StudioClassesRequest
                {
                    From = from,
                    To = to,
                    Username = username,
                    ClientId = clientId
                }, gateway);
            })
            .Produces<StudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioClassesRequest request, StudioGateway gateway)
    {
        var timeZone = await gateway.GetSiteTimeZoneAsync(default);
        var today = DateOnly.FromDateTime(StudioTime.ToZone(DateTimeOffset.UtcNow, timeZone).DateTime);
        var from = request.From ?? today;
        var to = request.To ?? from.AddDays(7);

        if (to < from)
        {
            throw new StudioException(400, "'to' must be on or after 'from'.");
        }

        if (to.DayNumber - from.DayNumber > 366)
        {
            throw new StudioException(400, "The date range cannot exceed 366 days.");
        }

        var (items, truncated) = await gateway.GetClassesAsync(from, to, request.ClientId, default);
        var response = new StudioClassesResponse(request.CorrelationId())
        {
            Truncated = truncated
        };
        response.Classes.AddRange(items);
        return Results.Ok(response);
    }
}
