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

public class ListStudioTrainersRequest : BaseRequest
{
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Lists every trainer with all their contact details (front desk)
/// </summary>
public class ListStudioTrainersEndpoint : IEndpoint<IResult, ListStudioTrainersRequest, StudioCatalog>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioCatalog catalog, CancellationToken ct) =>
            {
                return await HandleAsync(new ListStudioTrainersRequest { Cancellation = ct }, catalog);
            })
            .Produces<ListStudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListStudioTrainersRequest request, StudioCatalog catalog)
    {
        return Results.Ok(await catalog.ListTrainers(request.CorrelationId(), request.Cancellation));
    }
}
