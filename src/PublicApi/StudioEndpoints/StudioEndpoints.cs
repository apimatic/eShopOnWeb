using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio routes. The caller's identity and role come from the JWT; staff routes need the administrator role.
/// Each request gets its own time budget (<see cref="MindbodyAccess.Budget"/>) that does not depend on the caller's
/// connection, so a write is never abandoned because a mobile client gave up waiting.
/// </summary>
public class StudioEndpoints : IEndpoint
{
    private const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, string? from, string? to) =>
                Run(http, ct => studio.ListClassesAsync(from, to, ct)))
            .WithTags("StudioEndpoints");

        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, string? sessionTypeId, string? from, string? to) =>
                Run(http, ct => studio.ListSlotsAsync(sessionTypeId, from, to, ct)))
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, JsonElement? body) =>
                Run(http, async ct =>
                {
                    var b = new StudioBody(body);
                    var classId = RequiredInt(b, "classId");
                    return await studio.BookClassAsync(UserName(http), classId, b.Profile(), byStaff: false, ct);
                }))
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, JsonElement? body) =>
                Run(http, async ct =>
                {
                    var b = new StudioBody(body);
                    var sessionTypeId = RequiredInt(b, "sessionTypeId");
                    var staffId = RequiredLong(b, "staffId");
                    var locationId = RequiredInt(b, "locationId");
                    var start = b.Str("startTime", "startDateTime", "start")
                        ?? throw new StudioException(400, "missing_start_time", "startTime is required.");
                    return await studio.BookAppointmentAsync(UserName(http), sessionTypeId, staffId, locationId, start, b.Profile(), ct);
                }))
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, string bookingId) =>
                Run(http, ct => studio.CancelClassBookingAsync(UserName(http), BookingId(bookingId), ct)))
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, string bookingId) =>
                Run(http, ct => studio.CancelAppointmentBookingAsync(UserName(http), BookingId(bookingId), ct)))
            .WithTags("StudioEndpoints");

        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, bool? includeInactive) =>
                Run(http, ct => studio.ListTrainersAsync(includeInactive ?? false, ct)))
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = Admin, AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, JsonElement? body) =>
                Run(http, async ct =>
                {
                    var b = new StudioBody(body);
                    var shopper = b.Str("shopper", "shopperUserName", "userName", "username", "email")
                        ?? throw new StudioException(400, "missing_shopper", "shopper is required.");
                    var classId = RequiredInt(b, "classId");
                    return await studio.BookClassForShopperAsync(shopper, classId, b.Profile(), ct);
                }))
            .WithTags("StudioEndpoints");
    }

    private static async Task<IResult> Run<T>(HttpContext http, Func<CancellationToken, Task<T>> action)
    {
        using var budget = MindbodyAccess.NewBudget();
        try
        {
            return Results.Ok(await action(budget.Token));
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            throw new StudioException(503, "timeout", "The studio system did not answer in time; please try again.");
        }
    }

    private static string UserName(HttpContext http) =>
        http.User.Identity?.Name is { Length: > 0 } n
            ? n
            : throw new StudioException(401, "unauthenticated", "The token does not identify a user.");

    private static long BookingId(string text) =>
        long.TryParse(text, out var id) && id > 0
            ? id
            : throw new StudioException(404, "booking_not_found", "No such booking for this account.");

    private static int RequiredInt(StudioBody b, string name) =>
        b.TryInt(out var v, name) && v is not null && v is >= 0 and <= int.MaxValue
            ? (int)v
            : throw new StudioException(400, "invalid_" + name, $"{name} is required and must be a number.");

    private static long RequiredLong(StudioBody b, string name) =>
        b.TryInt(out var v, name) && v is not null
            ? v.Value
            : throw new StudioException(400, "invalid_" + name, $"{name} is required and must be a number.");
}
