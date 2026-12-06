using System;
using System.Threading;
using System.Threading.Tasks;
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
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, StudioCatalogService catalog, MindbodyGateway gateway, HttpContext http) =>
                await HandleAsync((from, to), catalog, gateway, http))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }

    private static async Task<IResult> HandleAsync((DateOnly? From, DateOnly? To) request, StudioCatalogService catalog, MindbodyGateway gateway, HttpContext http)
    {
        var result = await gateway.BoundedAsync(ct => catalog.ListClassesAsync(request.From, request.To, ct), http.RequestAborted);
        return Results.Ok(result);
    }
}

/// <summary>Lists the times a session of a type can start, per day, whether or not a trainer is free.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioCatalogService catalog, MindbodyGateway gateway, HttpContext http) =>
            {
                if (sessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
                if (from is null || to is null) throw StudioException.BadRequest("'from' and 'to' dates are required.");
                return await HandleAsync((sessionTypeId.Value, from.Value, to.Value), catalog, gateway, http);
            })
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }

    private static async Task<IResult> HandleAsync((int SessionTypeId, DateOnly From, DateOnly To) request, StudioCatalogService catalog, MindbodyGateway gateway, HttpContext http)
    {
        var result = await gateway.BoundedAsync(ct => catalog.ListSlotsAsync(request.SessionTypeId, request.From, request.To, ct), http.RequestAborted);
        return Results.Ok(result);
    }
}

/// <summary>Front-desk view of every trainer with all contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioCatalogService catalog, MindbodyGateway gateway, HttpContext http) =>
                await HandleAsync(catalog, gateway, http))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }

    private static async Task<IResult> HandleAsync(StudioCatalogService catalog, MindbodyGateway gateway, HttpContext http)
    {
        var result = await gateway.BoundedAsync(ct => catalog.ListTrainersAsync(ct), http.RequestAborted);
        return Results.Ok(result);
    }
}
