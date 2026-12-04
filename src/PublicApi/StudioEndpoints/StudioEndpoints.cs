using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Shared plumbing: the call budget and the identity of the caller.</summary>
public static class StudioRun
{
    /// <summary>What the mobile app is willing to wait for a read / a write before it asks again.</summary>
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(25);

    public static async Task<T> BudgetedAsync<T>(HttpContext http, TimeSpan budget, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            throw StudioException.Unavailable("The studio system did not answer in time; please try again.");
        }
    }

    public static async Task<(string UserName, string Email)> ShopperAsync(ClaimsPrincipal user, UserManager<ApplicationUser> users)
    {
        var name = user.Identity?.Name;
        var appUser = string.IsNullOrEmpty(name) ? null : await users.FindByNameAsync(name);
        if (appUser?.UserName is null)
            throw new StudioException(401, "The signed-in user no longer exists.");
        return (appUser.UserName, appUser.Email ?? string.Empty);
    }
}

public class StudioClassesEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/classes",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateOnly? from, DateOnly? to, HttpContext http, StudioCatalogService catalog) =>
                Results.Ok(await StudioRun.BudgetedAsync(http, StudioRun.ReadBudget, ct => catalog.ListClassesAsync(from, to, Guid.NewGuid(), ct))))
            .Produces<ListClassesResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioSlotsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/slots",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int? sessionTypeId, DateOnly? from, DateOnly? to, HttpContext http, StudioCatalogService catalog) =>
            {
                if (sessionTypeId is null || from is null || to is null)
                    throw StudioException.BadRequest("sessionTypeId, from and to are required.");
                return Results.Ok(await StudioRun.BudgetedAsync(http, StudioRun.ReadBudget,
                    ct => catalog.ListSlotsAsync(sessionTypeId.Value, from.Value, to.Value, Guid.NewGuid(), ct)));
            })
            .Produces<ListSlotsResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookClassRequest request, ClaimsPrincipal user, HttpContext http, StudioBookingService bookings, UserManager<ApplicationUser> users) =>
            {
                var (userName, email) = await StudioRun.ShopperAsync(user, users);
                var booking = await StudioRun.BudgetedAsync(http, StudioRun.WriteBudget,
                    ct => bookings.BookClassAsync(userName, email, request.ClassId, request.Client, admin: false, ct));
                return Results.Ok(new BookingResponse(request.CorrelationId()) { Booking = booking });
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioBookAppointmentEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookAppointmentRequest request, ClaimsPrincipal user, HttpContext http, StudioBookingService bookings, UserManager<ApplicationUser> users) =>
            {
                var (userName, email) = await StudioRun.ShopperAsync(user, users);
                var booking = await StudioRun.BudgetedAsync(http, StudioRun.WriteBudget,
                    ct => bookings.BookAppointmentAsync(userName, email, request, ct));
                return Results.Ok(new BookingResponse(request.CorrelationId()) { Booking = booking });
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelClassBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, HttpContext http, StudioBookingService bookings, UserManager<ApplicationUser> users) =>
            {
                var (userName, _) = await StudioRun.ShopperAsync(user, users);
                var b = await StudioRun.BudgetedAsync(http, StudioRun.WriteBudget,
                    ct => bookings.CancelAsync(userName, bookingId, StudioBooking.KindClass, ct));
                return Results.Ok(new CancelBookingResponse(Guid.NewGuid()) { BookingId = b.Id, Status = b.Status });
            })
            .Produces<CancelBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioCancelAppointmentBookingEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string bookingId, ClaimsPrincipal user, HttpContext http, StudioBookingService bookings, UserManager<ApplicationUser> users) =>
            {
                var (userName, _) = await StudioRun.ShopperAsync(user, users);
                var b = await StudioRun.BudgetedAsync(http, StudioRun.WriteBudget,
                    ct => bookings.CancelAsync(userName, bookingId, StudioBooking.KindAppointment, ct));
                return Results.Ok(new CancelBookingResponse(Guid.NewGuid()) { BookingId = b.Id, Status = b.Status });
            })
            .Produces<CancelBookingResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioTrainersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/studio/admin/trainers",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, StudioCatalogService catalog) =>
                Results.Ok(await StudioRun.BudgetedAsync(http, StudioRun.ReadBudget, ct => catalog.ListTrainersAsync(Guid.NewGuid(), ct))))
            .Produces<ListTrainersResponse>()
            .WithTags("StudioEndpoints");
    }
}

public class StudioAdminBookClassEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassRequest request, HttpContext http, StudioBookingService bookings, UserManager<ApplicationUser> users) =>
            {
                if (string.IsNullOrWhiteSpace(request.Shopper))
                    throw StudioException.BadRequest("shopper is required.");
                var shopper = await users.FindByNameAsync(request.Shopper) ?? await users.FindByEmailAsync(request.Shopper);
                if (shopper?.UserName is null)
                    throw StudioException.NotFound("No such shopper.");
                var booking = await StudioRun.BudgetedAsync(http, StudioRun.WriteBudget,
                    ct => bookings.BookClassAsync(shopper.UserName, shopper.Email ?? string.Empty, request.ClassId, request.Client, admin: true, ct));
                return Results.Ok(new BookingResponse(request.CorrelationId()) { Booking = booking });
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }
}
