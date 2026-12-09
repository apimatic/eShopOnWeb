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

/// <summary>Places a shopper in any class in the timetable (front desk)</summary>
public class AdminBookClassEndpoint : IEndpoint<IResult, StudioRequest<AdminBookClassRequest>, StudioService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/studio/admin/class-bookings",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, AdminBookClassRequest request, StudioService studio, CancellationToken ct) =>
            {
                return await HandleAsync(new StudioRequest<AdminBookClassRequest> { UserName = user.Identity?.Name ?? string.Empty, Body = request, Cancel = ct }, studio);
            })
            .Produces<BookingResponse>()
            .WithTags("StudioEndpoints");
    }

    public async Task<IResult> HandleAsync(StudioRequest<AdminBookClassRequest> request, StudioService studio)
    {
        var (booking, replayed) = await studio.AdminBookClassAsync(request.Body, request.Cancel);
        return replayed ? Results.Ok(booking) : Results.Created($"api/studio/class-bookings/{booking.BookingId}", booking);
    }
}
