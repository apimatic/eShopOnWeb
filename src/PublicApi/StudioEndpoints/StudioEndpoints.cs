using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Studio bookings under /api/studio. Shoppers sign in with the eShop JWT; the /admin routes are for
/// the Administrators role. Every request answers within one budget, and a request that cannot be
/// carried out gets a 4xx status with a reason.
/// </summary>
public class StudioEndpoints : IEndpoint
{
    private const string JwtScheme = JwtBearerDefaults.AuthenticationScheme;
    private const string Administrators = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // Classes and session times are for signed-in shoppers.
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtScheme)] (HttpContext http, StudioService studio, DateOnly? from, DateOnly? to) =>
                Run(http, async ct => Results.Ok(await studio.ListClassesAsync(from, to, ct))))
            .WithTags("StudioEndpoints");

        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtScheme)] (HttpContext http, StudioService studio, int? sessionTypeId, DateOnly? from, DateOnly? to) =>
                Run(http, async ct => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, ct))))
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtScheme)] (HttpContext http, StudioService studio, ClassBookingRequest request) =>
                Run(http, async ct => Results.Ok(await studio.BookClassAsync(UserName(http), request, ct))))
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtScheme)] (HttpContext http, StudioService studio, AppointmentBookingRequest request) =>
                Run(http, async ct => Results.Ok(await studio.BookAppointmentAsync(UserName(http), request, ct))))
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtScheme)] (HttpContext http, StudioService studio, string bookingId) =>
                Run(http, async ct => Results.Ok(await studio.CancelClassBookingAsync(UserName(http), ParseId(bookingId), ct))))
            .WithTags("StudioEndpoints");

        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtScheme)] (HttpContext http, StudioService studio, string bookingId) =>
                Run(http, async ct => Results.Ok(await studio.CancelAppointmentBookingAsync(UserName(http), ParseId(bookingId), ct))))
            .WithTags("StudioEndpoints");

        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = Administrators, AuthenticationSchemes = JwtScheme)] (HttpContext http, StudioService studio) =>
                Run(http, async ct => Results.Ok(await studio.ListTrainersAsync(ct))))
            .WithTags("StudioEndpoints");

        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = Administrators, AuthenticationSchemes = JwtScheme)] (HttpContext http, StudioService studio, AdminClassBookingRequest request) =>
                Run(http, async ct => Results.Ok(await studio.AdminBookClassAsync(request, ct))))
            .WithTags("StudioEndpoints");
    }

    private static string UserName(HttpContext http) =>
        http.User.FindFirstValue(ClaimTypes.Name) ?? throw new StudioException(401, "You must be signed in.");

    private static Guid ParseId(string bookingId) =>
        Guid.TryParse(bookingId, out var id) ? id : throw new StudioException(404, "No such booking.");

    /// <summary>Runs a handler inside the request budget and turns failures into a status with a reason.</summary>
    private static async Task<IResult> Run(HttpContext http, Func<CancellationToken, Task<IResult>> handler)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await handler(cts.Token);
        }
        catch (StudioException ex)
        {
            return Failure(ex.StatusCode, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Failure(504, "The studio did not answer within the time allowed; please try again.");
        }
    }

    private static IResult Failure(int status, string reason) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = reason }, statusCode: status);
}
