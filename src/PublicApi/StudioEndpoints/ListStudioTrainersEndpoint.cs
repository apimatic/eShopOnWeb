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

public class ListStudioTrainersRequest : StudioRequest
{
}

/// <summary>
/// Lists every trainer with all contact details (front desk).
/// </summary>
public class ListStudioTrainersEndpoint : IEndpoint<IResult, ListStudioTrainersRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, ClaimsPrincipal user, CancellationToken aborted) =>
            {
                using var budget = StudioRequest.Budget(aborted);
                var request = new ListStudioTrainersRequest { UserName = user.Identity?.Name ?? string.Empty, Ct = budget.Token };
                return await HandleAsync(request, studio);
            })
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ListStudioTrainersRequest request, StudioService studio)
    {
        return Results.Ok(await studio.ListTrainersAsync(request.Ct));
    }
}
