using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ListStudioClassesRequest : BaseRequest
{
    public string? From { get; init; }
    public string? To { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Lists the classes shoppers can attend; no range means today and the following 7 days
/// </summary>
public class ListStudioClassesEndpoint : IEndpoint<IResult, ListStudioClassesRequest, StudioCatalog>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioCatalog catalog, CancellationToken ct) =>
            {
                return await HandleAsync(new ListStudioClassesRequest { From = from, To = to, Cancellation = ct }, catalog);
            })
            .Produces<ListStudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListStudioClassesRequest request, StudioCatalog catalog)
    {
        var from = StudioCatalog.ParseDate(request.From, "from");
        var to = StudioCatalog.ParseDate(request.To, "to");
        return Results.Ok(await catalog.ListClasses(request.CorrelationId(), from, to, request.Cancellation));
    }
}
