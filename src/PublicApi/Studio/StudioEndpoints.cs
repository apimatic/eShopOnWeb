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

/// <summary>Studio bookings (Mindbody): classes, session times, booking, cancelling, trainers, front-desk booking.</summary>
public class StudioEndpoints : IEndpoint
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext ctx, StudioService s, string? from, string? to) =>
                Guard(ctx, async ct => Results.Json(await s.ListClassesAsync(from, to, ct))))
            .WithTags("StudioEndpoints");

        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext ctx, StudioService s, int? sessionType, string? from, string? to) =>
                Guard(ctx, async ct => Results.Json(await s.ListSlotsAsync(sessionType, from, to, ct))))
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext ctx, StudioService s, ClassBookingRequest request) =>
                Guard(ctx, async ct => Raw(await s.BookClassAsync(Who(ctx), request, ct))))
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext ctx, StudioService s, AppointmentBookingRequest request) =>
                Guard(ctx, async ct => Raw(await s.BookAppointmentAsync(Who(ctx), request, ct))))
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext ctx, StudioService s, string bookingId) =>
                Guard(ctx, async ct => Raw(await s.CancelClassBookingAsync(Who(ctx), ParseId(bookingId), ct))))
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext ctx, StudioService s, string bookingId) =>
                Guard(ctx, async ct => Raw(await s.CancelAppointmentBookingAsync(Who(ctx), ParseId(bookingId), ct))))
            .WithTags("StudioEndpoints");

        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (HttpContext ctx, StudioService s, int? limit, int? offset, bool? includeInactive) =>
                Guard(ctx, async ct => Results.Json(await s.ListTrainersAsync(limit, offset, includeInactive ?? false, ct))))
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (HttpContext ctx, StudioService s, AdminClassBookingRequest request) =>
                Guard(ctx, async ct => Raw(await s.BookClassForShopperAsync(request, ct))))
            .WithTags("StudioEndpoints");
    }

    private static string? Who(HttpContext ctx) => ctx.User.FindFirstValue(ClaimTypes.Name) ?? ctx.User.Identity?.Name;

    private static long ParseId(string id) =>
        long.TryParse(id, out var v) ? v : throw new StudioException(404, "Booking not found.");

    private static IResult Raw(string json) => Results.Content(json, "application/json");

    private static IResult Failure(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    /// <summary>One deadline for the whole request, linked to the caller going away; refusals become 4xx/5xx with a reason.</summary>
    private static async Task<IResult> Guard(HttpContext ctx, Func<CancellationToken, Task<IResult>> run)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(Budget);
        try { return await run(cts.Token); }
        catch (StudioException ex) { return Failure(ex.Status, ex.Message); }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            return Failure(504, "The studio did not answer in time; retry the same request.");
        }
    }
}
