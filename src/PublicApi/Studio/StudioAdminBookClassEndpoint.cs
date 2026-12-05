using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Places a shopper in any class of the timetable (front desk only)
/// </summary>
public class StudioAdminBookClassEndpoint : IEndpoint<IResult, StudioAdminBookClassRequest, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AdminClassBookingRequest body, StudioService service, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioAdminBookClassRequest { Body = body, Cancellation = ct }, service);
            })
            .Produces<StudioBookingResponse>(StatusCodes.Status201Created)
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioAdminBookClassRequest request, StudioService service)
    {
        var booking = await service.AdminBookClass(request.Body.Shopper, request.Body.ClassId, request.Cancellation);
        return Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}
