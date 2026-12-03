using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller is whoever the JWT says; nothing in a body can change that.</summary>
    public static string? UserName(ClaimsPrincipal p) => p.FindFirstValue(ClaimTypes.Name);
}

public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                studio.ListClassesAsync(from, to, ct))
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                studio.ListSlotsAsync(sessionTypeId, from, to, ct))
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (ClassBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                StudioAuth.UserName(user) is { } name
                    ? studio.BookClassAsync(name, request, ct)
                    : System.Threading.Tasks.Task.FromResult(StudioService.Fail(401, "No user in the token.")))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (AppointmentBookingRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                StudioAuth.UserName(user) is { } name
                    ? studio.BookAppointmentAsync(name, request, ct)
                    : System.Threading.Tasks.Task.FromResult(StudioService.Fail(401, "No user in the token.")))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                StudioAuth.UserName(user) is { } name
                    ? studio.CancelClassBookingAsync(name, bookingId, ct)
                    : System.Threading.Tasks.Task.FromResult(StudioService.Fail(401, "No user in the token.")))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
                StudioAuth.UserName(user) is { } name
                    ? studio.CancelAppointmentBookingAsync(name, bookingId, ct)
                    : System.Threading.Tasks.Task.FromResult(StudioService.Fail(401, "No user in the token.")))
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] (StudioService studio, CancellationToken ct) =>
                studio.ListTrainersAsync(ct))
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] (AdminClassBookingRequest request, StudioService studio, CancellationToken ct) =>
                studio.AdminBookClassAsync(request, ct))
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
