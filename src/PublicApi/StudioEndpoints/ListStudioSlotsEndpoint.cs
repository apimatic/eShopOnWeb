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

public class ListStudioSlotsRequest : StudioRequest
{
    public int? SessionTypeId { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
}

/// <summary>
/// Lists the times a one-to-one session of a type can start on each day, whether or not a trainer is free.
/// </summary>
public class ListStudioSlotsEndpoint : IEndpoint<IResult, ListStudioSlotsRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService studio, ClaimsPrincipal user, CancellationToken aborted) =>
            {
                using var budget = StudioRequest.Budget(aborted);
                var request = new ListStudioSlotsRequest { UserName = user.Identity?.Name ?? string.Empty, Ct = budget.Token, SessionTypeId = sessionTypeId, From = from, To = to };
                return await HandleAsync(request, studio);
            })
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListStudioSlotsRequest request, StudioService studio)
    {
        return Results.Ok(await studio.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.Ct));
    }
}
