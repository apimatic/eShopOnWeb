using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The identity of the shopper comes from the JWT, never from the request.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new StudioException(System.Net.HttpStatusCode.Unauthorized, "Sign in first.");
}

public class ListClassesRequest : BaseRequest
{
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
}

/// <summary>Lists the classes a shopper can attend (default: today and the following 7 days).</summary>
public class ListStudioClassesEndpoint : IEndpoint<IResult, ListClassesRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
            {
                var request = new ListClassesRequest { From = from, To = to };
                return Results.Ok(await service.ListClassesAsync(request.From, request.To, request.CorrelationId(), ct));
            })
            .Produces<ListStudioClassesResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListClassesRequest request, StudioService service) => throw new NotSupportedException();
}

public class ListSlotsRequest : BaseRequest
{
    public int SessionTypeId { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
}

/// <summary>Lists the times a session of a type can start, trainer free or not.</summary>
public class ListStudioSlotsEndpoint : IEndpoint<IResult, ListSlotsRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, StudioService service, CancellationToken ct) =>
            {
                if (sessionTypeId is null || from is null || to is null)
                    throw StudioException.BadRequest("sessionTypeId, from and to are required.");
                var request = new ListSlotsRequest { SessionTypeId = sessionTypeId.Value, From = from.Value, To = to.Value };
                return Results.Ok(await service.ListSlotsAsync(request.SessionTypeId, request.From, request.To, request.CorrelationId(), ct));
            })
            .Produces<ListStudioSlotsResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListSlotsRequest request, StudioService service) => throw new NotSupportedException();
}

/// <summary>Books a place in a class for the signed-in shopper.</summary>
public class BookStudioClassEndpoint : IEndpoint<IResult, BookClassRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (BookClassRequest request, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                var response = await service.BookClassAsync(StudioAuth.UserName(user), request.ClassId, request.Client, false, request.CorrelationId(), ct);
                return Results.Ok(response);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(BookClassRequest request, StudioService service) => throw new NotSupportedException();
}

/// <summary>Books a one-to-one session for the signed-in shopper.</summary>
public class BookStudioAppointmentEndpoint : IEndpoint<IResult, BookAppointmentRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                var response = await service.BookAppointmentAsync(StudioAuth.UserName(user), request, request.CorrelationId(), ct);
                return Results.Ok(response);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(BookAppointmentRequest request, StudioService service) => throw new NotSupportedException();
}

public class CancelStudioBookingRequest : BaseRequest
{
    public long BookingId { get; set; }
}

/// <summary>Cancels a class booking of the signed-in shopper.</summary>
public class CancelStudioClassBookingEndpoint : IEndpoint<IResult, CancelStudioBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                var request = new CancelStudioBookingRequest { BookingId = bookingId };
                return Results.Ok(await service.CancelAsync(StudioAuth.UserName(user), StudioBookingKind.Class, bookingId, request.CorrelationId(), ct));
            })
            .Produces<CancelStudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(CancelStudioBookingRequest request, StudioService service) => throw new NotSupportedException();
}

/// <summary>Cancels a one-to-one session of the signed-in shopper.</summary>
public class CancelStudioAppointmentBookingEndpoint : IEndpoint<IResult, CancelStudioBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioAuth.Scheme)] async
            (long bookingId, ClaimsPrincipal user, StudioService service, CancellationToken ct) =>
            {
                var request = new CancelStudioBookingRequest { BookingId = bookingId };
                return Results.Ok(await service.CancelAsync(StudioAuth.UserName(user), StudioBookingKind.Appointment, bookingId, request.CorrelationId(), ct));
            })
            .Produces<CancelStudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(CancelStudioBookingRequest request, StudioService service) => throw new NotSupportedException();
}

public class ListTrainersRequest : BaseRequest
{
}

/// <summary>Lists every trainer with all contact details: front desk (administrators) only.</summary>
public class ListStudioTrainersEndpoint : IEndpoint<IResult, ListTrainersRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] async
            (StudioService service, CancellationToken ct) =>
            {
                var request = new ListTrainersRequest();
                return Results.Ok(await service.ListTrainersAsync(request.CorrelationId(), ct));
            })
            .Produces<ListStudioTrainersResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(ListTrainersRequest request, StudioService service) => throw new NotSupportedException();
}

/// <summary>Places a shopper in any class of the timetable: front desk (administrators) only.</summary>
public class AdminBookStudioClassEndpoint : IEndpoint<IResult, AdminBookClassRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioAuth.Admin, AuthenticationSchemes = StudioAuth.Scheme)] async
            (AdminBookClassRequest request, StudioService service, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(request.UserName))
                    throw StudioException.BadRequest("userName is required.");
                var response = await service.BookClassAsync(request.UserName, request.ClassId, request.Client, true, request.CorrelationId(), ct);
                return Results.Ok(response);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(AdminBookClassRequest request, StudioService service) => throw new NotSupportedException();
}
