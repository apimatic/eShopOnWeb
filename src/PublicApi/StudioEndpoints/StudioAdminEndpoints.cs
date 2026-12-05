using System;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Front desk: every trainer with all their contact details</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, CancellationToken ct) =>
            {
                using var budget = MindbodyGateway.StartBudget(ct);
                try
                {
                    var response = new ListStudioTrainersResponse(Guid.NewGuid());
                    response.Trainers.AddRange(await studio.ListTrainersAsync(budget.Token));
                    return Results.Ok(response);
                }
                catch (StudioException ex) { return StudioResults.Failure(ex); }
            })
            .Produces<ListStudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: place a shopper in any class in the timetable</summary>
public class StudioAdminClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
            {
                using var budget = MindbodyGateway.StartBudget(ct);
                try { return Results.Ok(await studio.AdminBookClassAsync(request, budget.Token)); }
                catch (StudioException ex) { return StudioResults.Failure(ex); }
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
