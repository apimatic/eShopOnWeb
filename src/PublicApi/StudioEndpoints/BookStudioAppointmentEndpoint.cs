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

/// <summary>The one-to-one session to book, plus the new-client details when this is the shopper's first booking.</summary>
public class BookStudioAppointmentBody : StudioClientDetails
{
    public int SessionTypeId { get; set; }
    /// <summary>The studio location where the session takes place.</summary>
    public int LocationId { get; set; }
    /// <summary>ISO-8601 with UTC offset, one of the times listed by the slots endpoint.</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>Optional: a particular trainer. Otherwise the first trainer who is free.</summary>
    public long? TrainerId { get; set; }
}

public class BookStudioAppointmentRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public BookStudioAppointmentBody Body { get; init; } = new();
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Books the signed-in shopper into a one-to-one session. Repeating the request answers with the same booking.
/// </summary>
public class BookStudioAppointmentEndpoint : IEndpoint<IResult, BookStudioAppointmentRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookStudioAppointmentBody body, ClaimsPrincipal user, StudioBookingService service, CancellationToken ct) =>
            {
                return await HandleAsync(new BookStudioAppointmentRequest { UserName = user.Identity?.Name ?? string.Empty, Body = body, Cancellation = ct }, service);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookStudioAppointmentRequest request, StudioBookingService service)
    {
        if (string.IsNullOrEmpty(request.UserName))
            return Results.Unauthorized();
        var b = request.Body;
        if (b.SessionTypeId <= 0) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (b.LocationId <= 0) throw StudioException.BadRequest("'locationId' is required.");
        if (b.StartTime is null) throw StudioException.BadRequest("'startTime' is required, as an ISO-8601 date-time with its UTC offset.");
        return Results.Ok(await service.BookAppointment(request.CorrelationId(), request.UserName, b.SessionTypeId, b.LocationId, b.StartTime.Value, b.TrainerId, b, request.Cancellation));
    }
}
