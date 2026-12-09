using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Shared by the studio endpoints: identity from the JWT, and one mapping of failures to 4xx answers.</summary>
internal static class StudioEndpointHelper
{
    public const string ROLE = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public static string? UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    public static async Task<IResult> RunAsync(Func<Task<object>> action)
    {
        try
        {
            return Results.Json(await action());
        }
        catch (StudioException ex)
        {
            return Results.Json(new StudioError(ex.Status, ex.Message), statusCode: ex.Status);
        }
    }

    public static IResult Unauthenticated() =>
        Results.Json(new StudioError(401, "You must be signed in."), statusCode: 401);
}

/// <summary>Lists the classes a shopper can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointHelper.SCHEME)] async
            (DateOnly? from, DateOnly? to, StudioService service) =>
                await StudioEndpointHelper.RunAsync(async () => await service.ListClassesAsync(from, to)))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of one type can start, day by day.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointHelper.SCHEME)] async
            (int sessionTypeId, DateOnly from, DateOnly to, StudioService service) =>
                await StudioEndpointHelper.RunAsync(async () => await service.ListSlotsAsync(sessionTypeId, from, to)))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointHelper.SCHEME)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioService service) =>
            {
                var name = StudioEndpointHelper.UserName(user);
                if (name is null) return StudioEndpointHelper.Unauthenticated();
                return await StudioEndpointHelper.RunAsync(async () => await service.BookClassAsync(name, request));
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointHelper.SCHEME)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService service) =>
            {
                var name = StudioEndpointHelper.UserName(user);
                if (name is null) return StudioEndpointHelper.Unauthenticated();
                return await StudioEndpointHelper.RunAsync(async () => await service.BookAppointmentAsync(name, request));
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointHelper.SCHEME)] async
            (long bookingId, ClaimsPrincipal user, StudioService service) =>
            {
                var name = StudioEndpointHelper.UserName(user);
                if (name is null) return StudioEndpointHelper.Unauthenticated();
                return await StudioEndpointHelper.RunAsync(async () => await service.CancelClassAsync(name, bookingId));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointHelper.SCHEME)] async
            (long bookingId, ClaimsPrincipal user, StudioService service) =>
            {
                var name = StudioEndpointHelper.UserName(user);
                if (name is null) return StudioEndpointHelper.Unauthenticated();
                return await StudioEndpointHelper.RunAsync(async () => await service.CancelAppointmentAsync(name, bookingId));
            })
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioEndpointHelper.ROLE, AuthenticationSchemes = StudioEndpointHelper.SCHEME)] async
            (StudioService service) =>
                await StudioEndpointHelper.RunAsync(async () => await service.ListTrainersAsync()))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioEndpointHelper.ROLE, AuthenticationSchemes = StudioEndpointHelper.SCHEME)] async
            (AdminClassBookingRequest request, StudioService service) =>
                await StudioEndpointHelper.RunAsync(async () => await service.AdminBookClassAsync(request)))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
