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

/// <summary>Front-desk operators see every trainer with their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, CancellationToken, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(ct, service);
            })
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancellationToken ct, StudioService service) =>
        Results.Ok(await service.ListTrainersAsync(ct));
}
