using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Studio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public class BookStudioAppointmentRequest : BaseRequest
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }

    /// <summary>The start of the session, with its UTC offset.</summary>
    public DateTimeOffset? StartTime { get; set; }

    /// <summary>Optional: a particular trainer.</summary>
    public long? TrainerId { get; set; }

    /// <summary>Required with a shopper's first booking.</summary>
    public NewStudioClientDetails? NewClient { get; set; }
}

/// <summary>
/// Books the signed-in shopper into a one-to-one session
/// </summary>
public class BookStudioAppointmentEndpoint : IEndpoint<IResult, BookStudioAppointmentRequest, StudioBookingService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/appointment-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookStudioAppointmentRequest request, StudioBookingService bookings, ClaimsPrincipal user) =>
            {
                return await HandleAsync(request, bookings, user);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public Task<IResult> HandleAsync(BookStudioAppointmentRequest request, StudioBookingService bookings, ClaimsPrincipal user) =>
        StudioResults.RunAsync(async () =>
        {
            if (request.SessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
            if (request.LocationId is null) throw StudioException.BadRequest("'locationId' is required.");
            if (request.StartTime is null) throw StudioException.BadRequest("'startTime' is required.");
            return Results.Ok(await bookings.BookAppointmentAsync(StudioResults.CallerName(user), request.SessionTypeId.Value,
                request.LocationId.Value, request.StartTime.Value, request.TrainerId, request.NewClient));
        });
}
