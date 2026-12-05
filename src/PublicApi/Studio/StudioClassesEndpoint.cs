using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Lists the studio's classes a shopper can attend for a range of days
/// </summary>
public class StudioClassesEndpoint : IEndpoint<IResult, StudioListClassesRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            async (DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioListClassesRequest { From = from, To = to, Cancellation = ct }, service);
            })
            .Produces<StudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioListClassesRequest request, StudioService service)
    {
        var response = await service.ListClasses(request.From, request.To, request.Cancellation);
        return Results.Ok(response);
    }
}
