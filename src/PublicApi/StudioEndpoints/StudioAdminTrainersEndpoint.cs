using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists every trainer with their contact details (administrators only).
/// </summary>
public class StudioAdminTrainersEndpoint : IEndpoint<IResult, StudioAdminTrainersRequest, StudioGateway>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioGateway gateway) =>
            {
                return await HandleAsync(new StudioAdminTrainersRequest(), gateway);
            })
            .Produces<StudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAdminTrainersRequest request, StudioGateway gateway)
    {
        var (trainers, truncated) = await gateway.GetTrainersAsync(default);
        var response = new StudioTrainersResponse(request.CorrelationId())
        {
            Truncated = truncated
        };
        response.Trainers.AddRange(trainers);
        return Results.Ok(response);
    }
}

public class StudioAdminTrainersRequest : BaseRequest
{
}
