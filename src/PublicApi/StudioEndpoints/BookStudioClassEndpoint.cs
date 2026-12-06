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

/// <summary>The class to book, plus the new-client details when this is the shopper's first booking.</summary>
public class BookStudioClassBody : StudioClientDetails
{
    public int ClassId { get; set; }
}

public class BookStudioClassRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public BookStudioClassBody Body { get; init; } = new();
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Books the signed-in shopper into a class. Repeating the request answers with the same booking.
/// </summary>
public class BookStudioClassEndpoint : IEndpoint<IResult, BookStudioClassRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/class-bookings",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (BookStudioClassBody body, ClaimsPrincipal user, StudioBookingService service, CancellationToken ct) =>
            {
                return await HandleAsync(new BookStudioClassRequest { UserName = user.Identity?.Name ?? string.Empty, Body = body, Cancellation = ct }, service);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(BookStudioClassRequest request, StudioBookingService service)
    {
        if (string.IsNullOrEmpty(request.UserName))
            return Results.Unauthorized();
        if (request.Body.ClassId <= 0)
            throw StudioException.BadRequest("'classId' is required.");
        return Results.Ok(await service.BookClass(request.CorrelationId(), request.UserName, request.Body.ClassId, request.Body, false, request.Cancellation));
    }
}
