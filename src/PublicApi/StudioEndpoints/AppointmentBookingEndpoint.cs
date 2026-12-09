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

public class AppointmentBookingBody
{
    public int SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset; one of the times the slot list returns.</summary>
    public string? StartTime { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
    /// <summary>Required with the first booking only.</summary>
    public int? HomeLocationId { get; set; }
    /// <summary>Required with the first booking only.</summary>
    public ProfileBody? Profile { get; set; }
}

public record AppointmentBookingRequest(ClaimsPrincipal User, AppointmentBookingBody Body, CancellationToken Ct);

/// <summary>Books the signed-in shopper into a one-to-one session.</summary>
public class AppointmentBookingEndpoint : IEndpoint<IResult, AppointmentBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (AppointmentBookingBody body, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
            {
                return await HandleAsync(new AppointmentBookingRequest(user, body, ct), bookings);
            })
            .Produces<BookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AppointmentBookingRequest request, StudioBookingService bookings)
    {
        var b = request.Body;
        if (b == null || b.SessionTypeId <= 0)
            throw new StudioException(400, "sessionTypeId is required.");
        using var budget = StudioEndpointSupport.Budget(request.Ct);
        var user = await bookings.ResolveCallerAsync(StudioEndpointSupport.UserName(request.User));
        var booking = await bookings.BookAppointmentAsync(user, b.SessionTypeId, b.StartTime, b.LocationId, b.StaffId,
            b.HomeLocationId, b.Profile?.ToProfile(), budget.Token);
        return Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
    }
}
