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

public class ListStudioClassesRequest : StudioRequest
{
    public string? From { get; init; }
    public string? To { get; init; }
}

/// <summary>
/// Lists the studio classes a shopper can attend for a range of days.
/// </summary>
public class ListStudioClassesEndpoint : IEndpoint<IResult, ListStudioClassesRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService studio, ClaimsPrincipal user, CancellationToken aborted) =>
            {
                using var budget = StudioRequest.Budget(aborted);
                var request = new ListStudioClassesRequest { UserName = user.Identity?.Name ?? string.Empty, Ct = budget.Token, From = from, To = to };
                return await HandleAsync(request, studio);
            })
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListStudioClassesRequest request, StudioService studio)
    {
        return Results.Ok(await studio.ListClassesAsync(request.From, request.To, request.UserName, request.Ct));
    }
}
