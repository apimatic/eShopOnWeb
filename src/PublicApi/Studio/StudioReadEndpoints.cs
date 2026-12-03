using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>GET /api/studio/classes</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, HttpContext http, StudioCatalogService catalog) =>
                await StudioEndpointHelpers.Run(http, async ct => Results.Ok(await catalog.Classes(from, to, ct))))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/slots</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, HttpContext http, StudioCatalogService catalog) =>
                await StudioEndpointHelpers.Run(http, async ct => Results.Ok(await catalog.Slots(sessionTypeId, from, to, ct))))
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>GET /api/studio/admin/trainers (administrators only)</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, StudioCatalogService catalog) =>
                await StudioEndpointHelpers.Run(http, async ct => Results.Ok(await catalog.Trainers(ct))))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}
