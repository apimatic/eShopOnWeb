using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Runs one studio request under a total time budget that also stops when the caller disconnects.</summary>
internal static class StudioRun
{
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(25);

    public static async Task<IResult> Async(HttpContext http, TimeSpan budget, Func<CancellationToken, Task<IResult>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            throw new StudioException(408, "The studio did not answer in time. Please try again.", StudioFailure.UnknownOutcome);
        }
    }

    public static IResult Booking(string route, StudioBooking booking) =>
        booking.Replayed ? Results.Ok(booking) : Results.Created($"{route}/{booking.BookingId}", booking);
}

/// <summary>Lists the studio's classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, string? from, string? to) =>
                StudioRun.Async(http, StudioRun.ReadBudget, async ct => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .Produces<StudioClassList>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Lists the times a session of one type can start on each day of a range.</summary>
public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, string? from, string? to) =>
            {
                var query = http.Request.Query;
                string? text = new[] { "sessionTypeId", "sessionType", "typeId" }.Select(k => (string?)query[k]).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
                int? id = int.TryParse(text, out var parsed) ? parsed : null;
                if (id is null && text is not null) throw StudioException.BadRequest("'sessionTypeId' must be a number.");
                return StudioRun.Async(http, StudioRun.ReadBudget, async ct => Results.Ok(await studio.ListSlotsAsync(id, from, to, ct)));
            })
            .Produces<StudioSlotList>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books a place in a class for the signed-in shopper.</summary>
public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, JsonElement body) =>
                StudioRun.Async(http, StudioRun.WriteBudget, async ct =>
                    StudioRun.Booking("api/studio/class-bookings", await studio.BookClassAsync(http.User, body, ct))))
            .Produces<StudioBooking>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Books a one-to-one session for the signed-in shopper.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, JsonElement body) =>
                StudioRun.Async(http, StudioRun.WriteBudget, async ct =>
                    StudioRun.Booking("api/studio/appointment-bookings", await studio.BookAppointmentAsync(http.User, body, ct))))
            .Produces<StudioBooking>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, string bookingId) =>
                StudioRun.Async(http, StudioRun.WriteBudget, async ct => Results.Ok(await studio.CancelClassBookingAsync(http.User, bookingId, ct))))
            .Produces<StudioCancellation>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session.</summary>
public class StudioAppointmentCancelEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, string bookingId) =>
                StudioRun.Async(http, StudioRun.WriteBudget, async ct => Results.Ok(await studio.CancelAppointmentBookingAsync(http.User, bookingId, ct))))
            .Produces<StudioCancellation>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio) =>
                StudioRun.Async(http, StudioRun.ReadBudget, async ct => Results.Ok(await studio.ListTrainersAsync(ct))))
            .Produces<StudioTrainerList>()
            .WithTags("StudioEndpoints");
    }
}

/// <summary>Front desk: places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext http, StudioService studio, JsonElement body) =>
                StudioRun.Async(http, StudioRun.WriteBudget, async ct =>
                    StudioRun.Booking("api/studio/admin/class-bookings", await studio.AdminBookClassAsync(body, ct))))
            .Produces<StudioBooking>()
            .WithTags("StudioEndpoints");
    }
}
