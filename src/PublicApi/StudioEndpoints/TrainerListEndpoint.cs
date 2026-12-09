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

public class TrainerListResponse
{
    public System.Collections.Generic.IReadOnlyList<TrainerDto> Trainers { get; set; } = [];
    public bool IsComplete { get; set; }
}

public record TrainerListRequest(CancellationToken Ct);

/// <summary>Front-desk view of every trainer with all their contact details.</summary>
public class TrainerListEndpoint : IEndpoint<IResult, TrainerListRequest, StudioQueryService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (StudioQueryService queries, CancellationToken ct) =>
            {
                return await HandleAsync(new TrainerListRequest(ct), queries);
            })
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(TrainerListRequest request, StudioQueryService queries)
    {
        using var budget = StudioEndpointSupport.Budget(request.Ct);
        var (trainers, complete) = await queries.TrainersAsync(budget.Token);
        return Results.Ok(new TrainerListResponse { Trainers = trainers, IsComplete = complete });
    }
}
