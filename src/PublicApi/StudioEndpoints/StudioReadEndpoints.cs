using System;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Lists the classes shoppers can attend for a range of days (default: today and the next 7 days).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (DateOnly? from, DateOnly? to, HttpContext http, StudioService studio) =>
                StudioEndpointSupport.Run(http, async budget => Results.Ok(await studio.ListClasses(from, to, budget.Work))))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session type can start on each day between two dates.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int? sessionTypeId, DateOnly? from, DateOnly? to, HttpContext http, StudioService studio) =>
                StudioEndpointSupport.Run(http, async budget =>
                {
                    if (sessionTypeId is null || from is null || to is null)
                        return StudioEndpointSupport.Problem(400, "invalid_request", "sessionTypeId, from and to are required.");
                    return Results.Ok(await studio.ListSlots(sessionTypeId.Value, from.Value, to.Value, budget.Work));
                }))
            .Produces<StudioSlotDto[]>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio) =>
                StudioEndpointSupport.Run(http, async budget => Results.Ok(await studio.ListTrainers(budget.Work))))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}
