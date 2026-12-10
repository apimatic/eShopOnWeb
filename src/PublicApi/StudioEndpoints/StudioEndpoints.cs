using System;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Booking body: what is booked, plus the details the studio asks of every new client on a first booking.</summary>
public abstract class StudioBookingRequestBase : BaseRequest
{
    /// <summary>The eShop user making the request, from the JWT (never from the body).</summary>
    [JsonIgnore]
    public string? UserName { get; set; }

    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public int? HomeLocationId { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferralSource { get; set; }

    public NewClientDetails ToDetails() => new()
    {
        FirstName = FirstName,
        LastName = LastName,
        HomeLocationId = HomeLocationId,
        Address = Address,
        City = City,
        State = State,
        PostalCode = PostalCode,
        BirthDate = BirthDate,
        MobilePhone = MobilePhone,
        ReferralSource = ReferralSource,
    };
}

public class StudioClassBookingRequest : StudioBookingRequestBase
{
    public int? ClassId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioBookingRequestBase
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset, one of the times listed by the session-times endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
}

public class StudioAdminClassBookingRequest : BaseRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public class StudioListRequest : BaseRequest
{
    public string? From { get; init; }
    public string? To { get; init; }
    public int? SessionTypeId { get; init; }
}

public class StudioCancelRequest : BaseRequest
{
    public string? UserName { get; init; }
    public string BookingId { get; init; } = "";
}

/// <summary>Lists the studio's classes shoppers can attend.</summary>
public class StudioClassListEndpoint : IEndpoint<IResult, StudioListRequest, StudioService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioListRequest { From = from, To = to }, service, ct))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioListRequest request, StudioService service, CancellationToken ct)
        => Results.Ok(await service.ListClasses(request.From, request.To, request.CorrelationId(), ct));
}

/// <summary>Lists the times a session of a type can start on each day of a range.</summary>
public class StudioSlotListEndpoint : IEndpoint<IResult, StudioListRequest, StudioService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, string? from, string? to, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioListRequest { SessionTypeId = sessionTypeId, From = from, To = to }, service, ct))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioListRequest request, StudioService service, CancellationToken ct)
        => Results.Ok(await service.ListSlots(request.SessionTypeId, request.From, request.To, request.CorrelationId(), ct));
}

/// <summary>Books the signed-in shopper into a class.</summary>
public class StudioClassBookingEndpoint : IEndpoint<IResult, StudioClassBookingRequest, StudioService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioClassBookingRequest request, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                request.UserName = user.Identity?.Name;
                return await HandleAsync(request, service, ct);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioClassBookingRequest request, StudioService service, CancellationToken ct)
        => Results.Ok(await service.BookClass(request.UserName, request.ClassId, request.ToDetails(), request.CorrelationId(), ct));
}

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class StudioAppointmentBookingEndpoint : IEndpoint<IResult, StudioAppointmentBookingRequest, StudioService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAppointmentBookingRequest request, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                request.UserName = user.Identity?.Name;
                return await HandleAsync(request, service, ct);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAppointmentBookingRequest request, StudioService service, CancellationToken ct)
        => Results.Ok(await service.BookAppointment(request.UserName, request.SessionTypeId, request.StartTime,
            request.LocationId, request.StaffId, request.ToDetails(), request.CorrelationId(), ct));
}

/// <summary>Cancels the signed-in shopper's own class booking.</summary>
public class StudioClassBookingCancelEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioCancelRequest { UserName = user.Identity?.Name, BookingId = bookingId }, service, ct))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelRequest request, StudioService service, CancellationToken ct)
        => Results.Ok(await service.CancelClassBooking(request.UserName, request.BookingId, request.CorrelationId(), ct));
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking.</summary>
public class StudioAppointmentBookingCancelEndpoint : IEndpoint<IResult, StudioCancelRequest, StudioService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioCancelRequest { UserName = user.Identity?.Name, BookingId = bookingId }, service, ct))
            .Produces<StudioCancelResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioCancelRequest request, StudioService service, CancellationToken ct)
        => Results.Ok(await service.CancelAppointmentBooking(request.UserName, request.BookingId, request.CorrelationId(), ct));
}

/// <summary>Front desk: every trainer with all their contact details.</summary>
public class StudioTrainerListEndpoint : IEndpoint<IResult, StudioListRequest, StudioService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioService service, CancellationToken ct) =>
                await HandleAsync(new StudioListRequest(), service, ct))
            .Produces<StudioTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioListRequest request, StudioService service, CancellationToken ct)
        => Results.Ok(await service.ListTrainers(request.CorrelationId(), ct));
}

/// <summary>Front desk: places a shopper in any class of the timetable.</summary>
public class StudioAdminClassBookingEndpoint : IEndpoint<IResult, StudioAdminClassBookingRequest, StudioService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAdminClassBookingRequest request, StudioService service, CancellationToken ct) =>
                await HandleAsync(request, service, ct))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAdminClassBookingRequest request, StudioService service, CancellationToken ct)
        => Results.Ok(await service.BookClassForShopper(request.Shopper, request.ClassId, request.CorrelationId(), ct));
}
