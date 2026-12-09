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
    /// <summary>The shopper's eShop user name or email.</summary>
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public class AdminClassBookingRequest : BaseRequest
{
    public AdminClassBookingBody Body { get; init; } = new();
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Front-desk booking of a shopper into any class in the timetable (administrators only).
/// </summary>
public class AdminClassBookingEndpoint : IEndpoint<IResult, AdminClassBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingBody body, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new AdminClassBookingRequest { Body = body, Cancellation = ct }, service);
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminClassBookingRequest request, StudioService service)
    {
        var booking = await service.BookClassForShopperAsync(request.Body.Shopper, request.Body.ClassId, request.Cancellation);
        return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}
