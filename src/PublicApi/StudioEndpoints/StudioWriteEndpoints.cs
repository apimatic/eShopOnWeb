using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A signed-in shopper books a place in a class. A repeat of the same request answers with the first answer.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, ClassBookingRequest request, StudioBookingService bookings) =>
                StudioEndpointRunner.RunAsync(http, async ct =>
                {
                    var shopper = StudioEndpointRunner.ShopperKey(http.User);
                    if (request?.ClassId is not { } classId)
                        throw StudioException.BadRequest("missing_class", "'classId' is required.");
                    var booking = await bookings.BookClassAsync(shopper, classId, false, request.HomeLocationId, request.Profile, ct);
                    return Results.Created($"api/studio/class-bookings/{booking.GetProperty("bookingId").GetInt64()}", booking);
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A signed-in shopper books a one-to-one session. A repeat of the same request answers with the first answer.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, AppointmentBookingRequest request, StudioBookingService bookings) =>
                StudioEndpointRunner.RunAsync(http, async ct =>
                {
                    var shopper = StudioEndpointRunner.ShopperKey(http.User);
                    if (request?.SessionTypeId is not { } sessionTypeId)
                        throw StudioException.BadRequest("missing_session_type", "'sessionTypeId' is required.");
                    if (request.LocationId is not { } locationId)
                        throw StudioException.BadRequest("missing_location", "'locationId' is required.");
                    if (request.StaffId is not { } staffId)
                        throw StudioException.BadRequest("missing_staff", "'staffId' is required.");
                    if (request.StartTime is not { } start)
                        throw StudioException.BadRequest("missing_start_time", "'startTime' is required (ISO-8601 with a UTC offset).");
                    var booking = await bookings.BookAppointmentAsync(shopper, sessionTypeId, locationId, staffId, start,
                        request.HomeLocationId, request.Profile, ct);
                    return Results.Created($"api/studio/appointment-bookings/{booking.GetProperty("bookingId").GetInt64()}", booking);
                }))
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, long bookingId, StudioCancelService cancel) =>
                StudioEndpointRunner.RunAsync(http, async ct =>
                    Results.Ok(await cancel.CancelClassAsync(StudioEndpointRunner.ShopperKey(http.User), bookingId, ct))))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, long bookingId, StudioCancelService cancel) =>
                StudioEndpointRunner.RunAsync(http, async ct =>
                    Results.Ok(await cancel.CancelAppointmentAsync(StudioEndpointRunner.ShopperKey(http.User), bookingId, ct))))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, AdminClassBookingRequest request, StudioBookingService bookings) =>
                StudioEndpointRunner.RunAsync(http, async ct =>
                {
                    if (string.IsNullOrWhiteSpace(request?.Shopper))
                        throw StudioException.BadRequest("missing_shopper", "'shopper' is required.");
                    if (request.ClassId is not { } classId)
                        throw StudioException.BadRequest("missing_class", "'classId' is required.");
                    var booking = await bookings.BookClassAsync(StudioClientService.ShopperKey(request.Shopper), classId, true, null, null, ct);
                    return Results.Created($"api/studio/class-bookings/{booking.GetProperty("bookingId").GetInt64()}", booking);
                }))
            .WithTags("StudioEndpoints");
    }
}
