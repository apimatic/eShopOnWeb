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

public class AdminClassBookingBody
{
    /// <summary>The shopper's e-mail address or user name.</summary>
    public string? Shopper { get; set; }
    public int ClassId { get; set; }
}

public record AdminClassBookingRequest(AdminClassBookingBody Body, CancellationToken Ct);

/// <summary>A front-desk operator places a shopper in a class.</summary>
public class AdminClassBookingEndpoint : IEndpoint<IResult, AdminClassBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (AdminClassBookingBody body, StudioBookingService bookings, CancellationToken ct) =>
            {
                return await HandleAsync(new AdminClassBookingRequest(body, ct), bookings);
            })
            .Produces<BookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminClassBookingRequest request, StudioBookingService bookings)
    {
        if (request.Body == null || request.Body.ClassId <= 0)
            throw new StudioException(400, "classId is required.");
        using var budget = StudioEndpointSupport.Budget(request.Ct);
        var shopper = await bookings.RequireStudioClientAsync(request.Body.Shopper);
        var booking = await bookings.BookClassAsync(shopper, request.Body.ClassId, null, null, budget.Token);
        return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}
