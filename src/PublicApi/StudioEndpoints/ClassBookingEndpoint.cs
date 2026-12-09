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

/// <summary>The class to book, plus (first booking only) the details the studio asks of every new client.</summary>
public class ClassBookingBody : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class ClassBookingRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public ClassBookingBody Body { get; init; } = new();
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Books the signed-in shopper into a class. A shopper's first booking creates their studio client.
/// </summary>
public class ClassBookingEndpoint : IEndpoint<IResult, ClassBookingRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ClassBookingBody body, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new ClassBookingRequest { UserName = user.Identity?.Name ?? string.Empty, Body = body, Cancellation = ct }, service);
            })
            .Produces<StudioBookingDto>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(ClassBookingRequest request, StudioService service)
    {
        var booking = await service.BookClassAsync(request.UserName, request.Body.ClassId, request.Body, request.Cancellation);
        return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}
