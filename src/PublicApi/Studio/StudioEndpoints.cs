using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio classes, session times, bookings and staff views, backed by Mindbody.</summary>
public class StudioEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var shopper = new AuthorizeAttribute { AuthenticationSchemes = Jwt };
        var staff = new AuthorizeAttribute { Roles = Admins, AuthenticationSchemes = Jwt };

        app.MapGet("api/studio/classes", (DateOnly? from, DateOnly? to, StudioService s, HttpContext h) =>
                Run(h, ct => s.ListClassesAsync(from, to, ct))).WithMetadata(shopper).WithTags("StudioEndpoints");

        app.MapGet("api/studio/slots", (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService s, HttpContext h) =>
                sessionTypeId is null || from is null || to is null
                    ? Task.FromResult(Fail(new StudioException(400, "sessionTypeId, from and to are required.", "BadRequest")))
                    : Run(h, ct => s.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, ct)))
            .WithMetadata(shopper).WithTags("StudioEndpoints");

        app.MapPost("api/studio/class-bookings", (ClassBookingRequest r, StudioService s, HttpContext h) =>
                Run(h, ct => s.BookClassAsync(h.User.Identity!.Name!, r, ct))).WithMetadata(shopper).WithTags("StudioEndpoints");

        app.MapPost("api/studio/appointment-bookings", (AppointmentBookingRequest r, StudioService s, HttpContext h) =>
                Run(h, ct => s.BookAppointmentAsync(h.User.Identity!.Name!, r, ct))).WithMetadata(shopper).WithTags("StudioEndpoints");

        app.MapDelete("api/studio/class-bookings/{bookingId}", (string bookingId, StudioService s, HttpContext h) =>
                long.TryParse(bookingId, out var id)
                    ? Run(h, ct => s.CancelClassAsync(h.User.Identity!.Name!, id, ct))
                    : Task.FromResult(Fail(new StudioException(404, "No such booking.", "UnknownBooking"))))
            .WithMetadata(shopper).WithTags("StudioEndpoints");

        app.MapDelete("api/studio/appointment-bookings/{bookingId}", (string bookingId, StudioService s, HttpContext h) =>
                long.TryParse(bookingId, out var id)
                    ? Run(h, ct => s.CancelAppointmentAsync(h.User.Identity!.Name!, id, ct))
                    : Task.FromResult(Fail(new StudioException(404, "No such booking.", "UnknownBooking"))))
            .WithMetadata(shopper).WithTags("StudioEndpoints");

        app.MapGet("api/studio/admin/trainers", (StudioService s, HttpContext h) =>
                Run(h, ct => s.ListTrainersAsync(ct))).WithMetadata(staff).WithTags("StudioEndpoints");

        app.MapPost("api/studio/admin/class-bookings", (AdminClassBookingRequest r, StudioService s, HttpContext h) =>
                Run(h, ct => s.AdminBookClassAsync(r, ct))).WithMetadata(staff).WithTags("StudioEndpoints");
    }

    private static async Task<IResult> Run<T>(HttpContext http, Func<CancellationToken, Task<T>> action)
    {
        try
        {
            return Results.Ok(await action(http.RequestAborted));
        }
        catch (StudioException ex)
        {
            return Fail(ex);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            // Our own time budget ran out.
            return Fail(new StudioException(503, "The studio did not answer in time. Please try again.", "Timeout"));
        }
    }

    private static IResult Fail(StudioException ex) =>
        Results.Json(new { reason = ex.Message, code = ex.Code }, statusCode: ex.Status);
}
