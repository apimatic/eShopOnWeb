using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Lists every trainer with all contact details (front desk only)
/// </summary>
public class StudioTrainersEndpoint : IEndpoint<IResult, StudioRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioRequest { Cancellation = ct }, service);
            })
            .Produces<StudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioRequest request, StudioService service)
    {
        var response = await service.ListTrainers(request.Cancellation);
        return Results.Ok(response);
    }
}
