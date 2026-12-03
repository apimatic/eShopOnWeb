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

/// <summary>Front-desk view of every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(studio, ct);
            })
            .Produces<ListTrainersResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioService studio) => HandleAsync(studio, CancellationToken.None);

    public async Task<IResult> HandleAsync(StudioService studio, CancellationToken ct)
    {
        var list = await studio.ListTrainersAsync(ct);
        return Results.Ok(new ListTrainersResponse(Guid.NewGuid())
        {
            Trainers = list.Trainers,
            TotalResults = list.TotalResults,
            Truncated = list.Truncated,
        });
    }
}

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint<IResult, AdminBookClassRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassRequest request, StudioService studio) =>
            {
                return await HandleAsync(request, studio);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminBookClassRequest request, StudioService studio)
    {
        if (string.IsNullOrWhiteSpace(request.Shopper)) throw new StudioException(400, "shopper is required.");
        if (request.ClassId <= 0) throw new StudioException(400, "classId is required.");
        var outcome = await studio.AdminBookClassAsync(request.Shopper, request.ClassId, CancellationToken.None);
        return StudioReplies.Booking(Guid.NewGuid(), outcome);
    }
}
