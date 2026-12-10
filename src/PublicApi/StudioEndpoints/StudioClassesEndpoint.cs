using System;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the studio classes a shopper can attend for a range of days (today and the next 7 by default)
/// </summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioCatalogService catalog, HttpContext http) =>
            {
                using var budget = StudioBudget.ForRead(http.RequestAborted);
                DateOnly? start = from is null ? null : StudioCatalogService.ParseDate(from, "from");
                DateOnly? end = to is null ? null : StudioCatalogService.ParseDate(to, "to");
                return Results.Ok(await catalog.ListClassesAsync(start, end, budget.Token));
            })
            .Produces<ListStudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Lists the times a session of a type can start on each day between two dates, whether or not a trainer is free
/// </summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioCatalogService catalog, HttpContext http) =>
            {
                if (sessionTypeId is null or <= 0 || string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                {
                    throw StudioException.BadRequest("'sessionTypeId', 'from' and 'to' are required.");
                }
                using var budget = StudioBudget.ForRead(http.RequestAborted);
                var result = await catalog.ListSlotsAsync(sessionTypeId.Value,
                    StudioCatalogService.ParseDate(from, "from"), StudioCatalogService.ParseDate(to, "to"), budget.Token);
                return Results.Ok(result);
            })
            .Produces<ListStudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}
