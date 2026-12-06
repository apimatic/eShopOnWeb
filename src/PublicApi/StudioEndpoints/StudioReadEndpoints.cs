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

/// <summary>Lists the studio's classes the shopper can attend.</summary>
public class StudioClassListEndpoint  : IEndpoint
{
    public record Query(DateOnly? From, DateOnly? To, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioCatalog catalog, StudioGateway gateway, CancellationToken ct) =>
                await HandleAsync(new Query(from, to, ct), catalog, gateway))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Query q, StudioCatalog catalog, StudioGateway gateway)
        => Results.Ok(await gateway.BoundedAsync(ct => catalog.ListClassesAsync(q.From, q.To, ct), q.Ct));
}

/// <summary>Lists the times a session of a type can start, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint  : IEndpoint
{
    public record Query(int SessionTypeId, DateOnly From, DateOnly To, CancellationToken Ct);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int sessionTypeId, DateOnly from, DateOnly to, StudioCatalog catalog, StudioGateway gateway, CancellationToken ct) =>
                await HandleAsync(new Query(sessionTypeId, from, to, ct), catalog, gateway))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(Query q, StudioCatalog catalog, StudioGateway gateway)
        => Results.Ok(await gateway.BoundedAsync(ct => catalog.ListSlotsAsync(q.SessionTypeId, q.From, q.To, ct), q.Ct));
}

/// <summary>Front-desk view of every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint  : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioCatalog catalog, StudioGateway gateway, CancellationToken ct) =>
                await HandleAsync(ct, catalog, gateway))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancellationToken ct, StudioCatalog catalog, StudioGateway gateway)
        => Results.Ok(await gateway.BoundedAsync(c => catalog.ListTrainersAsync(c), ct));
}
