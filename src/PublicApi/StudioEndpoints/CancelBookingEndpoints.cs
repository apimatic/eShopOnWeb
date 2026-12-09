using System;
using System.Security.Claims;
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

public record CancelBookingRequest(ClaimsPrincipal User, long BookingId, CancellationToken Ct);

/// <summary>Cancels the signed-in shopper's own class booking. A repeated cancel is the same success.</summary>
public class CancelClassBookingEndpoint : IEndpoint<IResult, CancelBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/class-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (long bookingId, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
            {
                return await HandleAsync(new CancelBookingRequest(user, bookingId, ct), bookings);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelBookingRequest request, StudioBookingService bookings)
    {
        using var budget = StudioEndpointSupport.Budget(request.Ct);
        var user = await bookings.ResolveCallerAsync(StudioEndpointSupport.UserName(request.User));
        await bookings.CancelClassAsync(user, request.BookingId, budget.Token);
        return Results.NoContent();
    }
}

/// <summary>Cancels the signed-in shopper's own session booking. A repeated cancel is the same success.</summary>
public class CancelAppointmentBookingEndpoint : IEndpoint<IResult, CancelBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/studio/appointment-bookings/{bookingId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (long bookingId, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
            {
                return await HandleAsync(new CancelBookingRequest(user, bookingId, ct), bookings);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelBookingRequest request, StudioBookingService bookings)
    {
        using var budget = StudioEndpointSupport.Budget(request.Ct);
        var user = await bookings.ResolveCallerAsync(StudioEndpointSupport.UserName(request.User));
        await bookings.CancelAppointmentAsync(user, request.BookingId, budget.Token);
        return Results.NoContent();
    }
}
