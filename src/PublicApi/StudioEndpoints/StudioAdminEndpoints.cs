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

public record StudioTrainersRequest(CancellationToken Aborted);

/// <summary>Front-desk view of every trainer with all their contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint<IResult, StudioTrainersRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService studio, CancellationToken ct) => await HandleAsync(new StudioTrainersRequest(ct), studio))
            .Produces<TrainerListDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioTrainersRequest request, StudioService studio) =>
        StudioResults.Run(() => studio.ListTrainersAsync(request.Aborted));
}

public record StudioAdminBookingRequest(AdminClassBookingBody Body, CancellationToken Aborted);

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint<IResult, StudioAdminBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingBody body, StudioService studio, CancellationToken ct) =>
                await HandleAsync(new StudioAdminBookingRequest(body, ct), studio))
            .Produces<BookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(StudioAdminBookingRequest request, StudioService studio)
    {
        if (string.IsNullOrWhiteSpace(request.Body.Shopper))
            return Task.FromResult(StudioResults.Fail(400, "'shopper' (the eShop username) is required."));
        if (request.Body.ClassId is null)
            return Task.FromResult(StudioResults.Fail(400, "'classId' is required."));
        return StudioResults.Run(() => studio.BookClassForShopperAsync(request.Body.Shopper!, request.Body.ClassId.Value, request.Aborted));
    }
}
