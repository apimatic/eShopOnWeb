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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Shared by every studio endpoint: the 20 s budget, the caller's identity, and failure translation.</summary>
public static class StudioEndpoint
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Tag = "StudioEndpoints";

    public static async Task<IResult> RunAsync(StudioMindbody mb, CancellationToken aborted, Func<CancellationToken, Task<IResult>> body)
    {
        using var budget = StudioMindbody.NewBudget(aborted);
        try { return await body(budget.Token); }
        catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
        {
            throw mb.Translate(ex);   // never let an SDK or database message reach the caller
        }
    }

    public static string Buyer(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? throw new StudioException(401, "the token carries no user name") : user.Identity!.Name!;

    public static DateOnly? ParseDate(string? text, string name)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) return DateOnly.FromDateTime(dto.DateTime);
        throw StudioException.BadRequest($"{name} must be a date such as 2026-12-31");
    }
}

public record StudioClassesRequest(ClaimsPrincipal User, string? From, string? To, CancellationToken Ct);

public class StudioClassesEndpoint : IEndpoint<IResult, StudioClassesRequest, StudioClassService>
{
    private readonly StudioMindbody _mb;
    public StudioClassesEndpoint(StudioMindbody mb) => _mb = mb;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioEndpoint.Scheme)] async
            (ClaimsPrincipal user, string? from, string? to, StudioClassService svc, CancellationToken ct) =>
                await HandleAsync(new StudioClassesRequest(user, from, to, ct), svc))
            .Produces<StudioClassListDto>().WithTags(StudioEndpoint.Tag);
    }

    public Task<IResult> HandleAsync(StudioClassesRequest r, StudioClassService svc) =>
        StudioEndpoint.RunAsync(_mb, r.Ct, async ct =>
            Results.Ok(await svc.ListAsync(StudioEndpoint.ParseDate(r.From, "from"), StudioEndpoint.ParseDate(r.To, "to"), ct)));
}

public record StudioSlotsRequest(ClaimsPrincipal User, int? SessionTypeId, string? From, string? To, CancellationToken Ct);

public class StudioSlotsEndpoint : IEndpoint<IResult, StudioSlotsRequest, StudioAppointmentService>
{
    private readonly StudioMindbody _mb;
    public StudioSlotsEndpoint(StudioMindbody mb) => _mb = mb;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioEndpoint.Scheme)] async
            (ClaimsPrincipal user, int? sessionTypeId, int? sessionType, string? from, string? to, StudioAppointmentService svc, CancellationToken ct) =>
                await HandleAsync(new StudioSlotsRequest(user, sessionTypeId ?? sessionType, from, to, ct), svc))
            .Produces<StudioSlotListDto>().WithTags(StudioEndpoint.Tag);
    }

    public Task<IResult> HandleAsync(StudioSlotsRequest r, StudioAppointmentService svc) =>
        StudioEndpoint.RunAsync(_mb, r.Ct, async ct =>
        {
            var type = r.SessionTypeId ?? throw StudioException.BadRequest("sessionTypeId is required");
            var today = await _mb.TodayAsync(ct);
            var from = StudioEndpoint.ParseDate(r.From, "from") ?? today;
            var to = StudioEndpoint.ParseDate(r.To, "to") ?? from.AddDays(7);
            return Results.Ok(await svc.SlotsAsync(type, from, to, ct));
        });
}

public class StudioClassBookingBody
{
    public int? ClassId { get; set; }
    public StudioProfile? Profile { get; set; }

    // The new-client details may be sent flat or in "profile".
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? StreetAddress { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }

    public StudioProfile? ToProfile()
    {
        if (Profile is not null) return Profile;
        var flat = new StudioProfile
        {
            HomeLocationId = HomeLocationId, FirstName = FirstName, LastName = LastName, StreetAddress = StreetAddress,
            AddressLine1 = AddressLine1, City = City, State = State, PostalCode = PostalCode, DateOfBirth = DateOfBirth,
            BirthDate = BirthDate, MobilePhone = MobilePhone, ReferredBy = ReferredBy,
        };
        var any = HomeLocationId is not null || StreetAddress is not null || AddressLine1 is not null || City is not null
            || State is not null || PostalCode is not null || DateOfBirth is not null || BirthDate is not null
            || MobilePhone is not null || ReferredBy is not null || FirstName is not null || LastName is not null;
        return any ? flat : null;
    }
}

public record StudioBookClassRequest(ClaimsPrincipal User, StudioClassBookingBody? Body, CancellationToken Ct);

public class StudioBookClassEndpoint : IEndpoint<IResult, StudioBookClassRequest, StudioClassService>
{
    private readonly StudioMindbody _mb;
    public StudioBookClassEndpoint(StudioMindbody mb) => _mb = mb;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpoint.Scheme)] async
            (ClaimsPrincipal user, StudioClassBookingBody? body, StudioClassService svc, CancellationToken ct) =>
                await HandleAsync(new StudioBookClassRequest(user, body, ct), svc))
            .Produces<StudioBookingDto>().WithTags(StudioEndpoint.Tag);
    }

    public Task<IResult> HandleAsync(StudioBookClassRequest r, StudioClassService svc) =>
        StudioEndpoint.RunAsync(_mb, r.Ct, async ct =>
        {
            var buyer = StudioEndpoint.Buyer(r.User);
            var classId = r.Body?.ClassId ?? throw StudioException.BadRequest("classId is required");
            return Results.Ok(await svc.BookAsync(buyer, classId, r.Body.ToProfile(), asAdmin: false, ct));
        });
}

