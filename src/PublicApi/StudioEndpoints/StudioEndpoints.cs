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

/// <summary>Shared plumbing: one total budget per call, the caller's identity from the JWT, refusals as 4xx with a reason.</summary>
internal static class StudioHttp
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;

    public static async Task<IResult> RunAsync(Func<string, CancellationToken, Task<IResult>> work, CancellationToken requestAborted)
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(MindbodyRegistration.CallBudget);
        try
        {
            return await work(correlation, cts.Token);
        }
        catch (StudioException ex)
        {
            return Refusal(ex.Status, ex.Message, correlation);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Refusal(504, "The request took too long.", correlation);
        }
    }

    public static IResult Refusal(int status, string message, string correlation) =>
        Results.Json(new { statusCode = status, message, correlationId = correlation }, statusCode: status);

    public static IResult NoUser(string correlation) => Refusal(401, "The token carries no user name.", correlation);
}

public class StudioClassListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, StudioService studio, DateTime? from, DateTime? to, CancellationToken ct) =>
                StudioHttp.RunAsync(async (corr, token) => Results.Ok(await studio.ListClassesAsync(StudioHttp.UserName(user), from, to, corr, token)), ct))
            .Produces<StudioClassListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (StudioService studio, int sessionTypeId, DateTime? from, DateTime? to, CancellationToken ct) =>
                StudioHttp.RunAsync(async (corr, token) => Results.Ok(await studio.ListSlotsAsync(sessionTypeId, from, to, corr, token)), ct))
            .Produces<StudioSlotListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, StudioService studio, ClassBookingRequest request, CancellationToken ct) =>
                StudioHttp.RunAsync(async (corr, token) =>
                {
                    var name = StudioHttp.UserName(user);
                    return name is null ? StudioHttp.NoUser(corr) : Results.Ok(await studio.BookClassAsync(name, request, corr, token));
                }, ct))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, StudioService studio, AppointmentBookingRequest request, CancellationToken ct) =>
                StudioHttp.RunAsync(async (corr, token) =>
                {
                    var name = StudioHttp.UserName(user);
                    return name is null ? StudioHttp.NoUser(corr) : Results.Ok(await studio.BookAppointmentAsync(name, request, corr, token));
                }, ct))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, StudioService studio, long bookingId, CancellationToken ct) =>
                StudioHttp.RunAsync(async (corr, token) =>
                {
                    var name = StudioHttp.UserName(user);
                    if (name is null) return StudioHttp.NoUser(corr);
                    await studio.CancelClassBookingAsync(name, bookingId, corr, token);
                    return Results.NoContent();
                }, ct))
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, StudioService studio, long bookingId, CancellationToken ct) =>
                StudioHttp.RunAsync(async (corr, token) =>
                {
                    var name = StudioHttp.UserName(user);
                    if (name is null) return StudioHttp.NoUser(corr);
                    await studio.CancelAppointmentBookingAsync(name, bookingId, corr, token);
                    return Results.NoContent();
                }, ct))
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainerListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = StudioHttp.Admin, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (StudioService studio, CancellationToken ct) =>
                StudioHttp.RunAsync(async (corr, token) => Results.Ok(await studio.ListTrainersAsync(corr, token)), ct))
            .Produces<AdminTrainerListResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = StudioHttp.Admin, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (StudioService studio, AdminClassBookingRequest request, CancellationToken ct) =>
                StudioHttp.RunAsync(async (corr, token) => Results.Ok(await studio.AdminBookClassAsync(request, corr, token)), ct))
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
