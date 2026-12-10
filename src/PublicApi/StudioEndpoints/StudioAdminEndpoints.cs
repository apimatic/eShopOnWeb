using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Front-desk operators see every trainer with all their contact details.
/// </summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, StudioService studio) =>
                await StudioEndpointSupport.RunAsync(http, async () =>
                    Results.Ok(await studio.ListTrainersAsync(http.RequestAborted))))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>
/// A front-desk operator places a shopper in any class in the timetable.
/// </summary>
public class StudioAdminClassBookingCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, StudioService studio, AdminClassBookingRequest request) =>
                await StudioEndpointSupport.RunAsync(http, async () =>
                {
                    var (booking, replay) = await studio.BookClassForShopperAsync(request, http.RequestAborted);
                    return replay ? Results.Ok(booking) : Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
                }))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
