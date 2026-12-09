using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ListStudioClassesRequest : BaseRequest
{
    public ListStudioClassesRequest(string? from, string? to) { From = from; To = to; }
    public string? From { get; }
    public string? To { get; }
}

/// <summary>
/// Lists the classes a shopper can attend (default: today and the next 7 days)
/// </summary>
public class ListStudioClassesEndpoint : IEndpoint<IResult, ListStudioClassesRequest, StudioCatalogService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioCatalogService catalog) =>
            {
                return await HandleAsync(new ListStudioClassesRequest(from, to), catalog);
            })
            .Produces<StudioListResponse<StudioClassDto>>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListStudioClassesRequest request, StudioCatalogService catalog) =>
        StudioResults.RunAsync(async () =>
            Results.Ok(await catalog.ListClassesAsync(
                StudioResults.ParseDay(request.From, "from"), StudioResults.ParseDay(request.To, "to"), request.CorrelationId())));
}
