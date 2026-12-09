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

/// <summary>
/// Lists the studio's classes shoppers can attend for a range of days
/// (no range: today and the following 7 days)
/// </summary>
public class ListClassesEndpoint : IEndpoint<IResult, StudioListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioListRequest { UserName = user.Identity?.Name ?? string.Empty, From = from, To = to, Cancel = ct }, studio);
            })
            .Produces<ListClassesResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioListRequest request, StudioService studio)
    {
        var response = await studio.ListClassesAsync(request.From, request.To, request.Cancel);
        return Results.Ok(response);
    }
}
