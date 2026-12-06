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

public class AdminBookStudioClassBody
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? UserName { get; set; }
    public int ClassId { get; set; }
}

public class AdminBookStudioClassRequest : BaseRequest
{
    public AdminBookStudioClassBody Body { get; init; } = new();
    public CancellationToken Cancellation { get; init; }
}

/// <summary>
/// Places a shopper in any class in the timetable (front desk)
/// </summary>
public class AdminBookStudioClassEndpoint : IEndpoint<IResult, AdminBookStudioClassRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminBookStudioClassBody body, StudioBookingService service, CancellationToken ct) =>
            {
                return await HandleAsync(new AdminBookStudioClassRequest { Body = body, Cancellation = ct }, service);
            })
            .Produces<StudioBookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminBookStudioClassRequest request, StudioBookingService service)
    {
        if (string.IsNullOrWhiteSpace(request.Body.UserName))
            throw StudioException.BadRequest("'userName' (the shopper) is required.");
        if (request.Body.ClassId <= 0)
            throw StudioException.BadRequest("'classId' is required.");
        return Results.Ok(await service.BookClass(request.CorrelationId(), request.Body.UserName, request.Body.ClassId, null, true, request.Cancellation));
    }
}
