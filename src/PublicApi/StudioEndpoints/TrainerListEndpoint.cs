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

public class TrainerListRequest : BaseRequest
{
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Front-desk view of every trainer with all their contact details (administrators only).
/// </summary>
public class TrainerListEndpoint : IEndpoint<IResult, TrainerListRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new TrainerListRequest { Cancellation = ct }, service);
            })
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(TrainerListRequest request, StudioService service) =>
        Results.Ok(await service.ListTrainersAsync(request.Cancellation));
}
