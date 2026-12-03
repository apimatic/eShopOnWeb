using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio endpoints: every one answers a request it cannot carry out with a 4xx (or 5xx) and a reason.</summary>
public class StudioEndpoints : IEndpoint
{
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(25);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, string? from, string? to) =>
                Run(http, false, async ct =>
                    Results.Ok(await studio.ListClasses(ParseDate(from, "from"), ParseDate(to, "to"), ct))))
            .Produces<StudioClassListResponse>().WithTags("StudioEndpoints");

        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, int? sessionTypeId, string? from, string? to) =>
                Run(http, false, async ct =>
                {
                    if (sessionTypeId is null) throw new StudioException(400, "sessionTypeId is required.");
                    var f = ParseDate(from, "from") ?? throw new StudioException(400, "from is required.");
                    var t = ParseDate(to, "to") ?? throw new StudioException(400, "to is required.");
                    return Results.Ok(await studio.ListSlots(sessionTypeId.Value, f, t, ct));
                }))
            .Produces<StudioSlotListResponse>().WithTags("StudioEndpoints");

        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, ClassBookingRequest? body) =>
                Run(http, true, async ct =>
                {
                    if (body is null) throw new StudioException(400, "A request body is required.");
                    return Results.Ok(await studio.BookClass(UserName(http), body, ct));
                }))
            .Produces<StudioBookingResponse>().WithTags("StudioEndpoints");

        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, AppointmentBookingRequest? body) =>
                Run(http, true, async ct =>
                {
                    if (body is null) throw new StudioException(400, "A request body is required.");
                    return Results.Ok(await studio.BookAppointment(UserName(http), body, ct));
                }))
            .Produces<StudioBookingResponse>().WithTags("StudioEndpoints");

        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, long bookingId) =>
                Run(http, true, async ct =>
                {
                    await studio.CancelBooking(UserName(http), StudioBooking.KindClass, bookingId, ct);
                    return Results.Ok(new { bookingId, status = "cancelled" });
                }))
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, long bookingId) =>
                Run(http, true, async ct =>
                {
                    await studio.CancelBooking(UserName(http), StudioBooking.KindAppointment, bookingId, ct);
                    return Results.Ok(new { bookingId, status = "cancelled" });
                }))
            .WithTags("StudioEndpoints");

        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio) =>
                Run(http, false, async ct => Results.Ok(await studio.ListTrainers(ct))))
            .Produces<StudioTrainerListResponse>().WithTags("StudioEndpoints");

        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] (HttpContext http, StudioService studio, AdminClassBookingRequest? body) =>
                Run(http, true, async ct =>
                {
                    if (body is null) throw new StudioException(400, "A request body is required.");
                    return Results.Ok(await studio.BookClassForShopper(body, ct));
                }))
            .Produces<StudioBookingResponse>().WithTags("StudioEndpoints");
    }

    private static string UserName(HttpContext http) =>
        http.User.FindFirstValue(ClaimTypes.Name) ?? http.User.Identity?.Name
        ?? throw new StudioException(401, "The signed-in user could not be identified.");

    /// <summary>Accepts a date (2026-12-05) or a date-time; only the date counts.</summary>
    private static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, $"{name} must be a date such as 2026-12-05.");
    }

    /// <summary>One total budget per request; the same failure kinds always map to the same answers.</summary>
    private static async Task<IResult> Run(HttpContext http, bool write, Func<CancellationToken, Task<IResult>> action)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(write ? WriteBudget : ReadBudget);
        try
        {
            return await action(cts.Token);
        }
        catch (StudioException ex)
        {
            return Results.Json(new StudioErrorResponse(ex.Message), statusCode: ex.Status);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(new StudioErrorResponse("The studio system did not answer in time."), statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }
}
