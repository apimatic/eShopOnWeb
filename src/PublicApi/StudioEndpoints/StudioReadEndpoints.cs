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

/// <summary>Lists the studio classes a shopper can attend, for a range of days (default: today and the next 7 days).</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioCatalogService catalog, CancellationToken ct) =>
            {
                var page = await StudioEndpointHelper.RunAsync(ct, c => catalog.GetClassesAsync(from, to, c));
                return Results.Ok(page);
            })
            .Produces<ClassPage>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of a type can start on each day between two dates, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioCatalogService catalog, CancellationToken ct) =>
            {
                if (sessionTypeId is null) throw StudioException.BadRequest("sessionTypeId is required.");
                if (from is null || to is null) throw StudioException.BadRequest("from and to are required.");
                var page = await StudioEndpointHelper.RunAsync(ct, c => catalog.GetSlotsAsync(sessionTypeId.Value, from.Value, to.Value, c));
                return Results.Ok(page);
            })
            .Produces<SlotPage>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (bool? includeInactive, StudioCatalogService catalog, CancellationToken ct) =>
            {
                var page = await StudioEndpointHelper.RunAsync(ct, c => catalog.GetTrainersAsync(includeInactive ?? false, c));
                return Results.Ok(page);
            })
            .Produces<TrainerPage>()
            .WithTags("StudioEndpoints");
    }
}
