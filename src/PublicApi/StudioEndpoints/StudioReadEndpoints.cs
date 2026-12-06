using System;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Lists the studio's classes shoppers can attend (default: today and the next 7 days).</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListClassesAsync(StudioIdentity.NewCorrelationId(), from, to, ct)))
            .Produces<StudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start on each day of a range, whether or not a trainer is free.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int sessionTypeId, DateOnly from, DateOnly to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListSlotsAsync(StudioIdentity.NewCorrelationId(), sessionTypeId, from, to, ct)))
            .Produces<StudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk operators see every trainer with all their contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListTrainersAsync(StudioIdentity.NewCorrelationId(), ct)))
            .Produces<StudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}
