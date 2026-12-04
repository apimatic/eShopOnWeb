using System;
using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Shared by every studio endpoint: identity from the JWT, the call budget, and one mapping from failures to answers.</summary>
internal static class StudioEndpointSupport
{
    public const string Administrators = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    private static readonly Regex HasOffset = new(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The eShop identity the studio client is made from: the JWT's name claim (the shopper's email), normalised.</summary>
    public static string? UserKey(HttpContext ctx) => Normalise(ctx.User.FindFirstValue(ClaimTypes.Name));

    public static string? Normalise(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim().ToLowerInvariant();

    public static IResult Fail(int status, string reason) =>
        Results.Text(new ErrorDetails { StatusCode = status, Message = reason }.ToString(), "application/json", null, status);

    public static async Task<IResult> RunAsync(HttpContext ctx, string route, Func<CancellationToken, Task<IResult>> work)
    {
        var log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Studio");
        using var budget = MindbodyGateway.CreateBudget(ctx.RequestAborted);
        var started = DateTime.UtcNow;
        try
        {
            var result = await work(budget.Token);
            log.LogInformation("{Route} ok in {Ms} ms", route, (int)(DateTime.UtcNow - started).TotalMilliseconds);
            return result;
        }
        catch (StudioException ex)
        {
            log.LogWarning("{Route} answered {Status}: {Reason}", route, ex.StatusCode, ex.Message);
            return Fail(ex.StatusCode, ex.Message);
        }
        catch (UnknownOutcomeException ex)
        {
            log.LogError("{Route}: {Message}", route, ex.Message);
            return Fail(504, "The studio did not confirm the request; send it again.");
        }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            log.LogError("{Route} used up its time budget", route);
            return Fail(504, "The studio did not answer in time; send the request again.");
        }
    }

    /// <summary>A date, or a date-time whose calendar date is used. Null when absent; a 400 when it cannot be read.</summary>
    public static DateOnly? ParseDate(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, $"'{name}' must be a date such as 2026-12-31.");
    }

    /// <summary>An ISO-8601 date-time that carries its UTC offset; one without it is refused rather than guessed.</summary>
    public static DateTimeOffset ParseInstant(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text) || !HasOffset.IsMatch(text.Trim()) ||
            !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            throw new StudioException(400, $"'{name}' must be an ISO-8601 date-time with its UTC offset, such as 2026-12-31T09:00:00+01:00.");
        return t;
    }
}

public record StudioNewClientFields(string? FirstName, string? LastName, string? AddressLine1, string? City, string? State, string? PostalCode,
    string? BirthDate, string? MobilePhone, string? ReferredBy, int? HomeLocationId)
{
    public StudioClientDetails? ToDetails()
    {
        if (FirstName is null && LastName is null && AddressLine1 is null && City is null && State is null && PostalCode is null
            && BirthDate is null && MobilePhone is null && ReferredBy is null && HomeLocationId is null)
            return null;
        var birth = StudioEndpointSupport.ParseDate(BirthDate, "birthDate");
        return new StudioClientDetails(FirstName, LastName, AddressLine1, City, State, PostalCode, birth, MobilePhone, ReferredBy, HomeLocationId);
    }
}

public record StudioClassBookingRequest(int? ClassId, StudioNewClientFields? NewClient);
public record StudioAppointmentBookingRequest(int? SessionTypeId, string? StartTime, long? StaffId, StudioNewClientFields? NewClient);
public record StudioAdminClassBookingRequest(string? Shopper, int? ClassId);

/// <summary>Lists the classes shoppers can attend.</summary>
public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Jwt)] (HttpContext ctx, StudioReadService read, string? from, string? to) =>
                StudioEndpointSupport.RunAsync(ctx, "GET studio/classes", async ct =>
                    Results.Ok(await read.ListClassesAsync(StudioEndpointSupport.ParseDate(from, "from"), StudioEndpointSupport.ParseDate(to, "to"), ct))))
            .Produces<StudioClassList>().WithTags("StudioEndpoints");
}

/// <summary>Lists the times a session of a type can start.</summary>
public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Jwt)] (HttpContext ctx, StudioReadService read, int? sessionTypeId, string? from, string? to) =>
                StudioEndpointSupport.RunAsync(ctx, "GET studio/slots", async ct =>
                {
                    if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
                    var f = StudioEndpointSupport.ParseDate(from, "from") ?? throw new StudioException(400, "'from' is required.");
                    var t = StudioEndpointSupport.ParseDate(to, "to") ?? throw new StudioException(400, "'to' is required.");
                    return Results.Ok(await read.SlotsAsync(sessionTypeId.Value, f, t, ct));
                }))
            .Produces<StudioSlotList>().WithTags("StudioEndpoints");
}

