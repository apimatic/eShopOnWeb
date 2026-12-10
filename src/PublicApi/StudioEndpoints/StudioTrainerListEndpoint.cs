using System;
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

public record StudioTrainerListRequest(CancellationToken Ct);

/// <summary>
/// Lists every trainer with all their contact details (front desk)
/// </summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, StudioTrainerListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioTrainerListRequest(ct), studio);
            })
            .Produces<StudioTrainerList>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioTrainerListRequest request, StudioService studio)
    {
        return Results.Ok(await studio.ListTrainersAsync(request.Ct));
    }
}
