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

public record StudioClassListRequest(string? From, string? To, CancellationToken Ct);

/// <summary>
/// Lists the classes a shopper can attend for a range of days (default: today and the next 7 days)
/// </summary>
public class StudioClassListEndpoint : IEndpoint<IResult, StudioClassListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioClassListRequest(from, to, ct), studio);
            })
            .Produces<StudioClassList>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioClassListRequest request, StudioService studio)
    {
        return Results.Ok(await studio.ListClassesAsync(request.From, request.To, request.Ct));
    }
}
