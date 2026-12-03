using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioClassListRequest(DateOnly? From, DateOnly? To, CancellationToken Ct);

/// <summary>Lists the classes a shopper can attend for a range of days (today and the next 7 when none is given).</summary>
public class StudioClassListEndpoint : IEndpoint<IResult, StudioClassListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioClassListRequest(from, to, ct), service))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioClassListRequest request, StudioService service) =>
        Results.Ok(await service.ListClassesAsync(request.From, request.To, request.Ct));
}
