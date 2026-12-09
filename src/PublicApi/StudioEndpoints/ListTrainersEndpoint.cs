using System.Security.Claims;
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

/// <summary>Lists every trainer with all their contact details (front desk)</summary>
public class ListTrainersEndpoint : IEndpoint<IResult, StudioRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioRequest { UserName = user.Identity?.Name ?? string.Empty, Cancel = ct }, studio);
            })
            .Produces<ListTrainersResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioRequest request, StudioService studio)
    {
        var response = await studio.ListTrainersAsync(request.Cancel);
        return Results.Ok(response);
    }
}
