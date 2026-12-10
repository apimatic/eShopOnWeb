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

/// <summary>Shared pieces of the studio endpoints.</summary>
internal static class StudioEndpointSupport
{
    /// <summary>The most a studio request may take in total: all the Mindbody calls it makes share this budget.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;

    public static CancellationTokenSource StartBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : throw new StudioException(401, "Sign in to use the studio.");
}

public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] async
            (string? from, string? to, ClaimsPrincipal user, StudioScheduleService schedule, StudioClientService clients,
                CancellationToken requestAborted) =>
            {
                using var budget = StudioEndpointSupport.StartBudget(requestAborted);
                var clientId = await clients.FindAsync(StudioEndpointSupport.UserName(user), budget.Token);
                return Results.Ok(await schedule.ListClassesAsync(from, to, clientId, budget.Token));
            })
            .Produces<StudioClassListDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] async
            (int? sessionTypeId, string? from, string? to, StudioScheduleService schedule, CancellationToken requestAborted) =>
            {
                if (sessionTypeId is not > 0)
                    throw StudioException.BadRequest("sessionTypeId is required.");
                var fromDay = StudioScheduleService.ParseRequiredDay(from, "from");
                var toDay = StudioScheduleService.ParseRequiredDay(to, "to");
                using var budget = StudioEndpointSupport.StartBudget(requestAborted);
                return Results.Ok(await schedule.ListSlotsAsync(sessionTypeId.Value, fromDay, toDay, budget.Token));
            })
            .Produces<StudioSlotListDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] async
            (ClassBookingRequest request, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken requestAborted) =>
            {
                if (request.ClassId is not > 0)
                    throw StudioException.BadRequest("classId is required.");
                using var budget = StudioEndpointSupport.StartBudget(requestAborted);
                return Results.Ok(await bookings.BookClassAsync(StudioEndpointSupport.UserName(user), request.ClassId.Value,
                    request, asAdmin: false, budget.Token));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] async
            (AppointmentBookingRequest request, ClaimsPrincipal user, StudioBookingService bookings,
                CancellationToken requestAborted) =>
            {
                using var budget = StudioEndpointSupport.StartBudget(requestAborted);
                return Results.Ok(await bookings.BookAppointmentAsync(StudioEndpointSupport.UserName(user), request, budget.Token));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId:long}",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken requestAborted) =>
            {
                using var budget = StudioEndpointSupport.StartBudget(requestAborted);
                return Results.Ok(await bookings.CancelClassAsync(StudioEndpointSupport.UserName(user), bookingId, budget.Token));
            })
            .Produces<StudioCancellationDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId:long}",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken requestAborted) =>
            {
                using var budget = StudioEndpointSupport.StartBudget(requestAborted);
                return Results.Ok(await bookings.CancelAppointmentAsync(StudioEndpointSupport.UserName(user), bookingId, budget.Token));
            })
            .Produces<StudioCancellationDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioEndpointSupport.Scheme)] async
            (bool? includeInactive, StudioTrainerService trainers, CancellationToken requestAborted) =>
            {
                using var budget = StudioEndpointSupport.StartBudget(requestAborted);
                return Results.Ok(await trainers.ListTrainersAsync(includeInactive ?? false, budget.Token));
            })
            .Produces<StudioTrainerListDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioEndpointSupport.Scheme)] async
            (AdminClassBookingRequest request, UserManager<ApplicationUser> users, StudioBookingService bookings,
                CancellationToken requestAborted) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                    throw StudioException.BadRequest("shopper is required.");
                if (request.ClassId is not > 0)
                    throw StudioException.BadRequest("classId is required.");
                var shopper = await users.FindByNameAsync(request.Shopper.Trim())
                    ?? throw StudioException.NotFound("There is no such shopper.");
                using var budget = StudioEndpointSupport.StartBudget(requestAborted);
                return Results.Ok(await bookings.BookClassAsync(shopper.UserName!, request.ClassId.Value, request,
                    asAdmin: true, budget.Token));
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
