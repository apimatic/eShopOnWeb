using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Places a shopper in a class on behalf of the front desk (administrators only).
/// </summary>
public class StudioAdminClassBookingEndpoint : IEndpoint<IResult, StudioAdminClassBookingRequest, StudioBookingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (StudioAdminClassBookingRequest request, StudioBookingService service, HttpContext http) =>
            {
                var username = http.User.FindFirst(ClaimTypes.Name)?.Value;
                if (string.IsNullOrWhiteSpace(username))
                {
                    return Results.Unauthorized();
                }

                request.AdminUsername = username;
                return await HandleAsync(request, service);
            })
            .Produces<StudioBookingResponse>(201)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAdminClassBookingRequest request, StudioBookingService service)
    {
        var booking = await service.BookClassForShopperAsync(request.AdminUsername, request, default);
        var response = StudioBookingResponse.From(request.CorrelationId(), booking);
        return Results.Created($"api/studio/admin/class-bookings/{booking.BookingId}", response);
    }
}