/// <summary>A shopper books a place in a class.</summary>
public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Jwt)] (HttpContext ctx, StudioBookingService bookings, StudioClassBookingRequest request) =>
                StudioEndpointSupport.RunAsync(ctx, "POST studio/class-bookings", async ct =>
                {
                    var user = StudioEndpointSupport.UserKey(ctx);
                    if (user is null) return Results.Unauthorized();
                    if (request?.ClassId is null) throw new StudioException(400, "'classId' is required.");
                    return Results.Ok(await bookings.BookClassAsync(user, user, request.NewClient?.ToDetails(), request.ClassId.Value, forShopper: true, ct));
                }))
            .Produces<StudioBookingDto>().WithTags("StudioEndpoints");
}

/// <summary>A shopper books a one-to-one session.</summary>
public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Jwt)] (HttpContext ctx, StudioBookingService bookings, StudioAppointmentBookingRequest request) =>
                StudioEndpointSupport.RunAsync(ctx, "POST studio/appointment-bookings", async ct =>
                {
                    var user = StudioEndpointSupport.UserKey(ctx);
                    if (user is null) return Results.Unauthorized();
                    if (request?.SessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
                    var start = StudioEndpointSupport.ParseInstant(request.StartTime, "startTime");
                    return Results.Ok(await bookings.BookAppointmentAsync(user, user, request.NewClient?.ToDetails(), request.SessionTypeId.Value, start, request.StaffId, ct));
                }))
            .Produces<StudioBookingDto>().WithTags("StudioEndpoints");
}

/// <summary>A shopper cancels their own class booking.</summary>
public class StudioCancelClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Jwt)] (HttpContext ctx, StudioBookingService bookings, long bookingId) =>
                StudioEndpointSupport.RunAsync(ctx, "DELETE studio/class-bookings", async ct =>
                {
                    var user = StudioEndpointSupport.UserKey(ctx);
                    if (user is null) return Results.Unauthorized();
                    return Results.Ok(await bookings.CancelAsync(user, StudioBookingService.ClassKind, bookingId, ct));
                }))
            .Produces<StudioCancelDto>().WithTags("StudioEndpoints");
}

/// <summary>A shopper cancels their own one-to-one session.</summary>
public class StudioCancelAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpointSupport.Jwt)] (HttpContext ctx, StudioBookingService bookings, long bookingId) =>
                StudioEndpointSupport.RunAsync(ctx, "DELETE studio/appointment-bookings", async ct =>
                {
                    var user = StudioEndpointSupport.UserKey(ctx);
                    if (user is null) return Results.Unauthorized();
                    return Results.Ok(await bookings.CancelAsync(user, StudioBookingService.AppointmentKind, bookingId, ct));
                }))
            .Produces<StudioCancelDto>().WithTags("StudioEndpoints");
}

/// <summary>Front-desk operators see every trainer with all contact details.</summary>
public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioEndpointSupport.Administrators, AuthenticationSchemes = StudioEndpointSupport.Jwt)] (HttpContext ctx, StudioReadService read) =>
                StudioEndpointSupport.RunAsync(ctx, "GET studio/admin/trainers", async ct => Results.Ok(await read.TrainersAsync(ct))))
            .Produces<StudioTrainerList>().WithTags("StudioEndpoints");
}

/// <summary>A front-desk operator places a shopper in any class of the timetable.</summary>
public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioEndpointSupport.Administrators, AuthenticationSchemes = StudioEndpointSupport.Jwt)] (HttpContext ctx, StudioBookingService bookings, StudioAdminClassBookingRequest request) =>
                StudioEndpointSupport.RunAsync(ctx, "POST studio/admin/class-bookings", async ct =>
                {
                    var shopper = StudioEndpointSupport.Normalise(request?.Shopper) ?? throw new StudioException(400, "'shopper' is required.");
                    if (request?.ClassId is null) throw new StudioException(400, "'classId' is required.");
                    return Results.Ok(await bookings.BookClassAsync(shopper, shopper, null, request.ClassId.Value, forShopper: false, ct));
                }))
            .Produces<StudioBookingDto>().WithTags("StudioEndpoints");
}
