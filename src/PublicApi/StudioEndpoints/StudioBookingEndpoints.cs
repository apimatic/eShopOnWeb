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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class BookClassBody
{
    public int? ClassId { get; set; }
    /// <summary>Needed with the shopper's first booking only.</summary>
    public StudioRegistration? Registration { get; set; }
}

public class BookClassRequest : BaseRequest
{
    public string? Buyer { get; init; }
    public BookClassBody? Body { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>Books the signed-in shopper into a class (repeating the request answers with the same booking).</summary>
public class BookClassEndpoint : IEndpoint<IResult, BookClassRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, BookClassBody body, CancellationToken ct, StudioBookingService bookings) =>
            {
                return await HandleAsync(new BookClassRequest { Buyer = StudioEndpointSupport.BuyerOf(user), Body = body, Ct = ct }, bookings);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookClassRequest request, StudioBookingService bookings)
    {
        if (request.Buyer is null) return StudioEndpointSupport.Error(401, "Sign in to book.");
        if (request.Body?.ClassId is null) return StudioEndpointSupport.Error(400, "'classId' is required.");
        return await StudioEndpointSupport.RunAsync(request.Ct, StudioEndpointSupport.ShopperBudget,
            async ct => await bookings.BookClassAsync(request.Buyer, request.Body.ClassId.Value, request.Body.Registration, true, ct));
    }
}

public class BookAppointmentBody
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset, one of the times the slots endpoint lists.</summary>
    public DateTimeOffset? StartTime { get; set; }
    public StudioRegistration? Registration { get; set; }
}

public class BookAppointmentRequest : BaseRequest
{
    public string? Buyer { get; init; }
    public BookAppointmentBody? Body { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>Books the signed-in shopper a one-to-one session (repeating the request answers with the same booking).</summary>
public class BookAppointmentEndpoint : IEndpoint<IResult, BookAppointmentRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, BookAppointmentBody body, CancellationToken ct, StudioBookingService bookings) =>
            {
                return await HandleAsync(new BookAppointmentRequest { Buyer = StudioEndpointSupport.BuyerOf(user), Body = body, Ct = ct }, bookings);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookAppointmentRequest request, StudioBookingService bookings)
    {
        if (request.Buyer is null) return StudioEndpointSupport.Error(401, "Sign in to book.");
        var b = request.Body;
        if (b?.SessionTypeId is null || b.LocationId is null || b.StartTime is null)
            return StudioEndpointSupport.Error(400, "'sessionTypeId', 'locationId' and 'startTime' are required.");
        return await StudioEndpointSupport.RunAsync(request.Ct, StudioEndpointSupport.ShopperBudget,
            async ct => await bookings.BookAppointmentAsync(request.Buyer, b.SessionTypeId.Value, b.LocationId.Value, b.StartTime.Value, b.Registration, ct));
    }
}

public class CancelBookingRequest : BaseRequest
{
    public string? Buyer { get; init; }
    public long BookingId { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>Cancels the signed-in shopper's own class booking (cancelling it again answers success).</summary>
public class CancelClassBookingEndpoint : IEndpoint<IResult, CancelBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, long bookingId, CancellationToken ct, StudioBookingService bookings) =>
            {
                return await HandleAsync(new CancelBookingRequest { Buyer = StudioEndpointSupport.BuyerOf(user), BookingId = bookingId, Ct = ct }, bookings);
            })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelBookingRequest request, StudioBookingService bookings)
    {
        if (request.Buyer is null) return StudioEndpointSupport.Error(401, "Sign in to cancel.");
        return await StudioEndpointSupport.RunAsync(request.Ct, StudioEndpointSupport.ShopperBudget,
            async ct => await bookings.CancelClassBookingAsync(request.Buyer, request.BookingId, ct));
    }
}

/// <summary>Cancels the signed-in shopper's own one-to-one session booking (cancelling it again answers success).</summary>
public class CancelAppointmentBookingEndpoint : IEndpoint<IResult, CancelBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, long bookingId, CancellationToken ct, StudioBookingService bookings) =>
            {
                return await HandleAsync(new CancelBookingRequest { Buyer = StudioEndpointSupport.BuyerOf(user), BookingId = bookingId, Ct = ct }, bookings);
            })
            .Produces<StudioCancelDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelBookingRequest request, StudioBookingService bookings)
    {
        if (request.Buyer is null) return StudioEndpointSupport.Error(401, "Sign in to cancel.");
        return await StudioEndpointSupport.RunAsync(request.Ct, StudioEndpointSupport.ShopperBudget,
            async ct => await bookings.CancelAppointmentBookingAsync(request.Buyer, request.BookingId, ct));
    }
}

public class AdminBookClassBody
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
    /// <summary>Needed only when the shopper has no studio client yet.</summary>
    public StudioRegistration? Registration { get; set; }
}

public class AdminBookClassRequest : BaseRequest
{
    public AdminBookClassBody? Body { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>A front-desk operator places a shopper in any class in the timetable.</summary>
public class AdminBookClassEndpoint : IEndpoint<IResult, AdminBookClassRequest, StudioBookingService, UserManager<ApplicationUser>>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassBody body, CancellationToken ct, StudioBookingService bookings, UserManager<ApplicationUser> users) =>
            {
                return await HandleAsync(new AdminBookClassRequest { Body = body, Ct = ct }, bookings, users);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminBookClassRequest request, StudioBookingService bookings, UserManager<ApplicationUser> users)
    {
        var b = request.Body;
        if (string.IsNullOrWhiteSpace(b?.Shopper) || b.ClassId is null) return StudioEndpointSupport.Error(400, "'shopper' and 'classId' are required.");
        var shopper = await users.FindByNameAsync(b.Shopper.Trim());
        if (shopper?.UserName is null) return StudioEndpointSupport.Error(404, $"Shopper '{b.Shopper}' is not an eShop user.");
        return await StudioEndpointSupport.RunAsync(request.Ct, StudioEndpointSupport.AdminBudget,
            async ct => await bookings.BookClassAsync(shopper.UserName, b.ClassId.Value, b.Registration, false, ct));
    }
}
