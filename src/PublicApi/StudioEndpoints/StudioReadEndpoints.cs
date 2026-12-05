using System;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Lists the studio's classes for a range of days (default: today and the next 7 days).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                string? from, string? to, StudioService studio, CancellationToken ct) =>
                StudioEndpointHelper.RunAsync(ct, async t => Results.Ok(await studio.ListClassesAsync(from, to, t))))
            .Produces<StudioClassList>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start on each day between two dates, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                int? sessionTypeId, string? from, string? to, StudioService studio, CancellationToken ct) =>
                StudioEndpointHelper.RunAsync(ct, async t => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, t))))
            .Produces<StudioSlotList>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk view of every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                StudioService studio, CancellationToken ct) =>
                StudioEndpointHelper.RunAsync(ct, async t => Results.Ok(await studio.ListTrainersAsync(t))))
            .Produces<StudioTrainerList>()
            .WithTags("StudioEndpoints");
    }
}
