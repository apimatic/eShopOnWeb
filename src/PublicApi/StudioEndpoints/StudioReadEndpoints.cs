using System;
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

/// <summary>
/// Lists the studio's classes a shopper can attend for a range of days (default: today and the next 7 days)
/// </summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioQueryService studio, CancellationToken ct) =>
            {
                var response = await studio.ListClassesAsync(from, to, Guid.NewGuid(), ct);
                return Results.Ok(response);
            })
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Lists the times a session of a type can start on each day between two dates
/// </summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioQueryService studio, CancellationToken ct) =>
            {
                var response = await studio.ListSlotsAsync(sessionTypeId, from, to, Guid.NewGuid(), ct);
                return Results.Ok(response);
            })
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Lists every trainer with all their contact details (front desk only)
/// </summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioQueryService studio, CancellationToken ct) =>
            {
                var response = await studio.ListTrainersAsync(Guid.NewGuid(), ct);
                return Results.Ok(response);
            })
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}
