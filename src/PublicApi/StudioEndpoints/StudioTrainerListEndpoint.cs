using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioTrainerListRequest(bool IncludeInactive, CancellationToken Ct);

/// <summary>Lists every trainer with all contact details (front desk only).</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, StudioTrainerListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (bool? includeInactive, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioTrainerListRequest(includeInactive ?? false, ct), service))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioTrainerListRequest request, StudioService service) =>
        Results.Ok(await service.ListTrainersAsync(request.IncludeInactive, request.Ct));
}
