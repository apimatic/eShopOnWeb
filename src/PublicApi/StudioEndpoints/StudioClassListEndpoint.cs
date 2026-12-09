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

/// <summary>Lists the studio classes a shopper can attend for a range of days.</summary>
public class StudioClassListEndpoint : IEndpoint<IResult, StudioClassListEndpoint.Request, StudioService>
{
    public record Request(string? Identity, DateOnly? From, DateOnly? To, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new Request(user.Identity?.Name, from, to, ct), service);
            })
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Request request, StudioService service) =>
        Results.Ok(await service.ListClassesAsync(request.Identity, request.From, request.To, request.Ct));
}
