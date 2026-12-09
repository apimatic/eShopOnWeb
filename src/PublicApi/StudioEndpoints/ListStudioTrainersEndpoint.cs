using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class ListStudioTrainersRequest : BaseRequest
{
}

/// <summary>
/// Lists every trainer with all their contact details (front desk)
/// </summary>
public class ListStudioTrainersEndpoint : IEndpoint<IResult, ListStudioTrainersRequest, StudioCatalogService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioCatalogService catalog) =>
            {
                return await HandleAsync(new ListStudioTrainersRequest(), catalog);
            })
            .Produces<StudioListResponse<StudioTrainerDto>>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListStudioTrainersRequest request, StudioCatalogService catalog) =>
        StudioResults.RunAsync(async () => Results.Ok(await catalog.ListTrainersAsync(request.CorrelationId())));
}
