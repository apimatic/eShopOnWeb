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

public record StudioClassesRequest(string? From, string? To, CancellationToken Aborted);

/// <summary>Lists the studio classes a shopper can attend for a range of days (default: today + 7 days).</summary>
public class StudioClassesEndpoint : IEndpoint<IResult, StudioClassesRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioClassesRequest(from, to, ct), studio))
            .Produces<ClassListDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioClassesRequest request, StudioService studio) =>
        StudioResults.Run(() => studio.ListClassesAsync(request.From, request.To, request.Aborted));
}
