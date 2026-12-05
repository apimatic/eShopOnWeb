using System;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Lists the studio's classes a shopper can attend (default: today and the next 7 days).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (DateOnly? from, DateOnly? to, StudioCatalog catalog, CancellationToken ct) =>
                StudioHttp.RunAsync(ct, async c => Results.Ok(await catalog.ListClassesAsync(from, to, Guid.NewGuid(), c))))
            .Produces<ListStudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of one type can start on each day of a range, free trainer or not.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioCatalog catalog, CancellationToken ct) =>
                StudioHttp.RunAsync(ct, async c =>
                {
                    if (sessionTypeId is null || from is null || to is null)
                        throw new StudioException(400, "'sessionTypeId', 'from' and 'to' are required.");
                    return Results.Ok(await catalog.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, Guid.NewGuid(), c));
                }))
            .Produces<ListStudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk view of every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (StudioCatalog catalog, CancellationToken ct) =>
                StudioHttp.RunAsync(ct, async c => Results.Ok(await catalog.ListTrainersAsync(Guid.NewGuid(), c))))
            .Produces<ListStudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}
