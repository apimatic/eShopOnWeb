using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioHttp
{
    public const string SHOPPER = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's eShop identity, taken only from the JWT.</summary>
    public static string? Identity(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    /// <summary>Runs a studio action; anything the app cannot carry out answers a 4xx/5xx with its reason.</summary>
    public static async Task<IResult> Respond<T>(Func<Task<T>> action, int success = StatusCodes.Status200OK)
    {
        try
        {
            var value = await action();
            return Results.Json(value, statusCode: success);
        }
        catch (StudioException ex)
        {
            return Results.Json(new ErrorDto(ex.StatusCode, ex.Message), statusCode: ex.StatusCode);
        }
    }

    public static IResult NoIdentity() =>
        Results.Json(new ErrorDto(401, "The token does not identify a shopper."), statusCode: 401);
}

public class ListStudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = StudioHttp.SHOPPER)] (string? from, string? to, StudioService studio, HttpContext http) =>
                StudioHttp.Respond(() => studio.ListClasses(from, to, http.RequestAborted)))
            .Produces<ClassListDto>().WithTags("StudioEndpoints");
    }
}

public class ListStudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = StudioHttp.SHOPPER)] (int? sessionTypeId, string? from, string? to, StudioService studio, HttpContext http) =>
                sessionTypeId is null
                    ? Task.FromResult(Results.Json(new ErrorDto(400, "sessionTypeId is required."), statusCode: 400))
                    : StudioHttp.Respond(() => studio.ListSlots(sessionTypeId.Value, from, to, http.RequestAborted)))
            .Produces<SlotListDto>().WithTags("StudioEndpoints");
    }
}

public class BookStudioClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.SHOPPER)] (BookClassRequest request, ClaimsPrincipal user, StudioService studio) =>
                StudioHttp.Identity(user) is not { } me
                    ? Task.FromResult(StudioHttp.NoIdentity())
                    // a write runs on the call budget alone: a caller that hangs up never cuts it short
                    : StudioHttp.Respond(() => studio.BookClass(me, request, request.ClassId, false, CancellationToken.None)))
            .Produces<ClassBookingDto>().WithTags("StudioEndpoints");
    }
}

public class BookStudioAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = StudioHttp.SHOPPER)] (BookAppointmentRequest request, ClaimsPrincipal user, StudioService studio) =>
                StudioHttp.Identity(user) is not { } me
                    ? Task.FromResult(StudioHttp.NoIdentity())
                    : StudioHttp.Respond(() => studio.BookAppointment(me, request, CancellationToken.None)))
            .Produces<AppointmentBookingDto>().WithTags("StudioEndpoints");
    }
}

public class CancelStudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.SHOPPER)] (string bookingId, ClaimsPrincipal user, StudioService studio) =>
                StudioHttp.Identity(user) is not { } me
                    ? Task.FromResult(StudioHttp.NoIdentity())
                    : StudioHttp.Respond(() => studio.CancelClassBooking(me, bookingId, CancellationToken.None)))
            .Produces<CancelDto>().WithTags("StudioEndpoints");
    }
}

public class CancelStudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = StudioHttp.SHOPPER)] (string bookingId, ClaimsPrincipal user, StudioService studio) =>
                StudioHttp.Identity(user) is not { } me
                    ? Task.FromResult(StudioHttp.NoIdentity())
                    : StudioHttp.Respond(() => studio.CancelAppointmentBooking(me, bookingId, CancellationToken.None)))
            .Produces<CancelDto>().WithTags("StudioEndpoints");
    }
}

public class ListStudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioHttp.SHOPPER)]
            (StudioService studio, HttpContext http) => StudioHttp.Respond(() => studio.ListTrainers(http.RequestAborted)))
            .Produces<TrainerListDto>().WithTags("StudioEndpoints");
    }
}

public class AdminBookStudioClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = StudioHttp.SHOPPER)]
            (AdminBookClassRequest request, StudioService studio) =>
                string.IsNullOrWhiteSpace(request.Username)
                    ? Task.FromResult(Results.Json(new ErrorDto(400, "username (the shopper's eShop username) is required."), statusCode: 400))
                    : StudioHttp.Respond(() => studio.BookClass(request.Username!, request, request.ClassId, true, CancellationToken.None)))
            .Produces<ClassBookingDto>().WithTags("StudioEndpoints");
    }
}
