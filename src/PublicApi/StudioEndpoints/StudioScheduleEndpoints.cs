using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Lists the studio's classes a shopper can attend for a range of days (default: today and the next 7 days).
/// </summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                DateOnly? from, DateOnly? to, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                StudioScheduleService schedule, StudioClientService clients, CancellationToken requestAborted) =>
            {
                using var cts = StudioEndpointSupport.WithBudget(requestAborted);
                var user = await StudioEndpointSupport.CurrentUserAsync(principal, users);
                var clientId = await clients.FindClientIdAsync(user.Id, cts.Token); // lets the studio say what this client can book
                var list = await schedule.ListClassesAsync(from, to, clientId, cts.Token);
                return Results.Ok(list);
            })
            .Produces<StudioClassList>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// Lists the times a session of one type can start on each day between two dates, whether or not a trainer is free.
/// </summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                int? sessionTypeId, DateOnly? from, DateOnly? to, StudioScheduleService schedule, CancellationToken requestAborted) =>
            {
                if (sessionTypeId is null || from is null || to is null)
                    throw StudioException.BadRequest("sessionTypeId, from and to are required.");
                using var cts = StudioEndpointSupport.WithBudget(requestAborted);
                var list = await schedule.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, cts.Token);
                return Results.Ok(list);
            })
            .Produces<StudioSlotList>()
            .WithTags("StudioEndpoints");
    }
}
