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

/// <summary>The session to book, plus (first booking only) the details the studio asks of every new client.</summary>
public class AppointmentBookingBody : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset, as returned by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
}

public class AppointmentBookingRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public AppointmentBookingBody Body { get; init; } = new();
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Books the signed-in shopper into a one-to-one session. A shopper's first booking creates their studio client.
/// </summary>
public class AppointmentBookingEndpoint : IEndpoint<IResult, AppointmentBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, AppointmentBookingBody body, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new AppointmentBookingRequest { UserName = user.Identity?.Name ?? string.Empty, Body = body, Cancellation = ct }, service);
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AppointmentBookingRequest request, StudioService service)
    {
        var b = request.Body;
        var booking = await service.BookAppointmentAsync(request.UserName, b.SessionTypeId, b.LocationId, b.StartTime, b, request.Cancellation);
        return Results.Created($"api/studio/appointment-bookings/{booking.BookingId}", booking);
    }
}