public class StudioAppointmentBookingBody : StudioClassBookingBody
{
    public int? SessionTypeId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public record StudioBookAppointmentRequest(ClaimsPrincipal User, StudioAppointmentBookingBody? Body, CancellationToken Ct);

public class StudioBookAppointmentEndpoint : IEndpoint<IResult, StudioBookAppointmentRequest, StudioAppointmentService>
{
    private readonly StudioMindbody _mb;
    public StudioBookAppointmentEndpoint(StudioMindbody mb) => _mb = mb;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioEndpoint.Scheme)] async
            (ClaimsPrincipal user, StudioAppointmentBookingBody? body, StudioAppointmentService svc, CancellationToken ct) =>
                await HandleAsync(new StudioBookAppointmentRequest(user, body, ct), svc))
            .Produces<StudioBookingDto>().WithTags(StudioEndpoint.Tag);
    }

    public Task<IResult> HandleAsync(StudioBookAppointmentRequest r, StudioAppointmentService svc) =>
        StudioEndpoint.RunAsync(_mb, r.Ct, async ct =>
        {
            var buyer = StudioEndpoint.Buyer(r.User);
            var b = r.Body ?? throw StudioException.BadRequest("a request body is required");
            var type = b.SessionTypeId ?? throw StudioException.BadRequest("sessionTypeId is required");
            var start = b.StartTime ?? throw StudioException.BadRequest("startTime (ISO-8601 with offset) is required");
            return Results.Ok(await svc.BookAsync(buyer, type, start, b.StaffId, b.LocationId, b.ToProfile(), ct));
        });
}

public record StudioCancelRequest(ClaimsPrincipal User, long BookingId, CancellationToken Ct);

public class StudioCancelClassEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioClassService>
{
    private readonly StudioMindbody _mb;
    public StudioCancelClassEndpoint(StudioMindbody mb) => _mb = mb;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpoint.Scheme)] async
            (ClaimsPrincipal user, long bookingId, StudioClassService svc, CancellationToken ct) =>
                await HandleAsync(new StudioCancelRequest(user, bookingId, ct), svc))
            .WithTags(StudioEndpoint.Tag);
    }

    public Task<IResult> HandleAsync(StudioCancelRequest r, StudioClassService svc) =>
        StudioEndpoint.RunAsync(_mb, r.Ct, async ct =>
        {
            await svc.CancelAsync(StudioEndpoint.Buyer(r.User), r.BookingId, ct);
            return Results.NoContent();
        });
}

public class StudioCancelAppointmentEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioAppointmentService>
{
    private readonly StudioMindbody _mb;
    public StudioCancelAppointmentEndpoint(StudioMindbody mb) => _mb = mb;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioEndpoint.Scheme)] async
            (ClaimsPrincipal user, long bookingId, StudioAppointmentService svc, CancellationToken ct) =>
                await HandleAsync(new StudioCancelRequest(user, bookingId, ct), svc))
            .WithTags(StudioEndpoint.Tag);
    }

    public Task<IResult> HandleAsync(StudioCancelRequest r, StudioAppointmentService svc) =>
        StudioEndpoint.RunAsync(_mb, r.Ct, async ct =>
        {
            await svc.CancelAsync(StudioEndpoint.Buyer(r.User), r.BookingId, ct);
            return Results.NoContent();
        });
}

public record StudioTrainersRequest(CancellationToken Ct);

public class StudioTrainersEndpoint : IEndpoint<IResult, StudioTrainersRequest, StudioTrainerService>
{
    private readonly StudioMindbody _mb;
    public StudioTrainersEndpoint(StudioMindbody mb) => _mb = mb;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioEndpoint.Scheme)] async
            (StudioTrainerService svc, CancellationToken ct) =>
                await HandleAsync(new StudioTrainersRequest(ct), svc))
            .Produces<StudioTrainerListDto>().WithTags(StudioEndpoint.Tag);
    }

    public Task<IResult> HandleAsync(StudioTrainersRequest r, StudioTrainerService svc) =>
        StudioEndpoint.RunAsync(_mb, r.Ct, async ct => Results.Ok(await svc.ListAsync(ct)));
}

public class StudioAdminClassBookingBody : StudioClassBookingBody
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
}

public record StudioAdminBookRequest(StudioAdminClassBookingBody? Body, CancellationToken Ct);

public class StudioAdminBookClassEndpoint : IEndpoint<IResult, StudioAdminBookRequest, StudioClassService>
{
    private readonly StudioMindbody _mb;
    public StudioAdminBookClassEndpoint(StudioMindbody mb) => _mb = mb;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioEndpoint.Scheme)] async
            (StudioAdminClassBookingBody? body, StudioClassService svc, CancellationToken ct) =>
                await HandleAsync(new StudioAdminBookRequest(body, ct), svc))
            .Produces<StudioBookingDto>().WithTags(StudioEndpoint.Tag);
    }

    public Task<IResult> HandleAsync(StudioAdminBookRequest r, StudioClassService svc) =>
        StudioEndpoint.RunAsync(_mb, r.Ct, async ct =>
        {
            var shopper = r.Body?.Shopper;
            if (string.IsNullOrWhiteSpace(shopper)) throw StudioException.BadRequest("shopper is required");
            var classId = r.Body!.ClassId ?? throw StudioException.BadRequest("classId is required");
            return Results.Ok(await svc.BookAsync(shopper.Trim(), classId, r.Body.ToProfile(), asAdmin: true, ct));
        });
}
