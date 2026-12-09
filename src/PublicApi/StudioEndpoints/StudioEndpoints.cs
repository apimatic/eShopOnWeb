using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioAuth
{
    public const string ADMIN = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's eShop identity, taken from the JWT only.</summary>
    public static string Identity(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new StudioException(401, "The token carries no identity.");
        }

        return name;
    }
}

public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async (DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListClassesAsync(from, to, ct)))
            .Produces<StudioClassDto[]>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService studio, CancellationToken ct) =>
            {
                if (sessionTypeId is null or <= 0 || from == null || to == null)
                {
                    throw new StudioException(400, "sessionTypeId, from and to are required.");
                }

                return Results.Ok(await studio.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, ct));
            })
            .Produces<StudioSlotDto[]>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async (BookClassRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var (booking, replay) = await studio.BookClassAsync(StudioAuth.Identity(user), request, ct);
                return replay ? Results.Ok(booking) : Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                var (booking, replay) = await studio.BookAppointmentAsync(StudioAuth.Identity(user), request, ct);
                return replay ? Results.Ok(booking) : Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId:long}",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                await studio.CancelClassBookingAsync(StudioAuth.Identity(user), bookingId, ct);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId:long}",
            [Authorize(AuthenticationSchemes = StudioAuth.SCHEME)] async (long bookingId, ClaimsPrincipal user, StudioService studio, CancellationToken ct) =>
            {
                await studio.CancelAppointmentBookingAsync(StudioAuth.Identity(user), bookingId, ct);
                return Results.NoContent();
            })
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.ADMIN, AuthenticationSchemes = StudioAuth.SCHEME)] async (StudioService studio, CancellationToken ct) =>
                Results.Ok(await studio.ListTrainersAsync(ct)))
            .Produces<StudioTrainerDto[]>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.ADMIN, AuthenticationSchemes = StudioAuth.SCHEME)] async (AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
            {
                var (booking, replay) = await studio.BookClassForAsync(request, ct);
                return replay ? Results.Ok(booking) : Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }
}
