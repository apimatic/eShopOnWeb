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

public record StudioAdminClassBookingCreateRequest(AdminBookClassBody Body, CancellationToken Ct);

/// <summary>
/// Places a shopper in any class in the timetable (front desk)
/// </summary>
public class StudioAdminClassBookingCreateEndpoint : IEndpoint<IResult, StudioAdminClassBookingCreateRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookClassBody body, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioAdminClassBookingCreateRequest(body, ct), studio);
            })
            .Produces<StudioBookingDto>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAdminClassBookingCreateRequest request, StudioService studio)
    {
        if (string.IsNullOrWhiteSpace(request.Body.Shopper))
            throw new StudioException(400, "shopper_required", "'shopper' (the shopper's user name) is required.");

        var booking = await studio.BookClassAsync(request.Body.Shopper, request.Body.ClassId, request.Body, true, request.Ct);
        return booking.AlreadyBooked
            ? Results.Ok(booking)
            : Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}
