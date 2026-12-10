using System;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Lists the studio's classes a shopper can attend (default: today and the next 7 days).</summary>
public class ListClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string? from, string? to,
                    HttpContext http, StudioService studio) =>
                    StudioCall.Read(http, ct => studio.ListClasses(from, to, Guid.NewGuid(), ct)))
            .Produces<ListClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a one-to-one session of a type can start, day by day.</summary>
public class ListSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (int? sessionTypeId, string? from,
                    string? to, HttpContext http, StudioService studio) =>
                    StudioCall.Read(http, ct => studio.ListSlots(sessionTypeId, from, to, Guid.NewGuid(), ct)))
            .Produces<ListSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front-desk view of every trainer with all contact details.</summary>
public class ListTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio) =>
                    StudioCall.Read(http, ct => studio.ListTrainers(Guid.NewGuid(), ct)))
            .Produces<ListTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}
