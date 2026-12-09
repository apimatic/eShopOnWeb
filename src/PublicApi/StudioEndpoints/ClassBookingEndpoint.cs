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

public class ClassBookingBody
{
    public int ClassId { get; set; }
    /// <summary>Required with the first booking only.</summary>
    public int? HomeLocationId { get; set; }
    /// <summary>Required with the first booking only.</summary>
    public ProfileBody? Profile { get; set; }
}

public record ClassBookingRequest(ClaimsPrincipal User, ClassBookingBody Body, CancellationToken Ct);

/// <summary>Books the signed-in shopper into a class.</summary>
public class ClassBookingEndpoint : IEndpoint<IResult, ClassBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClassBookingBody body, ClaimsPrincipal user, StudioBookingService bookings, CancellationToken ct) =>
            {
                return await HandleAsync(new ClassBookingRequest(user, body, ct), bookings);
            })
            .Produces<BookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ClassBookingRequest request, StudioBookingService bookings)
    {
        if (request.Body == null || request.Body.ClassId <= 0)
            throw new StudioException(400, "classId is required.");
        using var budget = StudioEndpointSupport.Budget(request.Ct);
        var user = await bookings.ResolveCallerAsync(StudioEndpointSupport.UserName(request.User));
        var booking = await bookings.BookClassAsync(user, request.Body.ClassId, request.Body.HomeLocationId,
            request.Body.Profile?.ToProfile(), budget.Token);
        // the same success whether this request or an identical earlier one made the booking
        return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}
