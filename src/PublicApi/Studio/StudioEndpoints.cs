using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

internal static class StudioHttp
{
    public const string AdminRole = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string? CallerName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    /// <summary>Runs a studio request; a request the app cannot carry out becomes a 4xx (or 5xx) with a reason.</summary>
    public static async Task<IResult> Handle(StudioService studio, CancellationToken aborted, Func<CancellationToken, Task<IResult>> work)
    {
        try
        {
            return await studio.Run(work, aborted);
        }
        catch (StudioException ex)
        {
            return Error(ex.Status, ex.Message);
        }
    }

    public static IResult Error(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    /// <summary>An optional yyyy-MM-dd query date; anything else is a 400, not a server error.</summary>
    public static DateOnly? Date(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var d))
            return d;
        throw new StudioException(400, $"'{name}' must be a date written yyyy-MM-dd.");
    }

    public static IResult NoIdentity() => Error(401, "The token does not name a user.");
}

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (string? from, string? to, StudioService studio, HttpContext http) =>
                StudioHttp.Handle(studio, http.RequestAborted, async ct =>
                    Results.Ok(await studio.ListClasses(StudioHttp.Date(from, "from"), StudioHttp.Date(to, "to"), ct))))
            .Produces<ClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session can start, day by day.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int? sessionTypeId, string? from, string? to, StudioService studio, HttpContext http) =>
                StudioHttp.Handle(studio, http.RequestAborted, async ct =>
                    Results.Ok(await studio.ListSlots(sessionTypeId, StudioHttp.Date(from, "from"), StudioHttp.Date(to, "to"), ct))))
            .Produces<SlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (BookClassRequest request, StudioService studio, HttpContext http) =>
            {
                var user = StudioHttp.CallerName(http.User);
                if (user == null) return Task.FromResult(StudioHttp.NoIdentity());
                return StudioHttp.Handle(studio, http.RequestAborted, async ct => Results.Ok(await studio.BookClass(user, request, ct)));
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (BookAppointmentRequest request, StudioService studio, HttpContext http) =>
            {
                var user = StudioHttp.CallerName(http.User);
                if (user == null) return Task.FromResult(StudioHttp.NoIdentity());
                return StudioHttp.Handle(studio, http.RequestAborted, async ct => Results.Ok(await studio.BookAppointment(user, request, ct)));
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioCancelClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (long bookingId, StudioService studio, HttpContext http) =>
            {
                var user = StudioHttp.CallerName(http.User);
                if (user == null) return Task.FromResult(StudioHttp.NoIdentity());
                return StudioHttp.Handle(studio, http.RequestAborted, async ct => Results.Ok(await studio.CancelClass(user, bookingId, ct)));
            })
            .Produces<CancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own session booking.</summary>
public class StudioCancelAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (long bookingId, StudioService studio, HttpContext http) =>
            {
                var user = StudioHttp.CallerName(http.User);
                if (user == null) return Task.FromResult(StudioHttp.NoIdentity());
                return StudioHttp.Handle(studio, http.RequestAborted, async ct => Results.Ok(await studio.CancelAppointment(user, bookingId, ct)));
            })
            .Produces<CancelResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioHttp.AdminRole, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (StudioService studio, HttpContext http) =>
                StudioHttp.Handle(studio, http.RequestAborted, async ct => Results.Ok(await studio.ListTrainers(ct))))
            .Produces<TrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class in the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioHttp.AdminRole, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (AdminBookClassRequest request, StudioService studio, HttpContext http) =>
                StudioHttp.Handle(studio, http.RequestAborted, async ct => Results.Ok(await studio.AdminBookClass(request, ct))))
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
