using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

// Studio bookings. Identity and role come from the JWT; staff routes need the administrator role.

public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, string? from, string? to) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    studio.Caller(http.User.Identity?.Name);
                    return Results.Ok(await studio.ListClassesAsync(from, to, ct));
                }))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
}

public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, int? sessionTypeId, string? from, string? to) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    studio.Caller(http.User.Identity?.Name);
                    return Results.Ok(await studio.ListSlotsAsync(sessionTypeId ?? 0, from, to, ct));
                }))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, ClassBookingRequest request) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    var user = studio.Caller(http.User.Identity?.Name);
                    var booking = await studio.BookClassAsync(user, request, asAdmin: false, ct);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<ClassBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, AppointmentBookingRequest request) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    var user = studio.Caller(http.User.Identity?.Name);
                    var booking = await studio.BookAppointmentAsync(user, request, ct);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<AppointmentBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
}

public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, string bookingId) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    var user = studio.Caller(http.User.Identity?.Name);
                    if (!long.TryParse(bookingId, out var id))
                        throw new StudioException(404, "No booking with that id was found for your account.", "booking_not_found");
                    return Results.Ok(await studio.CancelClassBookingAsync(user, id, ct));
                }))
            .Produces<CancelResponse>()
            .WithTags("StudioEndpoints");
}

public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, string bookingId) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    var user = studio.Caller(http.User.Identity?.Name);
                    if (!long.TryParse(bookingId, out var id))
                        throw new StudioException(404, "No booking with that id was found for your account.", "booking_not_found");
                    return Results.Ok(await studio.CancelAppointmentBookingAsync(user, id, ct));
                }))
            .Produces<CancelResponse>()
            .WithTags("StudioEndpoints");
}

public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio) =>
                StudioRun.ExecuteAsync(http, async ct => Results.Ok(await studio.TrainersAsync(ct))))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, StudioService studio, AdminClassBookingRequest request) =>
                StudioRun.ExecuteAsync(http, async ct =>
                {
                    var booking = await studio.AdminBookClassAsync(request, ct);
                    return Results.Json(booking, statusCode: StatusCodes.Status201Created);
                }))
            .Produces<ClassBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
}
